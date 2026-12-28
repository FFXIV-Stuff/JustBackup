use crate::{drive::Endpoints, files, service::{self, Options}};
use md5::{Digest, Md5};
use serde_json::{json, Value};
use std::{
    fs::{self, OpenOptions},
    io::{BufRead, BufReader, Read, Write},
    net::TcpListener,
    os::windows::fs::OpenOptionsExt,
    path::{Path, PathBuf},
    process::Command,
    sync::{Arc, Mutex},
    thread,
    time::Duration,
};

const NAME: &str = "Backup-FFXIV-2026-12-28 10-00-00-0000000";

struct Fixture { root: PathBuf }
impl Fixture {
    fn new(name: &str) -> Self {
        let root = std::env::temp_dir().join(format!("jbworker-{}-{name}", std::process::id()));
        let _ = fs::remove_dir_all(&root);
        for folder in ["state", "out", "tmp", "src/sub/empty"] { fs::create_dir_all(root.join(folder)).unwrap(); }
        fs::write(root.join("src/a.dat"), "alpha").unwrap();
        fs::write(root.join("src/note.txt"), "text").unwrap();
        fs::write(root.join("src/sub/b.cfg"), "beta").unwrap();
        fs::write(root.join("token"), r#"{"refresh_token":"good"}"#).unwrap();
        Fixture { root }
    }
    fn at(&self, path: &str) -> PathBuf { self.root.join(path) }
    fn archive(&self) -> PathBuf { self.at("out").join(format!("{NAME}.7z")) }
    fn job(&self) -> Value {
        json!({
            "Id": "1", "StateDir": self.at("state"), "TempDir": self.at("tmp/JustBackup-1"), "Archive": self.archive(),
            "SevenZip": Path::new(env!("CARGO_MANIFEST_DIR")).join("../JustBackup/7zr.exe"),
            "Threads": 2, "Fast": true, "UseZip": false, "CopyThrottle": 0, "Ignored": [],
            "Sources": [{ "Path": self.at("src"), "Target": "game" }],
            "DeleteOld": false, "DaysToKeep": 7, "BackupsToKeep": 0, "Recycle": false,
            "Upload": false, "DeleteLocal": false, "DriveFolderId": "folder", "ClientId": "id", "ClientSecret": "secret",
            "TokenFile": self.at("token")
        })
    }
    fn run(&self, job: &Value, options: &Options) -> bool {
        fs::write(self.at("state/job-1.json"), job.to_string()).unwrap();
        service::run(&self.at("state/job-1.json"), options)
    }
    fn status(&self) -> Value { serde_json::from_slice(&fs::read(self.at("state/status.json")).unwrap()).unwrap() }
    fn names(&self) -> Vec<String> {
        let to = self.at("extracted");
        let mut option = std::ffi::OsString::from("-o");
        option.push(&to);
        let seven_zip = Path::new(env!("CARGO_MANIFEST_DIR")).join("../JustBackup/7zr.exe");
        assert!(Command::new(seven_zip).args(["x", "-y"]).arg(option).arg(self.archive()).output().unwrap().status.success());
        let (mut folders, mut names) = (vec![to.clone()], Vec::new());
        while let Some(folder) = folders.pop() {
            for path in fs::read_dir(folder).unwrap().map(|x| x.unwrap().path()) {
                names.push(path.strip_prefix(&to).unwrap().to_string_lossy().replace('\\', "/"));
                if path.is_dir() { folders.push(path); }
            }
        }
        names
    }
    fn assert_clean(&self) {
        for path in ["tmp/JustBackup-1", "state/job.json", "state/job-1.json", "state/pending.json", "state/stop"] {
            assert!(!self.at(path).exists(), "{path} left behind");
        }
        assert!(!self.at("out").join(format!("{NAME}.7z.partial")).exists());
    }
}
impl Drop for Fixture { fn drop(&mut self) { let _ = fs::remove_dir_all(&self.root); } }

fn offline() -> Options {
    Options {
        endpoints: Endpoints { token: "http://127.0.0.1:9/t".into(), upload: "http://127.0.0.1:9/u".into(), files: "http://127.0.0.1:9/f".into() },
        backoff: Duration::from_millis(1), sign_in_wait: Duration::from_millis(50),
    }
}

/// Enough of Google Drive to exercise the upload protocol.
#[derive(Default)]
struct Google {
    received: Vec<u8>, length: usize, sessions: u32, listed: Vec<Value>, trashed: Vec<String>, requests: Vec<String>,
    /// Consumed one per data chunk: "503", "partial", "drop", "404", or "ok".
    script: Vec<&'static str>,
    corrupt: bool, always_down: bool, stop_file: Option<PathBuf>,
}

fn google(state: Google) -> (Arc<Mutex<Google>>, Options) {
    let listener = TcpListener::bind("127.0.0.1:0").unwrap();
    let base = format!("http://{}", listener.local_addr().unwrap());
    let shared = Arc::new(Mutex::new(state));
    let (server, address) = (shared.clone(), base.clone());
    thread::spawn(move || for stream in listener.incoming() {
        let Ok(mut stream) = stream else { continue };
        let mut reader = BufReader::new(stream.try_clone().unwrap());
        let mut head = String::new();
        loop { let mut line = String::new(); if reader.read_line(&mut line).unwrap_or(0) == 0 || line == "\r\n" { break } head += &line; }
        if head.is_empty() { continue; }
        let header = |name: &str| head.lines().find_map(|x| x.split_once(": ").filter(|x| x.0.eq_ignore_ascii_case(name)).map(|x| x.1.to_owned()));
        let mut body = vec![0; header("content-length").and_then(|x| x.parse().ok()).unwrap_or(0)];
        let _ = reader.read_exact(&mut body);
        let first = head.lines().next().unwrap().to_owned();
        let mut g = server.lock().unwrap();
        g.requests.push(first.clone());
        let done = |g: &Google| ("200 OK".to_owned(), String::new(), json!({"id": format!("new{}", g.sessions)}).to_string());
        let progress = |g: &Google| {
            let range = if g.received.is_empty() { String::new() } else { format!("Range: bytes=0-{}\r\n", g.received.len() - 1) };
            ("308 Resume Incomplete".to_owned(), range, String::new())
        };
        let (code, extra, reply) = if g.always_down && !first.contains("/token") {
            ("503 Down".into(), String::new(), String::new())
        } else if first.starts_with("POST /token") {
            if String::from_utf8_lossy(&body).contains("refresh_token=good") { ("200 OK".into(), String::new(), json!({"access_token": "access", "expires_in": 3600}).to_string()) }
            else { ("400 Bad".into(), String::new(), json!({"error": "invalid_grant"}).to_string()) }
        } else if first.starts_with("POST /upload") {
            assert_eq!(header("authorization").unwrap(), "Bearer access");
            assert_eq!(serde_json::from_slice::<Value>(&body).unwrap()["parents"][0], "folder");
            g.sessions += 1; g.received.clear();
            g.length = header("x-upload-content-length").unwrap().parse().unwrap();
            ("200 OK".into(), format!("Location: {address}/session{}\r\n", g.sessions), String::new())
        } else if first.starts_with("PUT /session") {
            let range = header("content-range").unwrap();
            if range.starts_with("bytes */") {
                if g.length > 0 && g.received.len() == g.length { done(&g) } else { progress(&g) }
            } else {
                let start: usize = range[6..range.find('-').unwrap()].parse().unwrap();
                assert_eq!(start, g.received.len(), "chunk sent at the wrong offset");
                if let Some(stop) = &g.stop_file { fs::write(stop, "").unwrap(); thread::sleep(Duration::from_millis(150)); }
                match if g.script.is_empty() { "ok" } else { g.script.remove(0) } {
                    "503" => ("503 Busy".into(), String::new(), String::new()),
                    "404" => ("404 Gone".into(), String::new(), String::new()),
                    "drop" => { g.received.extend(&body); continue }
                    kind => {
                        let n = if kind == "partial" { 256 * 1024 } else { body.len() };
                        g.received.extend(&body[..n]);
                        if g.received.len() == g.length { done(&g) } else { progress(&g) }
                    }
                }
            }
        } else if first.starts_with("PATCH /files/") {
            let id = first.split(['/', ' ', '?']).nth(3).unwrap().to_owned();
            g.trashed.push(id); ("200 OK".into(), String::new(), "{}".into())
        } else if first.starts_with("GET /files/") {
            let hash: String = Md5::digest(&g.received).iter().map(|x| format!("{x:02x}")).collect();
            let hash = if g.corrupt { "bad".into() } else { hash };
            ("200 OK".into(), String::new(), json!({"size": g.received.len().to_string(), "md5Checksum": hash, "trashed": false}).to_string())
        } else if first.starts_with("GET /files") {
            ("200 OK".into(), String::new(), json!({"files": g.listed}).to_string())
        } else { ("204 No Content".into(), String::new(), String::new()) };
        let _ = write!(stream, "HTTP/1.1 {code}\r\n{extra}Content-Length: {}\r\nConnection: close\r\n\r\n{reply}", reply.len());
    });
    let options = Options {
        endpoints: Endpoints { token: format!("{base}/token"), upload: format!("{base}/upload"), files: format!("{base}/files") },
        backoff: Duration::from_millis(1), sign_in_wait: Duration::from_millis(300),
    };
    (shared, options)
}

/// Incompressible, so the archive spans several upload chunks.
fn add_big_file(f: &Fixture) {
    let mut x = 0x9E37_79B9_7F4A_7C15u64;
    let bytes: Vec<u8> = (0..20 * 1024 * 1024 / 8).flat_map(|_| { x ^= x << 13; x ^= x >> 7; x ^= x << 17; x.to_le_bytes() }).collect();
    fs::write(f.at("src/big.dat"), bytes).unwrap();
}

fn upload_job(f: &Fixture) -> Value {
    let mut job = f.job();
    job["Upload"] = json!(true);
    job["DeleteLocal"] = json!(true);
    job
}

#[test]
fn filters_and_archives() {
    let f = Fixture::new("filters");
    fs::create_dir_all(f.at("src/replay")).unwrap();
    fs::write(f.at("src/replay/r.dat"), "x").unwrap();
    fs::create_dir_all(f.at("src/Cache")).unwrap();
    fs::write(f.at("src/Cache/c.dat"), "x").unwrap();
    fs::write(f.at("src/ignored.dat"), "x").unwrap();
    fs::write(f.at("launcher.json"), "\u{feff}{\"Keep\":1,\"SavedPassword\":\"x\",\"n\":[{\"AuthToken\":1}]}").unwrap();
    let mut job = f.job();
    job["Sources"] = json!([
        { "Path": f.at("src"), "Target": "game", "ConfigsOnly": true, "ExcludedFolders": ["replay"], "ExcludedPaths": ["game\\cache"] },
        { "Path": f.at("launcher.json"), "Target": "launcher.json", "SafeJson": true },
        { "Path": f.at("nope"), "Target": "optional" },
    ]);
    job["Ignored"] = json!(["GAME\\ignored", ""]);
    assert!(f.run(&job, &offline()), "{}", f.status());
    let mut names = f.names();
    names.sort();
    assert_eq!(names, ["game", "game/a.dat", "game/sub", "game/sub/b.cfg", "game/sub/empty", "launcher.json"]);
    let text = fs::read(f.at("extracted/launcher.json")).unwrap();
    assert_eq!(serde_json::from_slice::<Value>(&text).unwrap(), json!({"Keep": 1, "n": [{}]}));
    assert_eq!(f.status()["Phase"], "complete");
    assert_eq!(f.status()["Incomplete"], false);
    f.assert_clean();
}

#[test]
fn path_exclusions_only_affect_their_own_source() {
    // The same folder names are junk in plugin configs but real content in mods.
    let f = Fixture::new("models");
    for root in ["pluginConfigs/Foo", "models/My Mod"] {
        fs::create_dir_all(f.at(root).join("models")).unwrap();
        fs::write(f.at(root).join("models/x.mdl"), "x").unwrap();
        fs::write(f.at(root).join("keep.json"), "x").unwrap();
    }
    let mut job = f.job();
    job["Sources"] = json!([
        { "Path": f.at("pluginConfigs"), "Target": "pluginConfigs", "ExcludedPaths": ["models"] },
        { "Path": f.at("models"), "Target": "models" },
    ]);
    assert!(f.run(&job, &offline()), "{}", f.status());
    let names = f.names();
    assert!(names.contains(&"models/My Mod/models/x.mdl".to_owned()));
    assert!(names.contains(&"models/My Mod/keep.json".to_owned()));
    assert!(names.contains(&"pluginConfigs/Foo/keep.json".to_owned()));
    assert!(!names.iter().any(|x| x.starts_with("pluginConfigs/Foo/models")));
}

#[test]
fn locked_files_and_missing_folders_do_not_abort() {
    let f = Fixture::new("locked");
    let _held = OpenOptions::new().read(true).share_mode(0).open(f.at("src/a.dat")).unwrap();
    let mut job = f.job();
    job["Sources"].as_array_mut().unwrap().push(json!({ "Path": f.at("nope"), "Target": "mods", "Required": true }));
    assert!(f.run(&job, &offline()));
    assert_eq!(f.status()["Warnings"], 2);
    assert_eq!(f.status()["Incomplete"], true);
    assert!(f.names().contains(&"game/sub/b.cfg".to_owned()));
    assert!(!f.names().contains(&"game/a.dat".to_owned()));
}

#[test]
fn follows_junctions_without_looping() {
    let f = Fixture::new("links");
    fs::create_dir_all(f.at("elsewhere")).unwrap();
    fs::write(f.at("elsewhere/mod.txt"), "x").unwrap();
    for (link, target) in [("src/linked", "elsewhere"), ("elsewhere/back", "src"), ("src/self", "src")] {
        assert!(Command::new("cmd").args(["/c", "mklink", "/J"]).arg(f.at(link).to_string_lossy().replace('/', "\\")).arg(f.at(target).to_string_lossy().replace('/', "\\")).output().unwrap().status.success());
    }
    assert!(f.run(&f.job(), &offline()));
    let names = f.names();
    assert!(names.contains(&"game/linked/mod.txt".to_owned()));
    assert_eq!(names.iter().filter(|x| x.ends_with("a.dat")).count(), 1);
    f.assert_clean();
    assert!(f.at("elsewhere/mod.txt").exists(), "cleanup must not touch linked originals");
}

#[test]
fn writes_zip() {
    let f = Fixture::new("zip");
    let mut job = f.job();
    job["UseZip"] = json!(true);
    job["Archive"] = json!(f.at("out").join(format!("{NAME}.zip")));
    assert!(f.run(&job, &offline()), "{}", f.status());
    let mut zip = zip::ZipArchive::new(fs::File::open(f.at("out").join(format!("{NAME}.zip"))).unwrap()).unwrap();
    let mut text = String::new();
    zip.by_name("game/sub/b.cfg").unwrap().read_to_string(&mut text).unwrap();
    assert_eq!(text, "beta");
}

#[test]
fn prunes_only_old_recognised_archives() {
    let f = Fixture::new("prune");
    for name in ["Backup-FFXIV-2020-01-01 10-00-00-0000000.7z", "Backup-FFXIV-2020-01-02 10-00-00-0000000.zip", "Backup-FFXIV-important.7z", "Backup-FFXIV-2020-01-01 10-00-00-0000000.7z.bak", "photo.png"] {
        fs::write(f.at("out").join(name), "x").unwrap();
    }
    let mut job = f.job();
    job["DeleteOld"] = json!(true);
    job["BackupsToKeep"] = json!(2);
    assert!(f.run(&job, &offline()));
    let mut left: Vec<_> = fs::read_dir(f.at("out")).unwrap().map(|x| x.unwrap().file_name().into_string().unwrap()).collect();
    left.sort();
    assert_eq!(left, ["Backup-FFXIV-2020-01-01 10-00-00-0000000.7z.bak", "Backup-FFXIV-2020-01-02 10-00-00-0000000.zip", &format!("{NAME}.7z"), "Backup-FFXIV-important.7z", "photo.png"]);
    assert!(files::backup_time(Path::new("Backup-FFXIV-2020-01-01 10-00-00-000000.7z")).is_none());
}

#[test]
fn upload_survives_errors_and_prunes_drive() {
    let f = Fixture::new("upload");
    add_big_file(&f);
    let old = |id: &str, time: &str| json!({ "id": id, "name": format!("Backup-FFXIV-{id}"), "modifiedTime": time });
    let recent = chrono::Utc::now().to_rfc3339();
    let (g, options) = google(Google {
        script: vec!["503", "partial", "drop", "404", "ok"],
        listed: vec![old("old1", "2020-01-01T00:00:00.000Z"), old("recent", &recent), json!({"id": "other", "name": "My Backup-FFXIV-notes", "modifiedTime": "2020-01-01T00:00:00Z"})],
        ..Default::default()
    });
    let mut job = upload_job(&f);
    job["DeleteOld"] = json!(true);
    assert!(f.run(&job, &options), "{}", f.status());
    let g = g.lock().unwrap();
    assert_eq!(g.sessions, 2, "an expired session is replaced");
    assert_eq!(g.received.len(), g.length);
    assert_eq!(g.trashed, ["old1"]);
    assert!(!f.archive().exists(), "deleted only after verification");
    f.assert_clean();
    let log = fs::read_to_string(f.at("state/worker.log")).unwrap();
    assert!(!log.contains("access") && !log.contains("secret") && !log.contains("/session"));
}

#[test]
fn corrupt_upload_keeps_local_archive() {
    let f = Fixture::new("corrupt");
    let (g, options) = google(Google { corrupt: true, ..Default::default() });
    assert!(!f.run(&upload_job(&f), &options));
    assert!(f.archive().exists());
    assert_eq!(f.status()["Phase"], "failed");
    assert_eq!(g.lock().unwrap().trashed, ["new1"]);
}

#[test]
fn outage_is_resumed_from_where_it_stopped() {
    let f = Fixture::new("resume");
    add_big_file(&f);
    let (g, options) = google(Google::default());
    // First chunk arrives, then Google goes away.
    g.lock().unwrap().script = [vec!["ok"], vec!["503"; 40]].concat();
    // Every retry asks for the offset first, so failures only add up if those fail too.
    let watcher = { let g = g.clone(); thread::spawn(move || loop {
        let mut g = g.lock().unwrap();
        if !g.received.is_empty() { g.always_down = true; break; }
        drop(g); thread::sleep(Duration::from_millis(1));
    }) };
    assert!(!f.run(&upload_job(&f), &options));
    watcher.join().unwrap();
    assert!(f.archive().exists());
    assert!(f.at("state/pending.json").exists() && f.at("state/job.json").exists());
    assert!(!f.at("tmp/JustBackup-1").exists());
    { let mut g = g.lock().unwrap(); g.always_down = false; g.script.clear(); g.requests.clear(); }
    assert!(service::resume(&f.at("state"), &options), "{}", f.status());
    let g = g.lock().unwrap();
    assert_eq!(g.sessions, 1, "continues the same session");
    assert_eq!(g.received.len(), g.length);
    assert!(!f.archive().exists());
    f.assert_clean();
}

#[test]
fn crash_during_copy_is_cleaned_up() {
    let f = Fixture::new("crash");
    fs::write(f.at("state/job.json"), f.job().to_string()).unwrap();
    fs::create_dir_all(f.at("tmp/JustBackup-1/game")).unwrap();
    fs::write(f.at("out").join(format!("{NAME}.7z.partial")), "half").unwrap();
    assert!(!service::resume(&f.at("state"), &offline()));
    assert_eq!(f.status()["Phase"], "failed");
    f.assert_clean();
}

#[test]
fn stop_during_upload_keeps_archive_and_cancels_session() {
    let f = Fixture::new("stop");
    add_big_file(&f);
    let (g, options) = google(Google { stop_file: Some(f.at("state/stop")), ..Default::default() });
    assert!(!f.run(&upload_job(&f), &options));
    assert_eq!(f.status()["Phase"], "stopped");
    assert!(f.archive().exists());
    f.assert_clean();
    assert!(g.lock().unwrap().requests.iter().any(|x| x.starts_with("DELETE /session1")));
}

#[test]
fn waits_for_a_new_sign_in() {
    let f = Fixture::new("signin");
    fs::write(f.at("token"), r#"{"refresh_token":"revoked"}"#).unwrap();
    let (_g, mut options) = google(Google::default());
    assert!(!f.run(&upload_job(&f), &options));
    assert!(f.status()["Message"].as_str().unwrap().contains("sign in again"));
    assert!(f.archive().exists() && f.at("state/pending.json").exists());

    options.sign_in_wait = Duration::from_secs(20);
    let token = f.at("token");
    let signs_in = thread::spawn(move || { thread::sleep(Duration::from_millis(300)); fs::write(token, r#"{"refresh_token":"good"}"#).unwrap(); });
    assert!(service::resume(&f.at("state"), &options), "{}", f.status());
    signs_in.join().unwrap();
    f.assert_clean();
}

#[test]
fn only_one_worker_runs() {
    let f = Fixture::new("lock");
    let _held = OpenOptions::new().write(true).create(true).truncate(false).share_mode(0).open(f.at("state/lock")).unwrap();
    assert!(!f.run(&f.job(), &offline()));
    assert!(!f.archive().exists() && !f.at("state/status.json").exists());
}

#[test]
fn rejects_unsafe_paths() {
    let f = Fixture::new("unsafe");
    let mut job = f.job();
    job["TempDir"] = json!(f.at("src"));
    assert!(!f.run(&job, &offline()));
    let mut job = f.job();
    job["Sources"][0]["Target"] = json!("..\\..\\x");
    assert!(!f.run(&job, &offline()));
    assert!(f.at("src/a.dat").exists());
}
