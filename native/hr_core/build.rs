//! Builds in the payload trust: `HR_CORE_PAYLOAD_KEY` (the Ed25519 public key, 64 hex digits) and `HR_CORE_MIN_PAYLOAD` (the lowest payload version accepted, default 0).
//! Unset or empty key: no payload is ever accepted. A value that does not parse fails the build.
//! And the closed part's build id (`src/closed.rs`): `version` of `../hr_closed.lock.json`. None (no file, or `null`): hr_core loads no closed file.

use std::env;
use std::fmt::Write;
use std::fs;
use std::io::ErrorKind;
use std::path::Path;

fn main() {
    closed_part();
    println!("cargo:rerun-if-env-changed=HR_CORE_PAYLOAD_KEY");
    println!("cargo:rerun-if-env-changed=HR_CORE_MIN_PAYLOAD");
    println!("cargo::rustc-check-cfg=cfg(hr_payload_keyed)");

    let key = match env::var("HR_CORE_PAYLOAD_KEY") {
        Ok(hex) if !hex.trim().is_empty() => Some(parse_key(hex.trim())),
        Ok(_) | Err(env::VarError::NotPresent) => None,
        Err(env::VarError::NotUnicode(_)) => panic!("HR_CORE_PAYLOAD_KEY is not text"),
    };
    let min = match env::var("HR_CORE_MIN_PAYLOAD") {
        Ok(text) if !text.trim().is_empty() => text.trim().parse::<u32>().unwrap_or_else(|_| {
            panic!("HR_CORE_MIN_PAYLOAD is not a version number (0 to 4294967295): {text}")
        }),
        Ok(_) | Err(env::VarError::NotPresent) => 0,
        Err(env::VarError::NotUnicode(_)) => panic!("HR_CORE_MIN_PAYLOAD is not text"),
    };

    let mut out = String::new();
    out.push_str("/// The public key payloads are signed with; `None` when the build has none.\n");
    match key {
        Some(key) => {
            // lib.rs exports `payload_keyed` under this cfg
            println!("cargo:rustc-cfg=hr_payload_keyed");
            out.push_str("pub const KEY: Option<[u8; 32]> = Some([");
            for b in key {
                write!(out, "{b}, ").unwrap();
            }
            out.push_str("]);\n");
        }
        None => out.push_str("pub const KEY: Option<[u8; 32]> = None;\n"),
    }
    out.push_str("/// The lowest payload version accepted.\n");
    writeln!(out, "pub const MIN_VERSION: u32 = {min};").unwrap();

    let path = Path::new(&env::var("OUT_DIR").unwrap()).join("payload_key.rs");
    fs::write(path, out).unwrap();
}

/// Writes `closed_build.rs`: `BUILD` and `TEST_AWAKE`. With the `closed-test` feature (tests and tools: a release passes no `--features`, so no variable alone reaches one)
/// `HR_CLOSED_TEST_BUILD_ID` stands for the lock's `version`, and `HR_CLOSED_TEST_AWAKE` names fixes (comma-separated ids) that are the closed part's in this build.
fn closed_part() {
    println!("cargo::rustc-check-cfg=cfg(hr_closed_expected)");
    let lock = Path::new(&env::var("CARGO_MANIFEST_DIR").unwrap()).join("../hr_closed.lock.json");
    println!("cargo:rerun-if-changed={}", lock.display());
    let mut build = locked_build(&lock);
    let mut awake = Vec::new();
    if env::var_os("CARGO_FEATURE_CLOSED_TEST").is_some() {
        println!("cargo:rerun-if-env-changed=HR_CLOSED_TEST_BUILD_ID");
        println!("cargo:rerun-if-env-changed=HR_CLOSED_TEST_AWAKE");
        if let Ok(id) = env::var("HR_CLOSED_TEST_BUILD_ID")
            && !id.is_empty()
        {
            build = Some(build_id(&id));
        }
        let ids = env::var("HR_CLOSED_TEST_AWAKE").unwrap_or_default();
        awake.extend(ids.split(',').filter(|id| !id.is_empty()).map(String::from));
    }
    if build.is_some() {
        // lib.rs exports `closed_expected` under this cfg
        println!("cargo:rustc-cfg=hr_closed_expected");
    }
    let out = format!(
        "/// The build of the closed part this hr_core was built for; `None`: none, and no closed file is loaded.\npub const BUILD: Option<&str> = {build:?};\n\
         /// The fixes a test build hands to the closed part; empty in a release.\nconst TEST_AWAKE: &[&str] = &{awake:?};\n"
    );
    let path = Path::new(&env::var("OUT_DIR").unwrap()).join("closed_build.rs");
    fs::write(path, out).unwrap();
}

/// `version` of the release's lock file; `None` when there is no file or it says `null`. Anything else than that or a build id fails the build.
fn locked_build(lock: &Path) -> Option<String> {
    let text = match fs::read_to_string(lock) {
        Ok(text) => text,
        Err(e) if e.kind() == ErrorKind::NotFound => return None,
        Err(e) => panic!("{} cannot be read: {e}", lock.display()),
    };
    let json: serde_json::Value = serde_json::from_str(&text)
        .unwrap_or_else(|e| panic!("hr_closed.lock.json is not JSON: {e}"));
    match json.get("version") {
        Some(serde_json::Value::Null) => None,
        Some(serde_json::Value::String(id)) => Some(build_id(id)),
        _ => panic!("hr_closed.lock.json: `version` is null or a build id"),
    }
}

/// A build id as `closed::Call` carries it: 1 to 32 of letters, digits, `.`, `_` and `-`, the first a letter or digit.
fn build_id(id: &str) -> String {
    let ok = id.len() <= 32
        && id.starts_with(|c: char| c.is_ascii_alphanumeric())
        && id
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b"._-".contains(&b));
    assert!(ok, "not a build id of the closed part: {id:?}");
    id.into()
}

fn parse_key(hex: &str) -> [u8; 32] {
    let bytes = hex.as_bytes();
    if bytes.len() != 64 || !bytes.iter().all(u8::is_ascii_hexdigit) {
        panic!("HR_CORE_PAYLOAD_KEY must be 64 hex digits");
    }
    let mut key = [0u8; 32];
    for (i, pair) in bytes.chunks(2).enumerate() {
        key[i] = u8::from_str_radix(std::str::from_utf8(pair).unwrap(), 16).unwrap();
    }
    key
}
