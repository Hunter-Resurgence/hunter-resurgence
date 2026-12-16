use crate::game::{Game, Outcome, check_all, h};
use std::ffi::{OsStr, OsString};
use std::path::Path;

/// At its start the game mounts the archives of its own folder for downloaded content (after its other archive folders, so what they hold wins). That folder's path is built from the game's folder, which
/// no start can change from outside. One instruction of the function that mounts them, the one that picks the folder to walk, is replaced by one that picks a path in a page of the game's memory
/// (the content folder of the launcher, below the player's local application data), then goes on at the instruction after the replaced ones. The game's own folder for downloaded content is no longer walked.
/// A page holds the path as the game's calls need it: the ANSI code page, absolute, no ending backslash, NUL-ended; the game never lets go of it. A folder that does not exist or holds no archive changes nothing.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct ContentFolder {
    /// Offset of the 7 bytes that pick the folder to walk.
    pub site: u32,
    /// Offset of the instruction that pushes the picked path; the new bytes jump there.
    pub resume: u32,
    pub checks: &'static [(u32, &'static str)],
}

/// The folder below `%LOCALAPPDATA%` where the launcher puts the files: next to its data folder's name (`hunter-resurgence`, the staging profile's `hunter-resurgence-staging`).
pub fn folder(staging: bool) -> String {
    format!(
        r"hunter-resurgence{}\content",
        if staging { "-staging" } else { "" }
    )
}
/// Every call the game makes with a path of the folder has room for 260 bytes: the folder, a subfolder and a file's name.
const MAX_PATH_BYTES: usize = 200;

impl ContentFolder {
    pub const KNOWN: Self = Self {
        site: 6988757,
        resume: 6988780,
        checks: &[
            // the call that gets the downloaded content folder's text, which is where the instruction to replace reads it from
            (6988723, "E8 F8 F3 FF FF"),
            // the instruction to replace, and what the game does with the path it picked: a size test that is skipped over, the other way to pick it, then the push that the new bytes jump to
            (
                6988757,
                "8B 84 24 D4 00 00 00 39 AC 24 E8 00 00 00 73 07 8D 84 24 D4 00 00 00",
            ),
            // the push of the path, the callback for the walk and the call of the walk
            (6988780, "50 8D 54 24 20 52 E8 19 29 00 00"),
        ],
    };

    /// The 7 new bytes for a path at `page`: the register that held the pointer to the game's folder text gets the page, then a short jump to the push.
    pub fn code(&self, page: u32) -> Vec<u8> {
        let mut c = h("B8");
        c.extend(page.to_le_bytes());
        c.push(0xEB);
        c.push((self.resume - (self.site + 7)) as u8);
        c
    }

    /// Checks every place, then writes the path in a new page and last the 7 bytes; nothing is written unless every check passed. `folder` is the path as the game's calls need it (see `resolve`).
    pub fn apply(&self, game: &mut impl Game, folder: &[u8]) -> Outcome {
        if folder.is_empty() || folder.len() >= MAX_PATH_BYTES || folder.contains(&0) {
            return Err("the folder's path is not usable".into());
        }
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let mut text = folder.to_vec();
        text.push(0);
        let page = game.allocate(text.len(), false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(page, &text) {
            return Err("the folder's path could not be written".into());
        }
        if game.write(image.wrapping_add(self.site), &self.code(page)) {
            Ok(())
        } else {
            Err("the new instruction could not be written".into())
        }
    }
}

/// What the start does with the folder: `Ok(None)` when there is none worth mounting (no local application data, no folder, no archive in it), the path for `apply`, or why it cannot be used.
pub type Folder = Result<Option<Vec<u8>>, String>;

/// The content folder below `local_app_data` (`%LOCALAPPDATA%`) of the launcher's profile, as the game's calls need it.
pub fn resolve(local_app_data: Option<OsString>, staging: bool) -> Folder {
    let Some(base) = local_app_data.filter(|b| !b.is_empty()) else {
        return Ok(None);
    };
    let dir = Path::new(&base).join(folder(staging));
    if !holds_archive(&dir) {
        return Ok(None);
    }
    ansi(&dir).map(Some)
}

/// Whether the game's walk of `dir` would find an archive: as it does, every level is looked into, a name that starts with `.` is skipped, and an `.arc` (lower case) counts only with its `.tab` beside it
/// (the game skips an archive without its table silently). A link to a folder is not followed.
fn holds_archive(dir: &Path) -> bool {
    let Ok(entries) = std::fs::read_dir(dir) else {
        return false;
    };
    entries.flatten().any(|e| {
        let name = e.file_name();
        if name.as_encoded_bytes().first() == Some(&b'.') {
            return false;
        }
        let path = e.path();
        match e.file_type() {
            Ok(t) if t.is_dir() => holds_archive(&path),
            Ok(t) if t.is_file() => {
                path.extension() == Some(OsStr::new("arc")) && path.with_extension("tab").is_file()
            }
            _ => false,
        }
    })
}

/// The path in the ANSI code page, which for the game's calls is its text when it is plain ASCII, else the 8.3 name of the folder (ASCII too), as long as the game's calls have room for.
/// ponytail: no conversion of a path that is not ASCII but fits the code page, when the volume has no 8.3 names it is not applied; convert with the code page if players with such a name report it.
fn ansi(dir: &Path) -> Result<Vec<u8>, String> {
    let text = match dir.to_str().filter(|t| t.is_ascii()) {
        Some(t) => t.to_owned(),
        None => short_name(dir)?,
    };
    let text = text.trim_end_matches(['\\', '/']);
    if text.len() >= MAX_PATH_BYTES {
        return Err(format!(
            "the folder's path is {} bytes, the game's calls have room for fewer than {MAX_PATH_BYTES}",
            text.len()
        ));
    }
    Ok(text.as_bytes().to_vec())
}

#[cfg(windows)]
fn short_name(dir: &Path) -> Result<String, String> {
    use std::os::windows::ffi::{OsStrExt, OsStringExt};
    use windows_sys::Win32::Storage::FileSystem::GetShortPathNameW;
    let wide: Vec<u16> = dir.as_os_str().encode_wide().chain([0]).collect();
    let mut short = [0u16; 260];
    // SAFETY: `wide` is NUL-ended and `short` holds the 260 units the call is told.
    let n = unsafe { GetShortPathNameW(wide.as_ptr(), short.as_mut_ptr(), short.len() as u32) }
        as usize;
    let text = OsString::from_wide(&short[..n.min(short.len())])
        .to_string_lossy()
        .into_owned();
    if n == 0 || n >= short.len() || !text.is_ascii() {
        return Err(
            "the folder's path has characters the game cannot read and no short name".into(),
        );
    }
    Ok(text)
}

#[cfg(not(windows))]
fn short_name(_: &Path) -> Result<String, String> {
    Err("the folder's path has characters the game cannot read and no short name".into())
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;

    const KNOWN: ContentFolder = ContentFolder::KNOWN;
    const IMAGE_SIZE: usize = 7_000_000;
    const FOLDER_BYTES: &[u8] = b"C:\\Users\\player\\AppData\\Local\\hunter-resurgence\\content";

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; IMAGE_SIZE];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_new_bytes_are_the_expected_ones_for_any_page() {
        for (page, bytes) in [
            (305397760, "B800003412EB10"),
            (67108864, "B800000004EB10"),
            (2147287040, "B80000FD7FEB10"),
            (65536, "B800000100EB10"),
        ] {
            assert_eq!(bytes.replace(' ', ""), hex(&KNOWN.code(page)));
        }
    }

    #[test]
    fn the_short_jump_lands_on_the_checked_push_and_the_bytes_replace_exactly_the_checked_instruction()
     {
        let code = KNOWN.code(PAGE);
        assert_eq!(7, code.len());
        // the jump is relative: the same at every image base
        assert_eq!(KNOWN.resume, KNOWN.site + 7 + u32::from(code[6]));
        // the 7 replaced bytes are the first of the checked place, and the push is where the checks have it
        let (at, text) = KNOWN.checks[1];
        assert_eq!(KNOWN.site, at);
        assert_eq!(h("8B 84 24 D4 00 00 00"), h(text)[..7]);
        assert_eq!(KNOWN.resume, KNOWN.checks[2].0);
        assert_eq!(0x50, h(KNOWN.checks[2].1)[0]);
        // the skipped instructions sit between the replaced ones and the push
        assert_eq!(KNOWN.resume, at + h(text).len() as u32);
    }

    #[test]
    fn the_path_is_written_first_into_a_page_and_the_new_bytes_last() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game, FOLDER_BYTES));
            assert_eq!(
                vec![PAGE, image + KNOWN.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            let mut text = FOLDER_BYTES.to_vec();
            text.push(0);
            assert_eq!(text, game.writes[0].1);
            assert_eq!(text.len(), game.allocated);
            assert!(!game.last_writable);
            assert_eq!(KNOWN.code(PAGE), game.writes[1].1);
            // nothing else of the image changed
            let site = KNOWN.site as usize;
            for (i, b) in before.iter().enumerate() {
                if !(site..site + 7).contains(&i) {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for image in [IMAGE, 134217728] {
            for n in 1..=KNOWN.checks.len() {
                let (at, expected) = KNOWN.checks[n - 1];
                let len = expect(expected, image).len();
                for i in at as usize..at as usize + len {
                    let mut game = game(image);
                    game.memory[i] = game.memory[i].wrapping_add(1);
                    assert_eq!(
                        Err(format!("check {n} holds other values")),
                        KNOWN.apply(&mut game, FOLDER_BYTES),
                        "check {n} byte {}",
                        i - at as usize
                    );
                    assert!(game.writes.is_empty());
                    assert_eq!(0, game.allocated);
                }
            }
        }
    }

    #[test]
    fn another_exe_an_unreadable_image_and_an_unusable_path_write_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; IMAGE_SIZE]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            KNOWN.apply(&mut other, FOLDER_BYTES)
        );
        let mut too_short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".into()),
            KNOWN.apply(&mut too_short, FOLDER_BYTES)
        );
        let mut unknown_image = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            KNOWN.apply(&mut unknown_image, FOLDER_BYTES)
        );
        for path in [&b""[..], b"C:\\a\0b", &[b'a'; 200]] {
            let mut g = game(IMAGE);
            assert_eq!(
                Err("the folder's path is not usable".into()),
                KNOWN.apply(&mut g, path)
            );
            assert!(g.writes.is_empty());
            assert_eq!(0, g.allocated);
        }
        for g in [&other, &too_short, &unknown_image] {
            assert!(g.writes.is_empty());
            assert_eq!(0, g.allocated);
        }
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_leave_the_game_as_it_was() {
        let site = IMAGE + KNOWN.site;
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_path = game(IMAGE);
        no_path.writes_allowed = 0;
        let mut no_code = game(IMAGE);
        no_code.writes_allowed = 1;
        for (game, why) in [
            (&mut no_page, "no memory could be allocated in the game"),
            (&mut no_path, "the folder's path could not be written"),
            (&mut no_code, "the new instruction could not be written"),
        ] {
            let before = game.at(site, 7);
            assert_eq!(Err(why.to_string()), KNOWN.apply(game, FOLDER_BYTES));
            assert_eq!(before, game.at(site, 7));
        }
        // the path alone is harmless: only a page the game never reads
        assert_eq!(
            vec![PAGE],
            no_code.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
    }

    /// An empty directory below the system's, removed at the end.
    struct Dir(std::path::PathBuf);

    impl Dir {
        fn new(name: &str) -> Self {
            let root =
                std::env::temp_dir().join(format!("hr-content-{}-{name}", std::process::id()));
            let _ = std::fs::remove_dir_all(&root);
            std::fs::create_dir_all(root.join(folder(false))).unwrap();
            Dir(root)
        }

        fn local_app_data(&self) -> Option<OsString> {
            Some(self.0.clone().into_os_string())
        }

        fn file(&self, relative: &str) {
            self.file_in(false, relative);
        }

        fn file_in(&self, staging: bool, relative: &str) {
            let path = self.0.join(folder(staging)).join(relative);
            std::fs::create_dir_all(path.parent().unwrap()).unwrap();
            std::fs::write(&path, b"x").unwrap();
            // an archive comes with its table
            if path.extension() == Some(OsStr::new("arc")) {
                std::fs::write(path.with_extension("tab"), b"x").unwrap();
            }
        }

        /// A file with no table beside it.
        fn alone(&self, relative: &str) {
            let path = self.0.join(folder(false)).join(relative);
            std::fs::create_dir_all(path.parent().unwrap()).unwrap();
            std::fs::write(path, b"x").unwrap();
        }
    }

    impl Drop for Dir {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    #[test]
    fn a_missing_or_empty_folder_or_one_without_an_archive_is_left_alone() {
        assert_eq!(Ok(None), resolve(None, false));
        assert_eq!(Ok(None), resolve(Some(OsString::new()), false));
        let dir = Dir::new("empty");
        assert_eq!(Ok(None), resolve(dir.local_app_data(), false));
        assert_eq!(
            Ok(None),
            resolve(Some(dir.0.join("nothing here").into_os_string()), false)
        );
        // the extension is the game's own: exactly arc, in lower case
        dir.file("notes.txt");
        dir.file("table.tab");
        dir.file("UPPER.ARC");
        dir.file("sub/archive.arc.bak");
        assert_eq!(Ok(None), resolve(dir.local_app_data(), false));
        // the game's own walk: an archive without its table is skipped, and so is a name that starts with a dot, or anything below one
        dir.alone("lonely.arc");
        dir.file(".hidden.arc");
        dir.file(".hidden/pack.arc");
        dir.file("sub/.pack.arc");
        assert_eq!(Ok(None), resolve(dir.local_app_data(), false));
        dir.file("sub/pack.arc");
        assert!(matches!(resolve(dir.local_app_data(), false), Ok(Some(_))));
    }

    #[test]
    fn an_archive_deeper_than_any_fixed_depth_is_found() {
        let dir = Dir::new("deeper");
        dir.file("a/b/c/d/e/f/g/h/i/j/k/pack.arc");
        assert!(matches!(resolve(dir.local_app_data(), false), Ok(Some(_))));
    }

    #[test]
    fn a_folder_with_an_archive_at_any_depth_gives_its_path_without_an_ending_backslash() {
        let top = Dir::new("top");
        top.file("pack.arc");
        let deep = Dir::new("deep");
        deep.file("a/b/c/pack.arc");
        for dir in [&top, &deep] {
            let want = dir.0.join(folder(false)).to_string_lossy().into_owned();
            let got = resolve(dir.local_app_data(), false).unwrap().unwrap();
            assert_eq!(want.as_bytes(), got);
            assert!(got.is_ascii() && !got.ends_with(b"\\"));
        }
        // a base that ends with a backslash does not double it
        let mut with_slash = top.0.clone().into_os_string();
        with_slash.push("\\");
        assert_eq!(
            resolve(top.local_app_data(), false),
            resolve(Some(with_slash), false)
        );
    }

    #[test]
    fn each_profile_reads_its_own_folder() {
        let dir = Dir::new("profiles");
        dir.file_in(true, "pack.arc");
        assert_eq!(Ok(None), resolve(dir.local_app_data(), false));
        let want = dir.0.join(r"hunter-resurgence-staging\content");
        assert_eq!(
            Ok(Some(want.to_string_lossy().into_owned().into_bytes())),
            resolve(dir.local_app_data(), true)
        );
        dir.file("pack.arc");
        assert_ne!(
            resolve(dir.local_app_data(), false),
            resolve(dir.local_app_data(), true)
        );
        assert!(matches!(resolve(dir.local_app_data(), false), Ok(Some(_))));
    }

    /// A non-ASCII folder that exists: its path is the 8.3 name of the same folder, plain ASCII; on a volume with 8.3 names off the refusal is reported instead and the test says it was skipped.
    #[cfg(windows)]
    #[test]
    fn a_non_ascii_folder_is_given_by_its_short_name() {
        let base =
            std::env::temp_dir().join(format!("hr-content-{}-\u{fc}ser", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let dir = base.join(folder(false));
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join("pack.arc"), b"x").unwrap();
        std::fs::write(dir.join("pack.tab"), b"x").unwrap();
        let got = resolve(Some(base.clone().into_os_string()), false);
        match got {
            Ok(Some(path)) => {
                assert!(path.is_ascii() && !path.ends_with(b"\\"));
                let short = std::path::PathBuf::from(String::from_utf8(path).unwrap());
                assert_ne!(short, dir);
                assert_eq!(
                    std::fs::canonicalize(&dir).unwrap(),
                    std::fs::canonicalize(&short).unwrap()
                );
            }
            Err(why) => eprintln!("skipped: this volume has no 8.3 names ({why})"),
            other => panic!("{other:?}"),
        }
        if let Err(why) = resolve(Some(base.clone().into_os_string()), false) {
            assert_eq!(
                "the folder's path has characters the game cannot read and no short name",
                why
            );
        }
        let _ = std::fs::remove_dir_all(&base);
    }

    #[test]
    fn a_path_the_games_calls_have_no_room_for_or_cannot_read_is_refused_with_its_reason() {
        let long = Dir::new(&"x".repeat(150));
        long.file("pack.arc");
        let Err(why) = resolve(long.local_app_data(), false) else {
            panic!("a path of 200 bytes or more was accepted")
        };
        assert!(why.contains("fewer than 200"), "{why}");
        // a name outside ASCII with no 8.3 name to turn to (the folder does not exist)
        assert_eq!(
            Err("the folder's path has characters the game cannot read and no short name".into()),
            ansi(Path::new(
                r"C:\Üser\no such folder\hunter-resurgence\content"
            ))
        );
    }
}
