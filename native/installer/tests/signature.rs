//! The check of the signature on programs Windows itself brings. The same names on a renewed certificate are checked with real certificates in ci (.github/scripts/check-installer.ps1).

use installer::Publisher;
use installer::signature::{check, real_path};
use std::fs::{self, File};
use std::path::{Path, PathBuf};

/// A small Windows program that carries its signature in itself.
fn signed() -> PathBuf {
    let windows = PathBuf::from(std::env::var("SystemRoot").unwrap());
    windows.join("explorer.exe")
}

fn publisher(name: &str, issuer: &str) -> Publisher {
    Publisher {
        name: name.into(),
        issuer: issuer.into(),
    }
}

fn check_file(path: &Path, publisher: &Publisher) -> Result<(), String> {
    check(&File::open(path).unwrap(), path, Some(publisher))
}

fn microsoft() -> Publisher {
    publisher("Microsoft Windows", "Microsoft Corporation")
}

/// A changed or unsigned copy, deleted when dropped.
struct Copy(PathBuf);

impl Copy {
    fn new(name: &str, bytes: &[u8]) -> Copy {
        let path =
            std::env::temp_dir().join(format!("installer-test-{}-{name}.exe", std::process::id()));
        fs::write(&path, bytes).unwrap();
        Copy(path)
    }
}

impl Drop for Copy {
    fn drop(&mut self) {
        let _ = fs::remove_file(&self.0);
    }
}

#[test]
fn accepts_a_valid_signature_of_the_publisher() {
    assert_eq!(check_file(&signed(), &microsoft()), Ok(()));
}

#[test]
fn refuses_a_valid_signature_of_somebody_else() {
    let why = Err("Microsoft Windows (Microsoft Corporation)".to_owned());
    // another name, and the right name from another authority
    assert_eq!(
        check_file(&signed(), &publisher("Somebody", "Microsoft Corporation")),
        why
    );
    assert_eq!(
        check_file(&signed(), &publisher("Microsoft Windows", "Some CA")),
        why
    );
}

#[test]
fn refuses_a_changed_file() {
    let mut bytes = fs::read(signed()).unwrap();
    let middle = bytes.len() / 2;
    bytes[middle] ^= 1;
    let copy = Copy::new("changed", &bytes);
    let bad_digest = format!(
        "0x{:08X}",
        windows_sys::Win32::Foundation::TRUST_E_BAD_DIGEST
    );
    assert_eq!(check_file(&copy.0, &microsoft()), Err(bad_digest));
}

#[test]
fn refuses_what_is_not_signed_or_no_program() {
    let unsigned = fs::read(std::env::current_exe().unwrap()).unwrap();
    for (name, bytes) in [
        ("unsigned", &unsigned[..]),
        ("page", b"<html>"),
        ("empty", b""),
    ] {
        let copy = Copy::new(name, bytes);
        assert!(check_file(&copy.0, &microsoft()).is_err(), "{name}");
    }
}

#[test]
fn a_build_without_a_publisher_accepts_nothing() {
    assert!(check(&File::open(signed()).unwrap(), &signed(), None).is_err());
}

#[test]
fn checks_the_open_file_and_not_the_name() {
    let copy = Copy::new("name", b"not signed");
    let open = File::open(&copy.0).unwrap();
    assert!(check(&open, &signed(), Some(&microsoft())).is_err());
}

#[test]
fn the_real_path_is_the_open_files() {
    let path = real_path(&File::open(signed()).unwrap()).unwrap();
    assert_eq!(
        path.to_string_lossy().to_lowercase(),
        signed().to_string_lossy().to_lowercase()
    );
}
