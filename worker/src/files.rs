//! Collecting files into the staging folder, and pruning old local backups.
use crate::service::{Context, Fail, Job, Result, Source};
use std::{
    fs::{self, File},
    io::{self, Read, Write},
    path::{Path, PathBuf},
    thread,
    time::Duration,
};

struct Planned { from: PathBuf, to: PathBuf, safe_json: bool }

/// Copies every source into the staging folder. Files that cannot be read
/// (typically because something has them locked) are logged and skipped.
pub fn stage(ctx: &Context) -> Result<()> {
    let job = &ctx.job;
    fs::create_dir_all(&job.temp_dir)?;
    ctx.status("scanning", 0, 0, "Looking for files to back up");
    let mut plan = Vec::new();
    for source in &job.sources {
        let to = job.temp_dir.join(&source.target);
        if source.path.is_dir() {
            fs::create_dir_all(&to)?;
            let mut links = fs::canonicalize(&source.path).into_iter().collect();
            walk(ctx, source, &source.path, &source.target, &mut links, &mut plan)?;
        } else if source.path.is_file() {
            plan.push(Planned { from: source.path.clone(), to, safe_json: source.safe_json });
        } else if source.required {
            ctx.incomplete(&format!("Configured folder does not exist: {}", source.path.display()));
        }
    }

    let total = plan.len() as u64;
    let mut copied = 0u64;
    let mut buffer = vec![0u8; 1024 * 1024];
    for (index, item) in plan.iter().enumerate() {
        ctx.check_stop()?;
        let label = item.to.strip_prefix(&job.temp_dir).ok()
            .and_then(|x| x.components().next())
            .map(|x| x.as_os_str().to_string_lossy().into_owned())
            .unwrap_or_default();
        ctx.status("copying", index as u64, total, &label);
        let result = if item.safe_json { copy_safe_json(item) } else { copy(ctx, item, &mut buffer) };
        match result {
            Ok(()) => copied += 1,
            Err(Fail::Stopped) => return Err(Fail::Stopped),
            Err(Fail::Fatal(e)) => return Err(Fail::Fatal(e)),
            Err(Fail::Retry(e)) => {
                let _ = fs::remove_file(&item.to);
                ctx.warn(&format!("Skipped {}: {e}", item.from.display()));
            }
        }
        if job.copy_throttle > 0 { thread::sleep(Duration::from_millis(job.copy_throttle)); }
    }
    if copied == 0 { return Err(Fail::Fatal("No files could be copied, so no backup was created".into())); }
    ctx.status("copying", total, total, "");
    Ok(())
}

fn contains(text: &str, part: &str) -> bool {
    !part.is_empty() && text.contains(&part.to_lowercase())
}

fn walk(ctx: &Context, source: &Source, dir: &Path, relative: &Path, links: &mut Vec<PathBuf>, plan: &mut Vec<Planned>) -> Result<()> {
    ctx.check_stop()?;
    let job = &ctx.job;
    let entries = match fs::read_dir(dir) {
        Ok(entries) => entries,
        Err(e) => { ctx.warn(&format!("Skipped folder {}: {e}", dir.display())); return Ok(()); }
    };
    for entry in entries {
        let entry = match entry {
            Ok(entry) => entry,
            Err(e) => { ctx.warn(&format!("Could not list {}: {e}", dir.display())); continue; }
        };
        let path = entry.path();
        let relative = relative.join(entry.file_name());
        let full = path.to_string_lossy().to_lowercase();
        let inside = relative.to_string_lossy().to_lowercase();
        if source.excluded_paths.iter().any(|x| contains(&inside, x)) { continue; }
        if job.ignored.iter().any(|x| contains(&full, x) || contains(&inside, x)) { continue; }

        let is_link = entry.file_type().map(|x| x.is_symlink()).unwrap_or(false);
        // Follows links: people keep mod folders on other drives that way.
        if path.is_dir() {
            let name = entry.file_name().to_string_lossy().to_lowercase();
            if source.excluded_folders.iter().any(|x| x.to_lowercase() == name) { continue; }
            if path == job.temp_dir { continue; }
            let mut pushed = false;
            if is_link {
                let Ok(real) = fs::canonicalize(&path) else { continue };
                if links.iter().any(|x| x.starts_with(&real)) {
                    ctx.log(&format!("Not following recursive link {}", path.display()));
                    continue;
                }
                links.push(real);
                pushed = true;
            }
            fs::create_dir_all(job.temp_dir.join(&relative))?;
            walk(ctx, source, &path, &relative, links, plan)?;
            if pushed { links.pop(); }
        } else {
            if source.configs_only && !(full.ends_with(".dat") || full.ends_with(".cfg")) { continue; }
            // Never nest earlier backups if the output folder is itself a source.
            if job.archive.parent() == Some(dir) && backup_time(&path).is_some() { continue; }
            plan.push(Planned { from: path, to: job.temp_dir.join(&relative), safe_json: false });
        }
    }
    Ok(())
}

/// Read problems are `Retry` (skip this file); staging problems are `Fatal`.
fn copy(ctx: &Context, item: &Planned, buffer: &mut [u8]) -> Result<()> {
    // Rust opens with full sharing, so files the game holds open are readable
    // unless it denied sharing altogether.
    let unreadable = |e: io::Error| Fail::Retry(e.to_string());
    let mut input = File::open(&item.from).map_err(unreadable)?;
    let staging = |e: io::Error| Fail::Fatal(format!("Could not write temporary file {}: {e}", item.to.display()));
    let mut output = File::create(&item.to).map_err(staging)?;
    loop {
        ctx.check_stop()?;
        let n = input.read(buffer).map_err(unreadable)?;
        if n == 0 { return Ok(()); }
        output.write_all(&buffer[..n]).map_err(staging)?;
    }
}

/// XIVLauncher's configuration is exported without credentials. If it cannot be
/// parsed it is skipped, never copied verbatim.
fn copy_safe_json(item: &Planned) -> Result<()> {
    let skip = |e: String| Fail::Retry(e);
    let bytes = fs::read(&item.from).map_err(|e| skip(e.to_string()))?;
    let bytes = bytes.strip_prefix(b"\xef\xbb\xbf").unwrap_or(&bytes);
    let mut value: serde_json::Value = serde_json::from_slice(bytes).map_err(|e| skip(e.to_string()))?;
    sanitize(&mut value);
    fs::write(&item.to, serde_json::to_vec_pretty(&value).map_err(|e| skip(e.to_string()))?)?;
    Ok(())
}

fn sanitize(value: &mut serde_json::Value) {
    match value {
        serde_json::Value::Object(map) => {
            map.retain(|key, _| {
                let key = key.to_lowercase();
                !["password", "token", "secret", "otp", "credential"].iter().any(|x| key.contains(x))
            });
            map.values_mut().for_each(sanitize);
        }
        serde_json::Value::Array(items) => items.iter_mut().for_each(sanitize),
        _ => {}
    }
}

/// Local time from `Backup-FFXIV-yyyy-MM-dd HH-mm-ss-fffffff.(7z|zip)`, or
/// `None` for anything that is not exactly one of our archives.
pub fn backup_time(path: &Path) -> Option<chrono::NaiveDateTime> {
    let name = path.file_name()?.to_str()?;
    let stamp = name.strip_prefix("Backup-FFXIV-")?;
    let stamp = stamp.strip_suffix(".7z").or_else(|| stamp.strip_suffix(".zip"))?;
    let (seconds, fraction) = stamp.rsplit_once('-')?;
    if fraction.len() != 7 || !fraction.bytes().all(|x| x.is_ascii_digit()) { return None; }
    chrono::NaiveDateTime::parse_from_str(seconds, "%Y-%m-%d %H-%M-%S").ok()
}

pub fn remove_old_backups(ctx: &Context) -> io::Result<()> {
    let job = &ctx.job;
    let Some(folder) = job.archive.parent() else { return Ok(()) };
    let mut backups: Vec<_> = fs::read_dir(folder)?
        .flatten()
        .map(|x| x.path())
        .filter_map(|path| backup_time(&path).map(|time| (time, path)))
        .collect();
    backups.sort_by(|a, b| b.cmp(a));
    let cutoff = chrono::Local::now().naive_local() - chrono::Duration::days(job.days_to_keep.into());
    for (time, path) in backups.into_iter().skip(job.backups_to_keep) {
        if time >= cutoff || path == job.archive { continue; }
        let result = if job.recycle { recycle(&path) } else { fs::remove_file(&path) };
        match result {
            Ok(()) => ctx.log(&format!("Deleted outdated backup {}", path.display())),
            Err(e) => ctx.warn(&format!("Could not delete outdated backup {}: {e}", path.display())),
        }
    }
    Ok(())
}

fn recycle(path: &Path) -> io::Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::UI::Shell::*;
    // SHFileOperation takes a double-null-terminated list.
    let from: Vec<u16> = path.as_os_str().encode_wide().chain([0, 0]).collect();
    let mut operation: SHFILEOPSTRUCTW = unsafe { std::mem::zeroed() };
    operation.wFunc = FO_DELETE;
    operation.pFrom = from.as_ptr();
    operation.fFlags = (FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_NOERRORUI | FOF_SILENT) as u16;
    let code = unsafe { SHFileOperationW(&mut operation) };
    if code != 0 || operation.fAnyOperationsAborted != 0 {
        return Err(io::Error::other(format!("recycle bin error {code}")));
    }
    Ok(())
}

/// Removes staging folders that crashed or older versions left behind.
pub fn remove_abandoned_staging(job: &Job, log: impl Fn(&str)) {
    let Some(entries) = job.temp_dir.parent().and_then(|x| fs::read_dir(x).ok()) else { return };
    let day_ago = chrono::Utc::now().timestamp_millis() - 24 * 60 * 60 * 1000;
    for path in entries.flatten().map(|x| x.path()) {
        let created = path.file_name().and_then(|x| x.to_str())
            .and_then(|x| x.strip_prefix("JustBackup-"))
            .and_then(|x| x.parse::<i64>().ok());
        if created.is_some_and(|x| x < day_ago) && path != job.temp_dir && path.is_dir() {
            match fs::remove_dir_all(&path) {
                Ok(()) => log(&format!("Removed abandoned temporary folder {}", path.display())),
                Err(e) => log(&format!("Could not remove abandoned temporary folder {}: {e}", path.display())),
            }
        }
    }
}
