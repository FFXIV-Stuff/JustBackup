// No console: the worker must never flash a window over the game.
#![cfg_attr(not(test), windows_subsystem = "windows")]

mod drive;
mod files;
mod service;
#[cfg(test)]
mod tests;

use std::{env, os::windows::process::CommandExt, path::Path, process::Command};

const DETACHED_PROCESS: u32 = 0x0000_0008;
const CREATE_NEW_PROCESS_GROUP: u32 = 0x0000_0200;
const CREATE_BREAKAWAY_FROM_JOB: u32 = 0x0100_0000;

/// `start-run <job.json>`     launch a new backup, detached from the game
/// `start-resume <state dir>` finish or clean up an interrupted backup, detached
/// `run` / `resume`           the same work in this process
fn main() {
    let args: Vec<String> = env::args().collect();
    let [_, mode, path] = args.as_slice() else { std::process::exit(2) };
    let ok = match mode.as_str() {
        "start-run" => detach("run", path),
        "start-resume" => detach("resume", path),
        "run" => service::run(Path::new(path), &service::Options::default()),
        "resume" => service::resume(Path::new(path), &service::Options::default()),
        _ => std::process::exit(2),
    };
    std::process::exit(if ok { 0 } else { 1 });
}

/// Re-launch ourselves so the long-lived process is neither a child of the game
/// nor, when the launcher permits it, a member of the game's job object.
fn detach(mode: &str, path: &str) -> bool {
    let Ok(exe) = env::current_exe() else { return false };
    let base = DETACHED_PROCESS | CREATE_NEW_PROCESS_GROUP;
    [base | CREATE_BREAKAWAY_FROM_JOB, base]
        .iter()
        .any(|flags| Command::new(&exe).args([mode, path]).creation_flags(*flags).spawn().is_ok())
}
