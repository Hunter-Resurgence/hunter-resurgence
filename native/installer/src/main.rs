#![windows_subsystem = "windows"]

use installer::{Config, Publisher};

fn main() {
    std::process::exit(installer::run(Config {
        // GitHub answers it with the file of the release marked Latest, the one the launchers update to: no API and no rate limit
        setup: "https://github.com/Hunter-Resurgence/hunter-resurgence/releases/latest/download/HunterResurgence-win-Setup.exe",
        page: "https://hunter-resurgence.com/download",
        publisher: Publisher::built_in(),
        setup_args: Vec::new(),
        texts: installer::texts::of_windows(),
    }));
}
