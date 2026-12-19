fn   ci_format_probe ( ) { }
//! Builds in the payload trust: `HR_CORE_PAYLOAD_KEY` (the Ed25519 public key, 64 hex digits) and `HR_CORE_MIN_PAYLOAD` (the lowest payload version accepted, default 0).
//! Unset or empty key: no payload is ever accepted. A value that does not parse fails the build.

use std::env;
use std::fmt::Write;
use std::fs;
use std::path::Path;

fn main() {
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
