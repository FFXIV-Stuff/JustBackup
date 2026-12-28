use std::{env, io::{BufRead, BufReader}, process::{Command, Stdio}};

fn main() -> Result<(), Box<dyn std::error::Error>> {
    let args: Vec<String> = env::args().collect();
    if args.len() < 5 { eprintln!("usage: justbackup-worker <7zr> <archive> <temp> <threads> [fast]"); std::process::exit(2); }
    let mut command = Command::new(&args[1]);
    command.args(["a", "-m0=LZMA2"]);
    command.arg(if args.get(5).map(|x| x == "fast").unwrap_or(false) { "-mx1" } else { "-mx9" });
    command.args(["-t7z", &format!("-mmt{}", args[4]), "-bsp1", &args[2]]);
    command.arg(format!("{}\\*", args[3]));
    command.stdout(Stdio::piped()).stderr(Stdio::piped());
    let mut child = command.spawn()?;
    if let Some(stdout) = child.stdout.take() { for line in BufReader::new(stdout).lines() { println!("{}", line?); } }
    let status = child.wait()?;
    std::process::exit(status.code().unwrap_or(1));
}
