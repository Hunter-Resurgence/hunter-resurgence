//! The small installer against a server on this PC, for trying it out and for ci (.github/scripts/check-installer.ps1); the shipped program has none of this.
//!
//! cargo run --example local -- check <file> [<publisher> <issuer>]
//! cargo run --example local -- install <file> <publisher> <issuer> <language> <fault> [arguments of the Setup]
//!
//! `check` only checks the file's signature, without names against the publisher built in. `install` serves the file as the newest release and runs the installer: once checked, the file IS STARTED.
//! Faults: none, slow, cut, missing, huge, down (no server).

#[path = "../tests/server/mod.rs"]
mod server;

use installer::{Config, Publisher, signature, texts};
use server::{Fault, Release, Server};
use std::path::Path;
use std::time::Duration;

fn main() {
    let args: Vec<String> = std::env::args().skip(1).collect();
    let args: Vec<&str> = args.iter().map(String::as_str).collect();
    let code = match args[..] {
        ["check", file, ref names @ ..] => {
            let publisher = match names {
                [] => Publisher::built_in(),
                [name, issuer] => Some(publisher(name, issuer)),
                _ => panic!("a publisher and its issuer"),
            };
            let open = std::fs::File::open(file).unwrap();
            let result = signature::check(&open, Path::new(file), publisher.as_ref());
            println!("{result:?}");
            result.is_err().into()
        }
        [
            "install",
            file,
            name,
            issuer,
            language,
            fault,
            ref setup_args @ ..,
        ] => {
            let release = Release {
                version: "1.2.3",
                file: std::fs::read(file).unwrap(),
            };
            let half = release.file.len() / 2;
            let (faults, pause) = match fault {
                "none" | "down" => (vec![], 0),
                "slow" => (vec![], 50),
                "cut" => (
                    [Fault::Cut(half)]
                        .into_iter()
                        .chain((0..3).map(|_| Fault::Status(503)))
                        .collect(),
                    5,
                ),
                "missing" => (vec![Fault::Status(404)], 0),
                "huge" => (vec![Fault::Huge], 0),
                other => panic!("no such fault: {other}"),
            };
            let setup = if fault == "down" {
                "http://127.0.0.1:9/Setup.exe"
            } else {
                Server::start(release, faults, Duration::from_millis(pause)).setup
            };
            installer::run(Config {
                setup,
                page: "https://hunter-resurgence.com/download",
                publisher: Some(publisher(name, issuer)),
                setup_args: setup_args.iter().map(|a| (*a).to_owned()).collect(),
                texts: texts::of(language).expect("one of the 19 languages"),
            })
        }
        _ => panic!("see the top of examples/local.rs"),
    };
    std::process::exit(code);
}

fn publisher(name: &str, issuer: &str) -> Publisher {
    Publisher {
        name: name.into(),
        issuer: issuer.into(),
    }
}
