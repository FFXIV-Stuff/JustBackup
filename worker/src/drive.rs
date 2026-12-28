//! Google Drive: token refresh, resumable upload, verification and pruning.
//! Tokens only ever travel in HTTPS requests; they are never logged, written
//! to disk by us, or passed on a command line.
use crate::service::{Context, Fail, Result};
use md5::{Digest, Md5};
use serde_json::Value;
use std::{
    fs::{self, File},
    io::{Read, Seek, SeekFrom},
    sync::Arc,
    time::{Duration, Instant},
};

// Must be a multiple of 256 KiB.
const CHUNK: usize = 8 * 1024 * 1024;
const MAX_RETRIES: u32 = 20;

pub struct Endpoints { pub token: String, pub upload: String, pub files: String }
impl Default for Endpoints {
    fn default() -> Self {
        Endpoints {
            token: "https://oauth2.googleapis.com/token".into(),
            upload: "https://www.googleapis.com/upload/drive/v3/files".into(),
            files: "https://www.googleapis.com/drive/v3/files".into(),
        }
    }
}

struct Reply { status: u16, location: Option<String>, range: Option<String>, body: String }

impl Reply {
    fn json(&self) -> Value { serde_json::from_str(&self.body).unwrap_or(Value::Null) }

    fn transient(&self) -> bool {
        matches!(self.status, 408 | 429 | 500..=599) || (self.status == 403 && self.body.to_lowercase().contains("ratelimitexceeded"))
    }

    fn describe(&self) -> String {
        let json = self.json();
        let detail = json["error"]["message"].as_str().or(json["error_description"].as_str()).or(json["error"].as_str()).unwrap_or("no details");
        format!("HTTP {}: {detail}", self.status)
    }
}

/// Exponential backoff that gives up after about a quarter of an hour without
/// progress.
struct Backoff { failures: u32 }
impl Backoff {
    fn wait(&mut self, ctx: &Context, reason: &str) -> Result<()> {
        self.failures += 1;
        ctx.log(&format!("Google Drive problem {} of {MAX_RETRIES}: {reason}", self.failures));
        if self.failures >= MAX_RETRIES { return Err(Fail::Retry(format!("Google Drive could not be reached ({reason})"))); }
        ctx.sleep(ctx.options.backoff * 2u32.pow(self.failures.min(6) - 1).min(60))
    }
}

pub struct Drive<'a> { ctx: &'a Context<'a>, agent: ureq::Agent, access: Option<(String, Instant)> }

impl<'a> Drive<'a> {
    pub fn new(ctx: &'a Context<'a>) -> Result<Self> {
        let tls = native_tls::TlsConnector::new().map_err(|e| Fail::Fatal(format!("Could not set up TLS: {e}")))?;
        let agent = ureq::AgentBuilder::new()
            .tls_connector(Arc::new(tls))
            .redirects(0) // Drive uses 308 to mean "send more"
            .timeout_connect(Duration::from_secs(30))
            .timeout_read(Duration::from_secs(120))
            .timeout_write(Duration::from_secs(120))
            .user_agent("JustBackup")
            .build();
        Ok(Drive { ctx, agent, access: None })
    }

    fn reply(result: std::result::Result<ureq::Response, ureq::Error>) -> std::result::Result<Reply, String> {
        let response = match result {
            Ok(response) | Err(ureq::Error::Status(_, response)) => response,
            // Transport errors can quote the URL, and upload URLs are private.
            Err(ureq::Error::Transport(e)) => return Err(e.kind().to_string()),
        };
        let header = |name| response.header(name).map(str::to_owned);
        Ok(Reply {
            status: response.status(), location: header("Location"), range: header("Range"),
            body: response.into_string().map_err(|e| e.kind().to_string())?,
        })
    }

    fn refresh_token(&self) -> Option<String> {
        let token: Value = serde_json::from_slice(&fs::read(&self.ctx.job.token_file).ok()?).ok()?;
        token["refresh_token"].as_str().filter(|x| !x.is_empty()).map(str::to_owned)
    }

    /// Returns a valid access token. If the user has not signed in yet, or
    /// Google revoked the sign-in, waits a while for the plugin to fix that.
    fn access(&mut self) -> Result<String> {
        if let Some((token, expires)) = &self.access {
            if Instant::now() < *expires { return Ok(token.clone()); }
        }
        let ctx = self.ctx;
        if ctx.job.client_id.is_empty() { return Err(Fail::Fatal("Google Drive is not configured in this build".into())); }
        let deadline = Instant::now() + ctx.options.sign_in_wait;
        let mut rejected = None;
        let mut backoff = Backoff { failures: 0 };
        loop {
            ctx.check_stop()?;
            let refresh = self.refresh_token().filter(|x| Some(x) != rejected.as_ref());
            let Some(refresh) = refresh else {
                if Instant::now() >= deadline { return Err(Fail::Retry("Google Drive needs you to sign in again in game".into())); }
                ctx.status("waiting", 0, 0, "Waiting for Google sign-in in your browser");
                ctx.sleep(Duration::from_secs(1).min(ctx.options.backoff))?;
                continue;
            };
            let reply = Self::reply(self.agent.post(&ctx.options.endpoints.token).send_form(&[
                ("grant_type", "refresh_token"), ("client_id", &ctx.job.client_id),
                ("client_secret", &ctx.job.client_secret), ("refresh_token", &refresh),
            ]));
            match reply {
                Err(e) => backoff.wait(ctx, &e)?,
                Ok(r) if r.transient() => backoff.wait(ctx, &r.describe())?,
                Ok(r) if r.status == 200 => {
                    let json = r.json();
                    let token = json["access_token"].as_str().ok_or_else(|| Fail::Fatal("Google did not return an access token".into()))?;
                    let seconds = json["expires_in"].as_u64().unwrap_or(3600).saturating_sub(120);
                    self.access = Some((token.to_owned(), Instant::now() + Duration::from_secs(seconds)));
                    return Ok(token.to_owned());
                }
                Ok(r) if r.json()["error"] == "invalid_grant" => {
                    ctx.log("The saved Google sign-in has expired or was revoked");
                    rejected = Some(refresh);
                }
                Ok(r) => return Err(Fail::Fatal(format!("Google sign-in failed: {}", r.describe()))),
            }
        }
    }

    /// One authorised JSON request, retried until it gets a definite answer.
    fn call(&mut self, method: &str, url: &str, query: &[(&str, &str)], headers: &[(&str, &str)], body: Option<&Value>) -> Result<Reply> {
        let mut backoff = Backoff { failures: 0 };
        loop {
            self.ctx.check_stop()?;
            let mut request = self.agent.request(method, url).set("Authorization", &format!("Bearer {}", self.access()?));
            for (name, value) in query { request = request.query(name, value); }
            for (name, value) in headers { request = request.set(name, value); }
            let result = match body {
                Some(body) => request.set("Content-Type", "application/json; charset=UTF-8").send_string(&body.to_string()),
                None => request.call(),
            };
            match Self::reply(result) {
                Err(e) => backoff.wait(self.ctx, &e)?,
                Ok(r) if r.status == 401 => { self.access = None; backoff.wait(self.ctx, &r.describe())? }
                Ok(r) if r.transient() => backoff.wait(self.ctx, &r.describe())?,
                Ok(r) => return Ok(r),
            }
        }
    }

    pub fn upload(&mut self) -> Result<()> {
        let ctx = self.ctx;
        // Hold the archive open so nothing can alter it until it is verified.
        use std::os::windows::fs::OpenOptionsExt;
        const FILE_SHARE_READ: u32 = 1;
        let mut file = fs::OpenOptions::new().read(true).share_mode(FILE_SHARE_READ).open(&ctx.job.archive)?;
        let length = file.metadata()?.len();
        let id = match self.send(&mut file, length) {
            Err(Fail::Stopped) => {
                // Tell Google to drop the partial upload.
                if let Some(session) = ctx.pending.borrow().session.as_deref() { let _ = self.agent.delete(session).call(); }
                return Err(Fail::Stopped);
            }
            other => other?,
        };
        self.verify(&mut file, length, &id)
    }

    fn start_session(&mut self, length: u64) -> Result<String> {
        let ctx = self.ctx;
        let name = ctx.job.archive.file_name().unwrap_or_default().to_string_lossy();
        let mut metadata = serde_json::json!({ "name": name });
        let folder = ctx.job.drive_folder_id.trim();
        if !folder.is_empty() { metadata["parents"] = serde_json::json!([folder]); }
        let reply = self.call("POST", &ctx.options.endpoints.upload, &[("uploadType", "resumable"), ("fields", "id")],
            &[("X-Upload-Content-Type", "application/octet-stream"), ("X-Upload-Content-Length", &length.to_string())], Some(&metadata))?;
        if reply.status != 200 { return Err(Fail::Fatal(format!("Google Drive refused the upload ({})", reply.describe()))); }
        reply.location.ok_or_else(|| Fail::Fatal("Google Drive did not provide an upload address".into()))
    }

    /// Sends the archive, returning the new file's id.
    fn send(&mut self, file: &mut File, length: u64) -> Result<String> {
        let ctx = self.ctx;
        let mut buffer = vec![0u8; CHUNK];
        let mut offset = 0u64;
        let mut session = ctx.pending.borrow().session.clone();
        // After any doubt, ask Google how much it has instead of assuming.
        let mut ask = session.is_some();
        let mut restarts = 0;
        let mut backoff = Backoff { failures: 0 };
        ctx.status("uploading", 0, length, "Uploading to Google Drive");
        loop {
            ctx.check_stop()?;
            let url = match &session {
                Some(url) => url.clone(),
                None => {
                    let url = self.start_session(length)?;
                    ctx.update_pending(|x| x.session = Some(url.clone()))?;
                    session = Some(url.clone());
                    offset = 0;
                    ask = false;
                    url
                }
            };
            let request = self.agent.put(&url).set("Authorization", &format!("Bearer {}", self.access()?));
            let result = if ask {
                request.set("Content-Range", &format!("bytes */{length}")).send_bytes(&[])
            } else {
                let n = (length - offset).min(CHUNK as u64) as usize;
                file.seek(SeekFrom::Start(offset))?;
                file.read_exact(&mut buffer[..n])?;
                request.set("Content-Range", &format!("bytes {offset}-{}/{length}", offset + n as u64 - 1)).send_bytes(&buffer[..n])
            };
            match Self::reply(result) {
                Ok(r) if matches!(r.status, 200 | 201) => {
                    ctx.status("uploading", length, length, "Uploading to Google Drive");
                    return r.json()["id"].as_str().map(str::to_owned)
                        .ok_or_else(|| Fail::Fatal("Google Drive did not confirm the uploaded file".into()));
                }
                Ok(r) if r.status == 308 => {
                    let received = r.range.as_deref().and_then(|x| x.rsplit('-').next()?.parse::<u64>().ok()).map_or(0, |x| x + 1);
                    let progressed = received > offset;
                    let asked = std::mem::replace(&mut ask, received >= length);
                    offset = received.min(length);
                    ctx.status("uploading", offset, length, "Uploading to Google Drive");
                    if progressed && !ask { backoff.failures = 0; }
                    else if !asked || ask { backoff.wait(ctx, "the upload made no progress")?; }
                }
                Ok(r) if matches!(r.status, 404 | 410) => {
                    restarts += 1;
                    if restarts > 3 { return Err(Fail::Retry(format!("Google Drive kept discarding the upload ({})", r.describe()))); }
                    ctx.log("The upload session expired; starting again");
                    session = None;
                }
                Ok(r) if r.status == 401 => { self.access = None; ask = true; backoff.wait(ctx, &r.describe())?; }
                Ok(r) if r.transient() => { ask = true; backoff.wait(ctx, &r.describe())?; }
                Ok(r) => return Err(Fail::Fatal(format!("Google Drive refused the upload ({})", r.describe()))),
                Err(e) => { ask = true; backoff.wait(ctx, &e)?; }
            }
        }
    }

    /// Compares what Google stored with the local archive.
    fn verify(&mut self, file: &mut File, length: u64, id: &str) -> Result<()> {
        let ctx = self.ctx;
        let mut hash = Md5::new();
        let mut buffer = vec![0u8; 1024 * 1024];
        let mut done = 0u64;
        file.seek(SeekFrom::Start(0))?;
        loop {
            ctx.check_stop()?;
            let n = file.read(&mut buffer)?;
            if n == 0 { break; }
            hash.update(&buffer[..n]);
            done += n as u64;
            ctx.status("verifying", done, length, "Verifying the upload");
        }
        let local: String = hash.finalize().iter().map(|x| format!("{x:02x}")).collect();
        let url = format!("{}/{id}", ctx.options.endpoints.files);
        let reply = self.call("GET", &url, &[("fields", "id,size,md5Checksum,trashed")], &[], None)?;
        if reply.status != 200 { return Err(Fail::Retry(format!("The upload could not be verified ({})", reply.describe()))); }
        let remote = reply.json();
        let size = remote["size"].as_str().and_then(|x| x.parse::<u64>().ok());
        if size == Some(length) && remote["md5Checksum"].as_str() == Some(&local) && remote["trashed"] != true {
            ctx.log("Upload verified");
            return Ok(());
        }
        // Do not leave a damaged file looking like the newest backup.
        let _ = self.trash(id);
        Err(Fail::Fatal("The uploaded file does not match the local archive".into()))
    }

    fn trash(&mut self, id: &str) -> Result<()> {
        let url = format!("{}/{id}", self.ctx.options.endpoints.files);
        let reply = self.call("PATCH", &url, &[], &[], Some(&serde_json::json!({ "trashed": true })))?;
        if reply.status == 200 { Ok(()) } else { Err(Fail::Fatal(reply.describe())) }
    }

    pub fn remove_old_backups(&mut self) -> Result<()> {
        let ctx = self.ctx;
        let job = &ctx.job;
        let mut query = "trashed = false and name contains 'Backup-FFXIV-'".to_owned();
        let folder = job.drive_folder_id.trim();
        if !folder.is_empty() { query += &format!(" and '{}' in parents", folder.replace('\\', "\\\\").replace('\'', "\\'")); }
        let mut backups = Vec::new();
        let mut page = String::new();
        loop {
            let mut parameters = vec![("q", query.as_str()), ("fields", "nextPageToken,files(id,name,modifiedTime)"), ("pageSize", "1000")];
            if !page.is_empty() { parameters.push(("pageToken", &page)); }
            let reply = self.call("GET", &ctx.options.endpoints.files, &parameters, &[], None)?;
            if reply.status != 200 { return Err(Fail::Fatal(reply.describe())); }
            let json = reply.json();
            for file in json["files"].as_array().into_iter().flatten() {
                let (Some(id), Some(name), Some(modified)) = (file["id"].as_str(), file["name"].as_str(), file["modifiedTime"].as_str()) else { continue };
                let Ok(modified) = chrono::DateTime::parse_from_rfc3339(modified) else { continue };
                if name.starts_with("Backup-FFXIV-") { backups.push((modified, id.to_owned(), name.to_owned())); }
            }
            match json["nextPageToken"].as_str() { Some(next) => page = next.to_owned(), None => break }
        }
        backups.sort_by(|a, b| b.cmp(a));
        let cutoff = chrono::Utc::now() - chrono::Duration::days(job.days_to_keep.into());
        let current = job.archive.file_name().unwrap_or_default().to_string_lossy().into_owned();
        for (modified, id, name) in backups.into_iter().skip(job.backups_to_keep) {
            if modified >= cutoff || name == current { continue; }
            match self.trash(&id) {
                Ok(()) => ctx.log(&format!("Moved expired Google Drive backup to trash: {name}")),
                Err(Fail::Stopped) => return Err(Fail::Stopped),
                Err(Fail::Retry(e) | Fail::Fatal(e)) => ctx.warn(&format!("Could not trash Google Drive backup {name}: {e}")),
            }
        }
        Ok(())
    }
}
