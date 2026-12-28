//! The download against a local server: which release is taken, and what happens when the connection, the server or the disk fails.

mod server;

use installer::download::{Download, End, Failure, Gate, Phase, Progress};
use installer::http::Url;
use server::{Fault, Release, Server};
use std::cell::RefCell;
use std::path::PathBuf;
use std::time::Duration;

struct Case {
    server: Server,
    folder: PathBuf,
    download: Download,
}

impl Case {
    fn new(name: &str, faults: impl IntoIterator<Item = Fault>) -> Case {
        let folder =
            std::env::temp_dir().join(format!("installer-test-{}-{name}", std::process::id()));
        let download = Download::new(folder.clone());
        Case {
            server: Server::start(release("1.2.3", 1), faults, Duration::ZERO),
            folder,
            download,
        }
    }

    fn run(&mut self) -> Result<Vec<Progress>, End> {
        let seen = RefCell::new(Vec::new());
        let setup = Url::parse(self.server.setup).unwrap();
        self.download.run(&setup, &Gate::default(), &|p| {
            seen.borrow_mut().push(p.clone())
        })?;
        Ok(seen.into_inner())
    }

    fn file(&self) -> Vec<u8> {
        std::fs::read(self.download.path()).unwrap()
    }
}

impl Drop for Case {
    fn drop(&mut self) {
        let _ = std::fs::remove_dir_all(&self.folder);
    }
}

/// 300 KB that differ by version and by place.
fn release(version: &'static str, seed: u32) -> Release {
    let file = (0..75_000u32)
        .flat_map(|i| (i * 7 + seed).to_le_bytes())
        .collect();
    Release { version, file }
}

const HALF: usize = 150_000;

#[test]
fn takes_the_release_the_fixed_address_leads_to() {
    let mut case = Case::new("newest", []);
    let seen = case.run().unwrap();
    assert_eq!(case.file(), release("1.2.3", 1).file);
    let all = 300_000;
    let end = Progress {
        version: Some("1.2.3".into()),
        received: all,
        total: all,
    };
    assert_eq!(seen.last(), Some(&end));
}

#[test]
fn continues_a_broken_download_where_it_stopped() {
    let mut case = Case::new("cut", [Fault::Cut(HALF), Fault::Status(503)]);
    case.run().unwrap();
    assert_eq!(case.file(), release("1.2.3", 1).file);
    let ranges = case.server.ranges();
    assert_eq!(ranges[0], None);
    assert_eq!(ranges[2..], [Some(format!("bytes={HALF}-"))]);
}

#[test]
fn starts_over_when_a_newer_release_came_out_meanwhile() {
    let newer = release("1.2.4", 2);
    let mut case = Case::new("newer", [Fault::Cut(HALF), Fault::Newer(newer.clone())]);
    let seen = case.run().unwrap();
    // the redirect still named the old release: the content decides
    assert_eq!(case.file(), newer.file);
    assert_eq!(seen.last().unwrap().received, 300_000);
}

#[test]
fn starts_over_when_the_server_continues_at_the_wrong_byte() {
    let mut case = Case::new("part", [Fault::Cut(HALF), Fault::WrongPart]);
    case.run().unwrap();
    assert_eq!(case.file(), release("1.2.3", 1).file);
}

#[test]
fn a_long_download_that_must_start_over_gets_its_time_again() {
    let mut case = Case::new("patience", []);
    // the first half takes longer than the patience, the attempt after it comes one second later
    let faults = [Fault::Cut(HALF), Fault::WrongPart];
    case.server = Server::start(release("1.2.3", 1), faults, Duration::from_millis(900));
    case.download.patience = Duration::from_millis(2500);
    case.run().unwrap();
    assert_eq!(case.file(), release("1.2.3", 1).file);
}

#[test]
fn takes_no_more_bytes_than_the_file_has() {
    let mut case = Case::new("longer", [Fault::Cut(HALF), Fault::Longer(1000)]);
    let seen = case.run().unwrap();
    assert_eq!(case.file(), release("1.2.3", 1).file);
    assert_eq!(seen.last().unwrap().received, 300_000);
}

#[test]
fn a_folder_somebody_else_made_is_not_used() {
    let mut case = Case::new("planted", []);
    std::fs::create_dir(&case.folder).unwrap();
    std::fs::write(case.folder.join("version.dll"), "planted").unwrap();
    assert!(matches!(
        case.run().unwrap_err(),
        End::Failed(Failure::Blocked(_))
    ));
}

#[test]
fn gives_up_after_repeated_breaks_and_keeps_the_part_for_the_next_try() {
    let none = || Fault::Status(503);
    let mut case = Case::new("broken", [Fault::Cut(HALF), none(), none(), none()]);
    assert_eq!(case.run().unwrap_err(), End::Failed(Failure::Broken(503)));
    case.run().unwrap();
    assert_eq!(case.file(), release("1.2.3", 1).file);
    assert_eq!(
        case.server.ranges().last().unwrap(),
        &Some(format!("bytes={HALF}-"))
    );
}

#[test]
fn a_missing_file_is_reported_at_once() {
    let mut case = Case::new("missing", [Fault::Status(404)]);
    assert_eq!(
        case.run().unwrap_err(),
        End::Failed(Failure::Unreachable(404))
    );
    assert_eq!(case.server.ranges().len(), 1);
}

#[test]
fn a_full_disk_shows_before_the_download() {
    let mut case = Case::new("disk", [Fault::Huge]);
    assert_eq!(
        case.run().unwrap_err(),
        End::Failed(Failure::DiskFull(8 << 40))
    );
}

#[test]
fn a_cancelled_download_stops_and_can_be_deleted_while_it_runs() {
    let mut case = Case::new("cancel", []);
    let gate = Gate::default();
    let setup = Url::parse(case.server.setup).unwrap();
    let folder = case.folder.clone();
    let end = case.download.run(&setup, &gate, &|_| {
        gate.pass(Phase::Cancelled);
        assert!(installer::download::remove(&folder));
    });
    assert_eq!(end, Err(End::Cancelled));
}

#[test]
fn waits_for_a_program_that_still_has_the_file_open() {
    let mut case = Case::new("scanner", []);
    case.run().unwrap();
    let scanner = std::fs::OpenOptions::new()
        .write(true)
        .open(case.download.path())
        .unwrap();
    let scanning = std::thread::spawn(move || {
        std::thread::sleep(Duration::from_millis(600));
        drop(scanner);
    });
    case.download.lock().unwrap();
    scanning.join().unwrap();
}

#[test]
fn nobody_can_change_or_replace_the_file_while_it_is_locked() {
    let mut case = Case::new("lock", []);
    case.run().unwrap();
    let path = case.download.path();
    let other = case.folder.join("other.exe");
    std::fs::write(&other, "other").unwrap();
    let locked = case.download.lock().unwrap();
    assert!(std::fs::OpenOptions::new().write(true).open(&path).is_err());
    assert!(std::fs::remove_file(&path).is_err());
    assert!(std::fs::rename(&path, case.folder.join("away.exe")).is_err());
    assert!(std::fs::rename(&other, &path).is_err());
    assert!(std::fs::rename(&case.folder, case.folder.with_extension("away")).is_err());
    drop(locked);
    assert_eq!(case.file(), release("1.2.3", 1).file);
}
