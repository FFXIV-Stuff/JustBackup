//! The life of one backup: stage, archive, upload, verify, prune, clean up.
//!
//! Everything the plugin needs to reconnect is kept in the state folder:
//!   lock          held open exclusively while a worker is running
//!   job.json      the unfinished job, deleted once it is over
//!   pending.json  exists once the archive is complete; what is left to do
//!   status.json   progress and the final result
//!   stop          created by the plugin to request cancellation
//!   worker.log    details of the most recent job
use crate::{drive::{Drive, Endpoints}, files};
use serde::{Deserialize, Serialize};
use std::{
    cell::{Cell, RefCell},
    fs::{self, File, OpenOptions},
    io::{self, BufRead, Read, Write},
    os::windows::{fs::OpenOptionsExt, process::CommandExt},
    path::{Component, Path, PathBuf},
    process::{Command, Stdio},
    thread,
    time::{Duration, Instant, SystemTime, UNIX_EPOCH},
};

const CREATE_NO_WINDOW: u32 = 0x0800_0000;
const MAX_ATTEMPTS: u32 = 5;

#[derive(Debug)]
pub enum Fail {
    Stopped,
    /// Worth another try later, such as the network being down.
    Retry(String),
    Fatal(String),
}
pub type Result<T> = std::result::Result<T, Fail>;
impl From<io::Error> for Fail {
    fn from(e: io::Error) -> Self { Fail::Fatal(e.to_string()) }
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct Job {
    pub id: String,
    pub state_dir: PathBuf,
    pub temp_dir: PathBuf,
    pub archive: PathBuf,
    pub seven_zip: PathBuf,
    pub threads: usize,
    pub fast: bool,
    pub use_zip: bool,
    pub copy_throttle: u64,
    pub ignored: Vec<String>,
    pub sources: Vec<Source>,
    pub delete_old: bool,
    pub days_to_keep: u32,
    pub backups_to_keep: usize,
    pub recycle: bool,
    pub upload: bool,
    pub delete_local: bool,
    pub drive_folder_id: String,
    pub client_id: String,
    pub client_secret: String,
    pub token_file: PathBuf,
}

#[derive(Deserialize)]
#[serde(rename_all = "PascalCase")]
pub struct Source {
    pub path: PathBuf,
    pub target: PathBuf,
    /// Only copy .dat and .cfg files.
    #[serde(default)]
    pub configs_only: bool,
    /// Strip credentials from this JSON file.
    #[serde(default)]
    pub safe_json: bool,
    /// Report the backup as incomplete when this does not exist.
    #[serde(default)]
    pub required: bool,
    #[serde(default)]
    pub excluded_folders: Vec<String>,
    /// Skip anything whose path inside the archive contains one of these.
    #[serde(default)]
    pub excluded_paths: Vec<String>,
}

#[derive(Serialize, Deserialize, Default, Clone)]
#[serde(rename_all = "PascalCase")]
pub struct Pending {
    pub job_id: String,
    pub attempts: u32,
    /// Google's resumable upload address, once one was issued.
    pub session: Option<String>,
    pub uploaded: bool,
}

#[derive(Serialize)]
#[serde(rename_all = "PascalCase")]
struct Status<'a> {
    job_id: &'a str,
    phase: &'a str,
    completed: u64,
    total: u64,
    message: &'a str,
    warnings: u64,
    incomplete: bool,
    updated: u64,
}

/// Timings and addresses that tests replace.
pub struct Options { pub endpoints: Endpoints, pub backoff: Duration, pub sign_in_wait: Duration }
impl Default for Options {
    fn default() -> Self {
        Options { endpoints: Endpoints::default(), backoff: Duration::from_secs(1), sign_in_wait: Duration::from_secs(300) }
    }
}

pub struct Context<'a> {
    pub job: Job,
    pub options: &'a Options,
    pub pending: RefCell<Pending>,
    log: RefCell<Option<File>>,
    warnings: Cell<u64>,
    incomplete: Cell<bool>,
    written: RefCell<Option<(String, Instant)>>,
    stop_checked: Cell<Option<Instant>>,
}

impl Context<'_> {
    pub fn log(&self, message: &str) {
        if let Some(file) = self.log.borrow_mut().as_mut() {
            let _ = writeln!(file, "{} {message}", chrono::Local::now().format("%Y-%m-%d %H:%M:%S"));
        }
    }

    pub fn warn(&self, message: &str) {
        self.warnings.set(self.warnings.get() + 1);
        self.log(message);
    }

    pub fn incomplete(&self, message: &str) {
        self.incomplete.set(true);
        self.warn(message);
    }

    /// Progress is best effort; failing to report it must not end the backup.
    pub fn status(&self, phase: &str, completed: u64, total: u64, message: &str) {
        if let Some((last, at)) = &*self.written.borrow() {
            if last == phase && completed != total && at.elapsed() < Duration::from_millis(250) { return; }
        }
        if self.write_status(phase, completed, total, message).is_ok() {
            *self.written.borrow_mut() = Some((phase.to_owned(), Instant::now()));
        }
    }

    fn write_status(&self, phase: &str, completed: u64, total: u64, message: &str) -> io::Result<()> {
        let updated = SystemTime::now().duration_since(UNIX_EPOCH).unwrap_or_default().as_millis() as u64;
        write_json(&self.job.state_dir.join("status.json"), &Status {
            job_id: &self.job.id, phase, completed, total, message,
            warnings: self.warnings.get(), incomplete: self.incomplete.get(), updated,
        })
    }

    pub fn check_stop(&self) -> Result<()> {
        if self.stop_checked.get().is_some_and(|x| x.elapsed() < Duration::from_millis(100)) { return Ok(()); }
        if self.job.state_dir.join("stop").exists() { return Err(Fail::Stopped); }
        self.stop_checked.set(Some(Instant::now()));
        Ok(())
    }

    pub fn sleep(&self, duration: Duration) -> Result<()> {
        let end = Instant::now() + duration;
        loop {
            self.check_stop()?;
            let left = end.saturating_duration_since(Instant::now());
            if left.is_zero() { return Ok(()); }
            thread::sleep(left.min(Duration::from_millis(200)));
        }
    }

    pub fn update_pending(&self, change: impl FnOnce(&mut Pending)) -> io::Result<()> {
        change(&mut self.pending.borrow_mut());
        write_json(&self.job.state_dir.join("pending.json"), &*self.pending.borrow())
    }
}

/// Written beside the target and renamed, so readers never see half a file.
fn write_json(path: &Path, value: &impl Serialize) -> io::Result<()> {
    let temporary = path.with_extension("json.new");
    fs::write(&temporary, serde_json::to_vec(value)?)?;
    let mut result = Ok(());
    for _ in 0..10 {
        result = fs::rename(&temporary, path);
        if result.is_ok() { break; }
        thread::sleep(Duration::from_millis(20));
    }
    result
}

fn read_job(path: &Path) -> io::Result<Job> {
    let job: Job = serde_json::from_slice(&fs::read(path)?)?;
    let named = |path: &Path, prefix: &str| {
        path.is_absolute() && path.file_name().is_some_and(|x| x.to_string_lossy().starts_with(prefix))
    };
    // The staging folder gets deleted recursively, so be strict about it.
    if !named(&job.temp_dir, "JustBackup-") || !named(&job.archive, "Backup-FFXIV-") || !job.state_dir.is_absolute() {
        return Err(io::Error::new(io::ErrorKind::InvalidInput, "Unsafe backup job paths"));
    }
    if job.sources.iter().any(|x| x.target.as_os_str().is_empty() || !x.target.components().all(|c| matches!(c, Component::Normal(_)))) {
        return Err(io::Error::new(io::ErrorKind::InvalidInput, "Unsafe archive target path"));
    }
    Ok(job)
}

/// The handle denies all sharing and is released by Windows however we exit.
fn lock(state: &Path) -> Option<File> {
    for _ in 0..20 {
        if let Ok(file) = OpenOptions::new().write(true).create(true).truncate(false).share_mode(0).open(state.join("lock")) {
            return Some(file);
        }
        // The plugin briefly opens this file to see whether we are running.
        thread::sleep(Duration::from_millis(100));
    }
    None
}

fn partial(job: &Job) -> PathBuf {
    let mut name = job.archive.clone().into_os_string();
    name.push(".partial");
    name.into()
}

fn remove_working_files(job: &Job) -> io::Result<()> {
    let _ = fs::remove_file(partial(job));
    match fs::remove_dir_all(&job.temp_dir) {
        Err(e) if e.kind() != io::ErrorKind::NotFound => Err(e),
        _ => Ok(()),
    }
}

pub fn run(job_file: &Path, options: &Options) -> bool {
    let Ok(job) = read_job(job_file) else { return false };
    let state = job.state_dir.clone();
    if fs::create_dir_all(&state).is_err() { return false; }
    let Some(_lock) = lock(&state) else { let _ = fs::remove_file(job_file); return false };

    let current = state.join("job.json");
    if let Ok(previous) = read_job(&current) { let _ = remove_working_files(&previous); }
    let _ = fs::remove_file(state.join("pending.json"));
    let _ = fs::remove_file(state.join("stop"));
    if job_file != current && fs::rename(job_file, &current).is_err() { return false; }
    let log = File::create(state.join("worker.log")).ok();
    execute(job, options, log, None)
}

pub fn resume(state: &Path, options: &Options) -> bool {
    let Some(_lock) = lock(state) else { return false };
    let Ok(job) = read_job(&state.join("job.json")) else { return false };
    let pending = fs::read(state.join("pending.json")).ok()
        .and_then(|x| serde_json::from_slice::<Pending>(&x).ok())
        .filter(|x| x.job_id == job.id);
    let _ = fs::remove_file(state.join("stop"));
    let log = OpenOptions::new().append(true).create(true).open(state.join("worker.log")).ok();
    match pending {
        Some(pending) => execute(job, options, log, Some(pending)),
        None => {
            let ctx = context(job, options, log, Pending::default());
            finish(&ctx, Err(Fail::Fatal("The previous backup was interrupted before its archive was finished".into())))
        }
    }
}

fn context(job: Job, options: &Options, log: Option<File>, pending: Pending) -> Context<'_> {
    Context {
        job, options, pending: RefCell::new(pending), log: RefCell::new(log), warnings: Cell::new(0),
        incomplete: Cell::new(false), written: RefCell::new(None), stop_checked: Cell::new(None),
    }
}

fn execute(job: Job, options: &Options, log: Option<File>, pending: Option<Pending>) -> bool {
    use windows_sys::Win32::System::Threading::*;
    // Child processes such as 7-Zip inherit the lower priority.
    unsafe { SetPriorityClass(GetCurrentProcess(), BELOW_NORMAL_PRIORITY_CLASS); }
    let resuming = pending.is_some();
    let ctx = context(job, options, log, pending.unwrap_or_default());
    let result = if resuming { ctx.log("Resuming interrupted backup"); Ok(()) } else { create(&ctx) };
    let result = result.and_then(|_| deliver(&ctx, resuming));
    finish(&ctx, result)
}

/// Produces the finished archive.
fn create(ctx: &Context) -> Result<()> {
    use windows_sys::Win32::System::Threading::*;
    let job = &ctx.job;
    ctx.log(&format!("Creating {}", job.archive.display()));
    let folder = job.archive.parent().ok_or_else(|| Fail::Fatal("Invalid backup folder".into()))?;
    fs::create_dir_all(folder).map_err(|e| Fail::Fatal(format!("Could not create backup folder: {e}")))?;
    files::remove_abandoned_staging(job, |x| ctx.log(x));

    // Background mode also lowers disk priority, which matters while playing.
    let thread = unsafe { GetCurrentThread() };
    let lowered = unsafe { SetThreadPriority(thread, THREAD_MODE_BACKGROUND_BEGIN) } != 0;
    let staged = files::stage(ctx);
    if lowered { unsafe { SetThreadPriority(thread, THREAD_MODE_BACKGROUND_END); } }
    staged?;

    if job.use_zip { archive_zip(ctx)? } else { archive_7z(ctx)? }
    fs::rename(partial(job), &job.archive)?;
    ctx.update_pending(|x| x.job_id = job.id.clone())?;
    if let Err(e) = remove_working_files(job) { ctx.warn(&format!("Could not delete temporary files: {e}")); }
    Ok(())
}

/// Uploads and prunes. Every step can be repeated after an interruption.
fn deliver(ctx: &Context, resuming: bool) -> Result<()> {
    let job = &ctx.job;
    if resuming {
        let _ = remove_working_files(job);
        ctx.update_pending(|x| x.attempts += 1)?;
        if ctx.pending.borrow().attempts > MAX_ATTEMPTS {
            return Err(Fail::Fatal("Gave up after several interrupted attempts".into()));
        }
    }
    if job.upload {
        let mut drive = Drive::new(ctx)?;
        let uploaded = ctx.pending.borrow().uploaded;
        if !uploaded {
            if !job.archive.is_file() { return Err(Fail::Fatal("The local archive was removed before it was uploaded".into())); }
            drive.upload()?;
            ctx.update_pending(|x| x.uploaded = true)?;
        }
        // Only reached once Google holds a copy with a matching checksum.
        if job.delete_local && job.archive.exists() {
            match fs::remove_file(&job.archive) {
                Ok(()) => ctx.log("Deleted local archive after upload"),
                Err(e) => ctx.warn(&format!("Could not delete the uploaded local archive: {e}")),
            }
        }
        if job.delete_old {
            ctx.status("cleaning", 0, 0, "Removing old Google Drive backups");
            match drive.remove_old_backups() {
                Err(Fail::Stopped) => return Err(Fail::Stopped),
                Err(Fail::Retry(e) | Fail::Fatal(e)) => ctx.warn(&format!("Could not remove old Google Drive backups: {e}")),
                Ok(()) => {}
            }
        }
    }
    if job.delete_old {
        ctx.status("cleaning", 0, 0, "Removing old local backups");
        if let Err(e) = files::remove_old_backups(ctx) { ctx.warn(&format!("Could not remove old backups: {e}")); }
    }
    Ok(())
}

fn finish(ctx: &Context, result: Result<()>) -> bool {
    let job = &ctx.job;
    let state = &job.state_dir;
    if let Err(e) = remove_working_files(job) { ctx.warn(&format!("Could not delete temporary files: {e}")); }
    let kept = if job.archive.is_file() { format!(". The archive was kept at {}", job.archive.display()) } else { String::new() };
    let mut keep_job = false;
    let (phase, message) = match &result {
        Ok(()) => ("complete", "Backup complete".to_owned()),
        Err(Fail::Stopped) => ("stopped", format!("Backup stopped{kept}")),
        Err(Fail::Fatal(e)) => ("failed", format!("{}{kept}", e.trim_end_matches('.'))),
        Err(Fail::Retry(e)) => {
            keep_job = state.join("pending.json").exists();
            let again = if keep_job { ". It will be retried the next time the game starts" } else { "" };
            ("failed", format!("{e}{kept}{again}"))
        }
    };
    ctx.log(&message);
    let _ = ctx.write_status(phase, 1, 1, &message);
    if !keep_job {
        let _ = fs::remove_file(state.join("job.json"));
        let _ = fs::remove_file(state.join("pending.json"));
    }
    let _ = fs::remove_file(state.join("stop"));
    result.is_ok()
}

fn archive_7z(ctx: &Context) -> Result<()> {
    let job = &ctx.job;
    ctx.status("archiving", 0, 100, "Creating archive");
    let mut child = Command::new(&job.seven_zip)
        .args(["a", "-t7z", "-m0=LZMA2", if job.fast { "-mx1" } else { "-mx9" }, "-bsp1", "-y"])
        .arg(format!("-mmt{}", job.threads.max(1)))
        .arg(partial(job))
        .arg(job.temp_dir.join("*"))
        .creation_flags(CREATE_NO_WINDOW)
        .stdin(Stdio::null()).stdout(Stdio::piped()).stderr(Stdio::piped())
        .spawn()
        .map_err(|e| Fail::Fatal(format!("Could not start 7-Zip: {e}")))?;
    let (send, percents) = std::sync::mpsc::channel();
    let stdout = child.stdout.take().unwrap();
    let mut stderr = child.stderr.take().unwrap();
    let progress = thread::spawn(move || {
        // Progress updates are separated by carriage returns.
        let mut reader = io::BufReader::new(stdout);
        let mut chunk = Vec::new();
        while reader.read_until(b'\r', &mut chunk).unwrap_or(0) > 0 {
            let text = String::from_utf8_lossy(&chunk);
            if let Some(percent) = text.split_whitespace().filter_map(|x| x.strip_suffix('%')?.parse::<u64>().ok()).last() {
                let _ = send.send(percent);
            }
            chunk.clear();
        }
    });
    let errors = thread::spawn(move || {
        let mut bytes = Vec::new();
        let _ = stderr.read_to_end(&mut bytes);
        String::from_utf8_lossy(&bytes).trim().to_owned()
    });
    let outcome = loop {
        if let Err(e) = ctx.check_stop() {
            let _ = child.kill();
            let _ = child.wait();
            return Err(e);
        }
        if let Some(percent) = percents.try_iter().last() { ctx.status("archiving", percent.min(100), 100, "Creating archive"); }
        if let Some(outcome) = child.try_wait()? { break outcome; }
        thread::sleep(Duration::from_millis(100));
    };
    let _ = progress.join();
    let errors = errors.join().unwrap_or_default();
    if !outcome.success() {
        ctx.log(&errors);
        return Err(Fail::Fatal(format!("7-Zip failed ({outcome})")));
    }
    Ok(())
}

/// The bundled 7zr.exe only handles .7z, so .zip archives are written here.
fn archive_zip(ctx: &Context) -> Result<()> {
    let job = &ctx.job;
    let failed = |e: zip::result::ZipError| Fail::Fatal(format!("Could not create zip archive: {e}"));
    let mut folders = vec![job.temp_dir.clone()];
    let mut entries = Vec::new();
    let mut total = 0;
    while let Some(folder) = folders.pop() {
        for entry in fs::read_dir(folder)? {
            let entry = entry?;
            let is_dir = entry.file_type()?.is_dir();
            if is_dir { folders.push(entry.path()); } else { total += entry.metadata()?.len(); }
            entries.push((entry.path(), is_dir));
        }
    }
    let options = zip::write::SimpleFileOptions::default()
        .compression_method(zip::CompressionMethod::Deflated)
        .large_file(true);
    let mut output = zip::ZipWriter::new(io::BufWriter::new(File::create(partial(job))?));
    let mut buffer = vec![0u8; 1024 * 1024];
    let mut done = 0u64;
    for (path, is_dir) in entries {
        let name = path.strip_prefix(&job.temp_dir).unwrap_or(&path).to_string_lossy().replace('\\', "/");
        if is_dir { output.add_directory(name, options).map_err(failed)?; continue; }
        output.start_file(name, options).map_err(failed)?;
        let mut input = File::open(&path)?;
        loop {
            ctx.check_stop()?;
            let n = input.read(&mut buffer)?;
            if n == 0 { break; }
            output.write_all(&buffer[..n])?;
            done += n as u64;
            ctx.status("archiving", done * 100 / total.max(1), 100, "Creating archive");
        }
    }
    output.finish().map_err(failed)?.flush()?;
    Ok(())
}
