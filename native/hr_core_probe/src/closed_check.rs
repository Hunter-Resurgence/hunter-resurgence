//! The release's check of the closed part it packs (`main.rs`). The load happens in a process of its own, so that a file that crashes or hangs ends that
//! process and is named here.

use hr_core::block::{self, LaunchBlock};
use hr_core::closed;
use std::ffi::{CString, OsString};
use std::io::Read;
use std::os::windows::ffi::OsStrExt;
use std::path::Path;
use std::process::{Command, ExitCode, Stdio};
use std::time::{Duration, Instant};

pub const CHECK: &str = "closed";
/// The process [`CHECK`] starts.
pub const LOAD: &str = "closed-load";

/// How long the file may take, as long as the launcher gives it.
const WITHIN: Duration = Duration::from_secs(10);

pub fn run(mode: &str, path: Option<OsString>) -> ExitCode {
    let Some(path) = path.as_deref().map(Path::new).filter(|p| p.is_absolute()) else {
        eprintln!(
            "usage: hr_core_probe.exe closed <full path of {}>",
            closed::DLL
        );
        return ExitCode::from(2);
    };
    let Some(build) = closed::BUILD else {
        return failed("not expected: this build names no closed part");
    };
    match mode {
        LOAD => load(path, build),
        _ => check(path),
    }
}

fn check(path: &Path) -> ExitCode {
    if !path.is_file() {
        return failed("not there");
    }
    let mut child = match std::env::current_exe().and_then(|exe| {
        Command::new(exe)
            .arg(LOAD)
            .arg(path)
            .stdout(Stdio::piped())
            .spawn()
    }) {
        Ok(child) => child,
        Err(e) => return failed(&format!("the check could not be started: {e}")),
    };
    let started = Instant::now();
    let status = loop {
        match child.try_wait() {
            Ok(Some(status)) => break status,
            Ok(None) if started.elapsed() < WITHIN => std::thread::sleep(Duration::from_millis(10)),
            _ => {
                let _ = child.kill();
                let _ = child.wait();
                return failed("hung");
            }
        }
    };
    let mut said = String::new();
    if let Some(mut out) = child.stdout.take() {
        let _ = out.read_to_string(&mut said);
    }
    match (status.code(), said.trim()) {
        (Some(0), "ran") => {
            println!("ran");
            ExitCode::SUCCESS
        }
        (Some(1), why) if !why.is_empty() => failed(why),
        (code, _) => failed(&format!(
            "crashed (exit code 0x{:08X})",
            code.unwrap_or_default()
        )),
    }
}

fn load(path: &Path, build: &str) -> ExitCode {
    let mut report = [0u8; 1024];
    // SAFETY: a block of plain numbers and byte arrays.
    let mut block: LaunchBlock = unsafe { core::mem::zeroed() };
    block.magic = block::MAGIC;
    block.abi = block::ABI;
    block.report = report.as_mut_ptr() as u32;
    block.report_cap = report.len() as u32;
    // a fix of a Borderless start only is answered for when the start is one
    block.flags = block::flags::FRAMELESS;
    // every awake fix is also one to leave out: the file answers for each that it holds, and runs none
    let awake = closed::awake();
    let Ok(skip) = CString::new(awake.as_str()) else {
        return failed("a bad list of fixes");
    };
    block.skip = skip.as_ptr() as u32;
    let path: Vec<u16> = path.as_os_str().encode_wide().chain([0]).collect();
    // SAFETY: the block, its report and its list are this function's alone.
    if let Err(why) = unsafe { closed::load(&path, &mut block, &awake, build) } {
        return failed(&format!("could not be loaded ({why})"));
    }
    let lacking: Vec<&str> = awake
        .split(',')
        // SAFETY: as above; the file has returned.
        .filter(|id| !id.is_empty() && !unsafe { block::reported(&block, id) })
        .collect();
    if !lacking.is_empty() {
        return failed(&format!("it lacks {}", lacking.join(", ")));
    }
    println!("ran");
    ExitCode::SUCCESS
}

fn failed(state: &str) -> ExitCode {
    println!("{state}");
    ExitCode::FAILURE
}
