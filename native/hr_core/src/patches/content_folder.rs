use crate::game::{Game, Outcome, check_all, h};
use std::ffi::{OsStr, OsString};
use std::fs::Metadata;
use std::path::{Path, PathBuf};

/// At its start the game mounts the archives of its own folder for downloaded content (after its other archive folders, so what they hold wins). That folder's path is built from the game's folder, which
/// no start can change from outside. One instruction of the function that mounts them, the one that picks the folder to walk, is replaced by one that picks a path in a page of the game's memory
/// (the content folder of the launcher, below the player's local application data), then goes on at the instruction after the replaced ones. The game's own folder for downloaded content is no longer walked.
/// A page holds the path as the game's calls need it: the ANSI code page, absolute, no ending backslash, NUL-ended; the game never lets go of it. A folder that does not exist or holds no archive changes nothing.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
/// The game's folder for update archives stays mounted, ranking below the content folder. The downloaded content folder is not mounted at that start; nothing of this project puts files there.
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
/// The folder's own path is kept under this, so that there is always room below it.
const MAX_PATH_BYTES: usize = 200;
/// Every call the game makes with a path of the folder (`_findfirst64i32`, `fopen_s`, `CreateFileA`) takes at most 260 bytes with the ending NUL: the longest path is 259.
const LONGEST: usize = 259;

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
        // each write is read back: a path that did not land leaves the game's own folder in use, an instruction that did not land is reported
        if !game.write(page, &text)
            || game.read(page, text.len()).as_deref() != Some(text.as_slice())
        {
            return Err("the folder's path could not be written".into());
        }
        let (site, code) = (image.wrapping_add(self.site), self.code(page));
        if game.write(site, &code)
            && game.read(site, code.len()).as_deref() == Some(code.as_slice())
        {
            Ok(())
        } else {
            Err("the new instruction could not be written".into())
        }
    }
}

/// What the start does with the folder: `Ok(None)` when there is none worth mounting (no local application data, no folder, no archive in it), the path for `apply`, or why it cannot be used.
pub type Folder = Result<Option<Vec<u8>>, String>;

/// The local application data folder of the Windows user, as the launcher finds it (the known folder, not the environment the game inherits, which a start can change).
#[cfg(windows)]
pub fn local_app_data() -> Option<OsString> {
    use std::os::windows::ffi::OsStringExt;
    use windows_sys::Win32::System::Com::CoTaskMemFree;
    use windows_sys::Win32::UI::Shell::{FOLDERID_LocalAppData, SHGetKnownFolderPath};
    let mut path: *mut u16 = core::ptr::null_mut();
    // SAFETY: the call fills `path` with a NUL-ended text it allocates, which is read before it is freed; the folder id is a constant.
    unsafe {
        let ok =
            SHGetKnownFolderPath(&FOLDERID_LocalAppData, 0, core::ptr::null_mut(), &mut path) >= 0;
        let folder = (ok && !path.is_null()).then(|| {
            let len = (0..).take_while(|&i| *path.add(i) != 0).count();
            OsString::from_wide(core::slice::from_raw_parts(path, len))
        });
        CoTaskMemFree(path.cast());
        folder
    }
}

/// The content folder below `local_app_data` of the launcher's profile, as the game's calls need it.
/// Refused, with the reason, when the base is not absolute, when the profile's folder or `content` is a link, when a link is among the entries the game's walk reaches, when an archive's table cannot be opened for reading, or when a folder is so deep that no spelling of the content folder leaves room for it. When the walk finds an archive
/// (a `.arc` with its `.tab`) the mount is also refused for a name there the game's ANSI calls cannot spell, and for a folder or an archive whose path the game's calls have no room for.
/// A folder with no archive is otherwise left alone (`Ok(None)`) whatever its path or names are.
pub fn resolve(local_app_data: Option<OsString>, staging: bool) -> Folder {
    resolve_with(local_app_data, staging, ansi)
}

/// `resolve` with the spelling of the folder's path given to the game (`ansi` in the game) which a test replaces.
fn resolve_with(
    local_app_data: Option<OsString>,
    staging: bool,
    spell: fn(&Path) -> Result<Vec<u8>, String>,
) -> Folder {
    let Some(base) = local_app_data.filter(|b| !b.is_empty()) else {
        return Ok(None);
    };
    let base = PathBuf::from(base);
    if !base.is_absolute() {
        return Err("the local application data folder is not an absolute path".into());
    }
    let dir = base.join(folder(staging));
    let profile = dir.parent().unwrap_or(&base);
    for place in [profile, dir.as_path()] {
        match std::fs::symlink_metadata(place) {
            Err(_) => return Ok(None),
            Ok(m) if is_link(&m) => {
                return Err("the content folder or the one above it is a link".into());
            }
            Ok(_) => {}
        }
    }
    let walk = scan(&dir)?;
    if !walk.pair {
        return Ok(None);
    }
    if let Some(name) = walk.unspellable {
        return Err(format!(
            "{name} in the content has characters the game cannot read"
        ));
    }
    let text = spell(&dir)?;
    if text.len() + walk.longest > LONGEST {
        return Err(TOO_LONG.into());
    }
    Ok(Some(text))
}

/// Whether the entry is a link of any kind: a symbolic link, a junction or any other reparse point.
fn is_link(meta: &Metadata) -> bool {
    #[cfg(windows)]
    let reparse = std::os::windows::fs::MetadataExt::file_attributes(meta) & 0x400 != 0;
    #[cfg(not(windows))]
    let reparse = false;
    meta.file_type().is_symlink() || reparse
}

/// What a walk of the content found.
#[derive(Debug, Default, PartialEq, Eq)]
struct Walk {
    /// An archive with its table is in it.
    pair: bool,
    /// The longest path below the folder's own that the game's calls would be given: the `\*.*` search pattern of each folder and each archive's name (its `.tab` has the same length).
    longest: usize,
    /// A folder or an archive the game would reach whose name its ANSI calls cannot spell.
    unspellable: Option<String>,
}

const TOO_LONG: &str =
    "a folder or an archive of the content has a path too long for the game's calls";

/// Whether the `.arc` at `arc` has its `.tab` beside it, readable as the game reads it. A link is refused (the table is looked at without following it), a table that is not found means no pair,
/// and one that cannot be opened for reading (access denied, or held by a program that does not share it) is refused: the game could not read it either.
fn has_table(arc: &Path) -> Result<bool, String> {
    let tab = arc.with_extension("tab");
    let name = || {
        tab.file_name()
            .unwrap_or_default()
            .to_string_lossy()
            .into_owned()
    };
    // `File::open` shares reading, writing and deleting
    let found = std::fs::symlink_metadata(&tab).and_then(|m| {
        if m.is_file() && !is_link(&m) {
            std::fs::File::open(&tab)?;
        }
        Ok(m)
    });
    match found {
        Err(e) if e.kind() == std::io::ErrorKind::NotFound => Ok(false),
        Err(e) => Err(format!(
            "{} in the content could not be opened, the next start tries again: {e}",
            name()
        )),
        Ok(m) if is_link(&m) => Err(format!("{} in the content is a link", name())),
        Ok(m) => Ok(m.is_file()),
    }
}

/// Walks `dir` as the game does: every level is looked into, a name that starts with `.` is skipped with what is below it, and an `.arc` (lower case) counts only with its `.tab` beside it (the game skips an
/// archive without its table silently). Links are never followed, not even the table's: a link at an entry the walk reaches (a name starting with `.` included) refuses the tree with `Err`, wherever it is and
/// whether or not an archive is found. A folder whose search pattern is over the game's limit even below no path at all ends the walk with `Err` before it is read. What depends on how the folder is spelled
/// to the game is only recorded (see `Walk`), so that a folder with no archive needs none of it.
fn scan(dir: &Path) -> Result<Walk, String> {
    let mut walk = Walk {
        longest: 4,
        ..Walk::default()
    };
    let read = |e: std::io::Error| format!("the content folder could not be read: {e}");
    // the folders still to read, each with the length of its path below `dir`; one of them is open at a time
    let mut folders = vec![(dir.to_path_buf(), 0)];
    while let Some((folder, below)) = folders.pop() {
        for entry in std::fs::read_dir(folder).map_err(read)? {
            let entry = entry.map_err(read)?;
            let meta = entry.metadata().map_err(read)?;
            let name = entry.file_name();
            if is_link(&meta) {
                return Err(format!(
                    "{} in the content is a link",
                    name.to_string_lossy()
                ));
            }
            let ascii = name.to_str().filter(|n| n.is_ascii());
            let shown = name.to_string_lossy();
            if shown.starts_with('.') {
                continue;
            }
            let path = entry.path();
            // in UTF-16 units, as the launcher counts; a name where bytes differ is unspellable anyway
            let at = below + 1 + shown.encode_utf16().count();
            if meta.is_dir() {
                // the game's `<folder>\*.*`
                if at + 4 > LONGEST {
                    return Err(TOO_LONG.into());
                }
                walk.longest = walk.longest.max(at + 4);
                if ascii.is_none() {
                    walk.unspellable.get_or_insert_with(|| shown.to_string());
                }
                folders.push((path, at));
            } else if meta.is_file()
                && path.extension() == Some(OsStr::new("arc"))
                && has_table(&path)?
            {
                walk.pair = true;
                walk.longest = walk.longest.max(at);
                if ascii.is_none() {
                    walk.unspellable.get_or_insert_with(|| shown.to_string());
                }
            }
        }
    }
    Ok(walk)
}

/// The path as the game's calls need it: its ANSI bytes. The game mounts with `_findfirst64i32`, `fopen_s` and `CreateFileA`, which read them with the system's ANSI code page (neither the game nor its
/// C runtime changes that) and nothing on the way changes a byte above 127.
/// Both this and the launcher's `HrCore.Spell` assume the system's code page: a compatibility layer that gives the game another one makes this refuse what the launcher accepted, or the reverse.
fn ansi(dir: &Path) -> Result<Vec<u8>, String> {
    spell(dir, 0, short_name)
}

/// The path when it is plain ASCII, else the 8.3 name of the folder (ASCII too), else the path in the code page `page` (0: the system's ANSI one) when that is exact; under `MAX_PATH_BYTES` bytes.
fn spell(dir: &Path, page: u32, short: fn(&Path) -> Option<String>) -> Result<Vec<u8>, String> {
    let text = match dir.to_str().filter(|t| t.is_ascii()) {
        Some(t) => Some(t.as_bytes().to_vec()),
        None => short(dir)
            .map(String::into_bytes)
            .or_else(|| in_code_page(dir, page)),
    };
    let text =
        text.ok_or("the folder's path has characters the game cannot read and no short name")?;
    if text.len() >= MAX_PATH_BYTES {
        return Err(format!(
            "the folder's path is {} bytes, the game's calls have room for fewer than {MAX_PATH_BYTES}",
            text.len()
        ));
    }
    Ok(text)
}

/// `dir` in the code page, only when the bytes read back as exactly the same path (so never a best fit or a `?` for a letter the code page lacks).
#[cfg(windows)]
fn in_code_page(dir: &Path, page: u32) -> Option<Vec<u8>> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Globalization::{MultiByteToWideChar, WideCharToMultiByte};
    let wide: Vec<u16> = dir.as_os_str().encode_wide().collect();
    // no code page takes more than 4 bytes for a UTF-16 unit
    let mut bytes = vec![0u8; wide.len() * 4];
    let mut back = vec![0u16; bytes.len()];
    // SAFETY: each call gets its texts with their lengths; a length of 0 (an empty path) makes it fail.
    unsafe {
        let n = WideCharToMultiByte(
            page,
            0,
            wide.as_ptr(),
            wide.len() as i32,
            bytes.as_mut_ptr(),
            bytes.len() as i32,
            core::ptr::null(),
            core::ptr::null_mut(),
        );
        bytes.truncate(n.max(0) as usize);
        let n = MultiByteToWideChar(
            page,
            0,
            bytes.as_ptr(),
            bytes.len() as i32,
            back.as_mut_ptr(),
            back.len() as i32,
        );
        (n > 0 && back[..n as usize] == wide[..]).then_some(bytes)
    }
}

#[cfg(not(windows))]
fn in_code_page(_: &Path, _: u32) -> Option<Vec<u8>> {
    None
}

/// The 8.3 name of the folder, `None` when the volume keeps none or it is not ASCII.
#[cfg(windows)]
fn short_name(dir: &Path) -> Option<String> {
    use std::os::windows::ffi::{OsStrExt, OsStringExt};
    use windows_sys::Win32::Storage::FileSystem::GetShortPathNameW;
    let wide: Vec<u16> = dir.as_os_str().encode_wide().chain([0]).collect();
    let mut short = [0u16; 260];
    // SAFETY: `wide` is NUL-ended and `short` holds the 260 units the call is told.
    let n = unsafe { GetShortPathNameW(wide.as_ptr(), short.as_mut_ptr(), short.len() as u32) }
        as usize;
    if n == 0 || n >= short.len() {
        return None;
    }
    OsString::from_wide(&short[..n])
        .into_string()
        .ok()
        .filter(|t| t.is_ascii())
}

#[cfg(not(windows))]
fn short_name(_: &Path) -> Option<String> {
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;

    const KNOWN: ContentFolder = ContentFolder::KNOWN;

    /// `resolve` with the folder's own path given as the file system has it, so that the tests do not depend on the temp folder having an ASCII or short spelling; the real spelling has its own tests.
    fn verbatim(dir: &Path) -> Result<Vec<u8>, String> {
        Ok(dir.to_string_lossy().into_owned().into_bytes())
    }

    fn resolve(base: Option<OsString>, staging: bool) -> Folder {
        resolve_with(base, staging, verbatim)
    }

    fn walk(dir: &Path) -> Walk {
        scan(dir).unwrap()
    }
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

    #[test]
    fn a_write_that_did_not_land_is_noticed_by_reading_it_back() {
        let site = IMAGE + KNOWN.site;
        // the path is lost: nothing is activated, the instruction is not written
        let mut path_lost = game(IMAGE);
        path_lost.lost = Some(0);
        let before = path_lost.at(site, 7);
        assert_eq!(
            Err("the folder's path could not be written".into()),
            KNOWN.apply(&mut path_lost, FOLDER_BYTES)
        );
        assert_eq!(before, path_lost.at(site, 7));
        assert_eq!(1, path_lost.writes.len());
        // the instruction is lost: not reported as applied, the game's own instruction stays
        let mut code_lost = game(IMAGE);
        code_lost.lost = Some(1);
        let before = code_lost.at(site, 7);
        assert_eq!(
            Err("the new instruction could not be written".into()),
            KNOWN.apply(&mut code_lost, FOLDER_BYTES)
        );
        assert_eq!(before, code_lost.at(site, 7));
    }

    /// A base folder below the system's temp folder, removed at the end, holding the profile's empty content folder.
    struct Dir(PathBuf);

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

        fn content(&self) -> PathBuf {
            self.0.join(folder(false))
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
            let path = self.content().join(relative);
            std::fs::create_dir_all(path.parent().unwrap()).unwrap();
            std::fs::write(path, b"x").unwrap();
        }
    }

    impl Drop for Dir {
        fn drop(&mut self) {
            let _ = std::fs::remove_dir_all(&self.0);
        }
    }

    /// Whether `got` (the path given to the game: the long name, or the short one when the temp folder is not ASCII) is the folder `want`.
    fn is_folder(got: &[u8], want: &Path) -> bool {
        let got = PathBuf::from(String::from_utf8(got.to_vec()).unwrap());
        got.is_absolute()
            && got.to_str().is_some_and(|t| !t.ends_with('\\'))
            && std::fs::canonicalize(&got).unwrap() == std::fs::canonicalize(want).unwrap()
    }

    fn found(result: Folder, want: &Path) {
        let path = result.unwrap().expect("no folder to mount");
        assert!(is_folder(&path, want), "{}", String::from_utf8_lossy(&path));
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
        found(resolve(dir.local_app_data(), false), &dir.content());
    }

    #[test]
    fn an_archive_deeper_than_any_fixed_depth_is_found() {
        let dir = Dir::new("deeper");
        dir.file("a/b/c/d/e/f/g/h/i/j/k/pack.arc");
        found(resolve(dir.local_app_data(), false), &dir.content());
    }

    #[test]
    fn a_folder_with_an_archive_at_any_depth_gives_its_path_without_an_ending_backslash() {
        let top = Dir::new("top");
        top.file("pack.arc");
        let deep = Dir::new("deep");
        deep.file("a/b/c/pack.arc");
        for dir in [&top, &deep] {
            found(resolve(dir.local_app_data(), false), &dir.content());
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
        found(
            resolve(dir.local_app_data(), true),
            &dir.0.join(folder(true)),
        );
        dir.file("pack.arc");
        found(resolve(dir.local_app_data(), false), &dir.content());
        assert_ne!(
            resolve(dir.local_app_data(), false),
            resolve(dir.local_app_data(), true)
        );
    }

    #[test]
    fn a_base_that_is_not_absolute_is_refused_before_anything_is_looked_at() {
        for base in [r"relative\path", ".", r"\no-drive", "C:drive-relative"] {
            let why = Err("the local application data folder is not an absolute path".into());
            assert_eq!(why, resolve(Some(OsString::from(base)), false), "{base}");
            assert_eq!(why, resolve(Some(OsString::from(base)), true), "{base}");
        }
    }

    /// The base is the Windows known folder, whatever the environment says. Only the base is asked for: the user's own content folder is never looked at by a test.
    #[cfg(windows)]
    #[test]
    fn the_base_is_the_known_folder_and_not_the_environment() {
        let known = local_app_data().expect("no known folder");
        assert!(Path::new(&known).is_absolute());
        let saved = std::env::var_os("LOCALAPPDATA");
        let elsewhere = OsString::from(r"C:\somewhere\else");
        // SAFETY: no other test of this crate reads or writes the variable.
        unsafe { std::env::set_var("LOCALAPPDATA", &elsewhere) };
        let after = local_app_data();
        match saved {
            // SAFETY: as above.
            Some(v) => unsafe { std::env::set_var("LOCALAPPDATA", v) },
            None => unsafe { std::env::remove_var("LOCALAPPDATA") },
        }
        assert_eq!(Some(known.clone()), after);
        assert_ne!(elsewhere, known);
    }

    /// A non-ASCII folder that exists, spelled as this PC allows: the 8.3 name of the folder; on a volume with 8.3 names off the bytes of the system's code page; refused when that code page lacks the letter.
    #[cfg(windows)]
    #[test]
    fn a_non_ascii_folder_is_given_by_its_short_name_or_in_the_code_page() {
        use windows_sys::Win32::Globalization::GetACP;
        let base =
            std::env::temp_dir().join(format!("hr-content-{}-\u{fc}ser", std::process::id()));
        let _ = std::fs::remove_dir_all(&base);
        let dir = base.join(folder(false));
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join("pack.arc"), b"x").unwrap();
        std::fs::write(dir.join("pack.tab"), b"x").unwrap();
        let got = super::resolve(Some(base.clone().into_os_string()), false);
        match (short_name(&dir), in_code_page(&dir, 0)) {
            (Some(short), _) => {
                let path = got.unwrap().unwrap();
                assert_eq!(short.as_bytes(), path);
                assert!(is_folder(&path, &dir));
                assert_ne!(PathBuf::from(short), dir);
            }
            (None, Some(bytes)) => {
                assert_eq!(Ok(Some(bytes.clone())), got);
                // SAFETY: the call takes nothing and only returns the system's code page.
                if matches!(unsafe { GetACP() }, 1250 | 1252) {
                    assert!(bytes.contains(&0xFC), "not the code page's u umlaut");
                }
            }
            (None, None) => assert_eq!(
                Err(
                    "the folder's path has characters the game cannot read and no short name"
                        .into()
                ),
                got
            ),
        }
        let _ = std::fs::remove_dir_all(&base);
    }

    #[test]
    fn the_folders_own_path_must_stay_under_the_limit_whatever_the_temp_folder_is() {
        let ok = format!(r"C:\{}", "x".repeat(MAX_PATH_BYTES - 4));
        let long = format!(r"C:\{}", "x".repeat(MAX_PATH_BYTES - 3));
        assert_eq!(Ok(ok.clone().into_bytes()), ansi(Path::new(&ok)));
        let Err(why) = ansi(Path::new(&long)) else {
            panic!("a path of 200 bytes was accepted")
        };
        assert!(why.contains("fewer than 200"), "{why}");
    }

    /// The shared spellings (the launcher's `HrCore.Spell` is held to the same ones): a letter of the code page, one outside it, one the code page only fits approximately, double-byte and UTF-8 code pages.
    #[cfg(windows)]
    #[test]
    fn a_path_with_no_8_3_name_is_the_code_pages_bytes_only_when_that_is_exact() {
        #[derive(serde::Deserialize)]
        struct Case {
            path: String,
            page: u32,
            /// Absent for page 0: the same as under the system's own code page.
            #[serde(default)]
            bytes: Option<Vec<u8>>,
        }
        #[derive(serde::Deserialize)]
        struct File {
            spellings: Vec<Case>,
        }
        let file: File = serde_json::from_str(include_str!(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/tests_data/vectors/content_walk.json"
        )))
        .unwrap();
        for c in file.spellings {
            let got = spell(Path::new(&c.path), c.page, |_| None);
            let want = match c.page {
                // SAFETY: the call takes nothing and only returns the system's code page.
                0 => spell(
                    Path::new(&c.path),
                    unsafe { windows_sys::Win32::Globalization::GetACP() },
                    |_| None,
                )
                .ok(),
                _ => c.bytes,
            };
            assert_eq!(want, got.ok(), "{} in {}", c.path, c.page);
        }
        assert_eq!(
            Err("the folder's path has characters the game cannot read and no short name".into()),
            spell(Path::new("C:\\\u{416}"), 1252, |_| None)
        );
        // an ASCII path and an 8.3 name are given as they are, whatever the code page
        assert_eq!(
            Ok(b"C:\\a".to_vec()),
            spell(Path::new(r"C:\a"), 1252, |_| unreachable!())
        );
        assert_eq!(
            Ok(b"C:\\USER~1".to_vec()),
            spell(Path::new("C:\\\u{e9}"), 1252, |_| Some(r"C:\USER~1".into()))
        );
        // the limit counts bytes: 101 characters that are 199 bytes, then 102 that are 201
        let long = |n| format!(r"C:\{}", "\u{3042}".repeat(n));
        assert_eq!(
            199,
            spell(Path::new(&long(98)), 932, |_| None).unwrap().len()
        );
        assert!(spell(Path::new(&long(99)), 932, |_| None).is_err());
    }

    /// Whether the mount is taken when the game is given `ROOT` bytes as the folder's own path: a number here, so the limits are tested on exact values, whatever the temp folder is.
    fn mounts<const ROOT: usize>(dir: &Dir) -> bool {
        match resolve_with(dir.local_app_data(), false, |_| Ok(vec![b'x'; ROOT])) {
            Ok(Some(_)) => true,
            Err(why) if why == TOO_LONG => false,
            other => panic!("{other:?}"),
        }
    }

    #[test]
    fn a_path_the_games_calls_have_no_room_for_refuses_the_whole_tree() {
        // `<folder>\*.*` of the folder itself: 4 more bytes than the folder
        let dir = Dir::new("limits");
        let found = walk(&dir.content());
        assert_eq!((false, 4), (found.pair, found.longest));
        // an archive: the folder, a backslash and the name (9 bytes); its table has the same length: 259 bytes in all are taken, 260 are not
        dir.file("pack.arc");
        assert!(mounts::<{ 259 - 9 }>(&dir));
        assert!(!mounts::<{ 260 - 9 }>(&dir));
        // a mixed set: one pair fits, another in a deeper folder (30 + 1 + 34 bytes below) does not, and nothing is mounted
        let mixed = Dir::new("mixed");
        mixed.file("fits.arc");
        mixed.file(&format!("{}/{}.arc", "d".repeat(30), "f".repeat(30)));
        assert!(mounts::<{ 259 - 66 }>(&mixed));
        assert!(!mounts::<{ 260 - 66 }>(&mixed));
        // a folder of the walk whose search pattern (1 + 20 + 4) is the longest, with its archive elsewhere
        let pattern = Dir::new("pattern");
        pattern.file("pack.arc");
        std::fs::create_dir_all(pattern.content().join("e".repeat(20))).unwrap();
        assert!(mounts::<{ 259 - 25 }>(&pattern));
        assert!(!mounts::<{ 260 - 25 }>(&pattern));
        // names the game skips need no room
        let dots = Dir::new("dots");
        dots.file(&format!(".{}.arc", "h".repeat(100)));
        dots.alone("lonely-with-a-very-long-name-without-a-table.arc");
        dots.file(&format!(".{}/pack.arc", "h".repeat(100)));
        assert_eq!(
            Walk {
                longest: 4,
                ..Walk::default()
            },
            walk(&dots.content())
        );
    }

    #[test]
    fn a_tree_deeper_than_the_limit_is_refused_without_reading_further() {
        let dir = Dir::new("deep-end");
        dir.file("pack.arc");
        // 1 + 100 + 1 + 100 + 1 + 52 + 4 = 259: the last search pattern fits below an empty path
        let fits = format!("{}/{}/{}", "d".repeat(100), "e".repeat(100), "f".repeat(52));
        std::fs::create_dir_all(dir.content().join(&fits)).unwrap();
        assert_eq!(259, walk(&dir.content()).longest);
        // one level further down is refused, and nothing in it is looked at: the table held there would give its own refusal
        let over = format!("{}/{}/{}", "d".repeat(100), "e".repeat(100), "f".repeat(53));
        dir.file(&format!("{over}/beyond.arc"));
        std::fs::remove_file(dir.content().join("pack.arc")).unwrap();
        #[cfg(windows)]
        let _held = held(&dir.content().join(&over).join("beyond.tab"));
        assert_eq!(Err(TOO_LONG.to_string()), scan(&dir.content()));
        assert_eq!(Err(TOO_LONG.into()), resolve(dir.local_app_data(), false));
    }

    /// `file` open without sharing it, as another program may hold it.
    #[cfg(windows)]
    fn held(file: &Path) -> std::fs::File {
        use std::os::windows::fs::OpenOptionsExt;
        std::fs::OpenOptions::new()
            .read(true)
            .share_mode(0)
            .open(file)
            .unwrap()
    }

    #[cfg(windows)]
    #[test]
    fn a_table_that_cannot_be_opened_for_reading_refuses_the_mount() {
        let dir = Dir::new("tab-closed");
        dir.file("pack.arc");
        let tab = dir.content().join("pack.tab");
        let refused = || {
            let Err(why) = resolve(dir.local_app_data(), false) else {
                panic!("a table that cannot be read was taken")
            };
            assert!(
                why.starts_with(
                    "pack.tab in the content could not be opened, the next start tries again: "
                ),
                "{why}"
            );
        };
        // held by another program without sharing
        let held = held(&tab);
        refused();
        drop(held);
        found(resolve(dir.local_app_data(), false), &dir.content());
        // access denied: reading the data is denied to everyone
        let done = std::process::Command::new("icacls")
            .arg(&tab)
            .args(["/deny", "*S-1-1-0:(RD)"])
            .output()
            .unwrap();
        assert!(done.status.success(), "{done:?}");
        refused();
    }

    /// The root is spelled by `unspellable` (as a profile under a non-ASCII user name with no short name would be) or too long: only a folder with an archive pair is refused for it.
    fn unspellable(_: &Path) -> Result<Vec<u8>, String> {
        Err("the folder's path has characters the game cannot read and no short name".into())
    }

    fn too_long(_: &Path) -> Result<Vec<u8>, String> {
        Ok(vec![b'x'; LONGEST])
    }

    #[test]
    fn a_folder_with_no_archive_reports_off_whatever_its_root_or_names_are() {
        let refused =
            Err("the folder's path has characters the game cannot read and no short name".into());
        for spell in [unspellable, too_long] {
            // empty, only notes (one outside ASCII), only a dot file, an archive without its table, a folder outside ASCII with nothing in it
            let dir = Dir::new("nothing");
            let resolve = |dir: &Dir| resolve_with(dir.local_app_data(), false, spell);
            assert_eq!(Ok(None), resolve(&dir));
            dir.alone("notes.txt");
            dir.alone("n\u{f6}te.txt");
            assert_eq!(Ok(None), resolve(&dir));
            dir.alone(".hidden.arc");
            dir.alone("\u{fc}ber.arc");
            std::fs::create_dir_all(dir.content().join("\u{fc}ber")).unwrap();
            assert_eq!(Ok(None), resolve(&dir));
            let only_dot = Dir::new("only-dot");
            only_dot.file(".hidden.arc");
            assert_eq!(Ok(None), resolve(&only_dot));
        }
        // with an archive pair the same roots are refused, each with its own reason
        let dir = Dir::new("pair");
        dir.file("pack.arc");
        assert_eq!(
            refused,
            resolve_with(dir.local_app_data(), false, unspellable)
        );
        assert_eq!(
            Err(TOO_LONG.into()),
            resolve_with(dir.local_app_data(), false, too_long)
        );
    }

    #[test]
    fn a_name_the_games_ansi_calls_cannot_spell_refuses_the_mount_when_an_archive_is_found() {
        let dir = Dir::new("names");
        dir.file("pack.arc");
        dir.file("sub/\u{fc}ber.arc");
        let Err(why) = resolve(dir.local_app_data(), false) else {
            panic!("a non-ASCII name was accepted")
        };
        assert!(why.contains("characters the game cannot read"), "{why}");
        // a folder outside ASCII too, even with the archive elsewhere
        let folder = Dir::new("names-dir");
        folder.file("pack.arc");
        std::fs::create_dir_all(folder.content().join("\u{fc}ber")).unwrap();
        assert!(resolve(folder.local_app_data(), false).is_err());
        // a note outside ASCII, or a dot name, is not reached by the game's calls
        let notes = Dir::new("names-notes");
        notes.file("pack.arc");
        notes.alone("n\u{f6}te.txt");
        notes.alone(".\u{fc}ber.arc");
        assert!(matches!(
            resolve(notes.local_app_data(), false),
            Ok(Some(_))
        ));
    }

    /// A junction (`mklink /J`, no rights needed) from `link` to `target`.
    #[cfg(windows)]
    fn junction(link: &Path, target: &Path) {
        let done = std::process::Command::new("cmd")
            .args(["/C", "mklink", "/J"])
            .arg(link)
            .arg(target)
            .output()
            .unwrap();
        assert!(done.status.success(), "{done:?}");
    }

    /// The cases the launcher's own check of the same folder is run on (`HrCoreTests`): what this module finds in each, as a mount, nothing or a refusal.
    #[cfg(windows)]
    #[test]
    fn the_shared_walk_cases_give_what_the_launchers_check_expects() {
        #[derive(serde::Deserialize)]
        struct Case {
            name: String,
            files: Vec<String>,
            alone: Vec<String>,
            links: Vec<(String, String)>,
            expect: String,
        }
        #[derive(serde::Deserialize)]
        struct File {
            cases: Vec<Case>,
        }
        let file: File = serde_json::from_str(include_str!(concat!(
            env!("CARGO_MANIFEST_DIR"),
            "/tests_data/vectors/content_walk.json"
        )))
        .unwrap();
        assert!(file.cases.len() >= 10);
        for (n, case) in file.cases.iter().enumerate() {
            let dir = Dir::new(&format!("walk{n}"));
            // a folder outside the content, with an archive in it: what a link points to
            let elsewhere = dir.0.join("elsewhere");
            std::fs::create_dir_all(&elsewhere).unwrap();
            std::fs::write(elsewhere.join("y.arc"), b"x").unwrap();
            std::fs::write(elsewhere.join("y.tab"), b"x").unwrap();
            for f in &case.files {
                dir.file(f);
            }
            for f in &case.alone {
                dir.alone(f);
            }
            for (link, _) in &case.links {
                junction(&dir.content().join(link.replace('/', "\\")), &elsewhere);
            }
            let got = resolve(dir.local_app_data(), false);
            let kind = match &got {
                Ok(Some(_)) => "found",
                Ok(None) => "none",
                Err(_) => "refused",
            };
            assert_eq!(case.expect, kind, "{}: {got:?}", case.name);
        }
    }

    #[cfg(windows)]
    #[test]
    fn a_link_for_the_profile_folder_or_the_content_folder_refuses_the_mount() {
        let linked = "the content folder or the one above it is a link";
        // the staging profile's content is a junction to the real one, which holds an archive
        let real = Dir::new("link-real");
        real.file("pack.arc");
        let base = Dir::new("link-profile");
        std::fs::remove_dir_all(base.content()).unwrap();
        junction(&base.content(), &real.content());
        assert_eq!(Err(linked.into()), resolve(base.local_app_data(), false));
        // the profile's folder itself is the junction
        let other = Dir::new("link-profile-dir");
        std::fs::remove_dir_all(&other.0).unwrap();
        std::fs::create_dir_all(&other.0).unwrap();
        junction(
            &other.0.join("hunter-resurgence"),
            &real.0.join("hunter-resurgence"),
        );
        assert_eq!(Err(linked.into()), resolve(other.local_app_data(), false));
    }

    #[cfg(windows)]
    #[test]
    fn a_link_among_the_entries_the_walk_reaches_refuses_the_whole_mount_even_beside_a_good_pair() {
        let outside = Dir::new("link-outside");
        outside.file("evil.arc");
        for place in ["sub", "a/b/c", ".dot"] {
            let dir = Dir::new("link-below");
            dir.file("good.arc");
            let link = dir.content().join(place.replace('/', "\\"));
            std::fs::create_dir_all(link.parent().unwrap()).unwrap();
            junction(&link, &outside.content());
            let Err(why) = resolve(dir.local_app_data(), false) else {
                panic!("a junction at {place} was accepted")
            };
            assert!(why.contains("is a link"), "{why}");
        }
        // many pairs first and the link last: the scan does not stop at a good pair
        let last = Dir::new("link-last");
        for n in 0..20 {
            last.file(&format!("pack{n}.arc"));
        }
        junction(&last.content().join("zzz"), &outside.content());
        assert!(resolve(last.local_app_data(), false).is_err());
    }

    /// The table is looked at without following a link: a link whose target is gone (so that following it would find nothing) is still refused, and a missing table is an unpaired archive.
    #[cfg(windows)]
    #[test]
    fn the_table_lookup_does_not_follow_a_link() {
        let dir = Dir::new("tab-link");
        let arc = dir.content().join("pack.arc");
        std::fs::write(&arc, b"x").unwrap();
        assert_eq!(Ok(false), has_table(&arc));
        let target = dir.0.join("target");
        std::fs::create_dir_all(&target).unwrap();
        junction(&dir.content().join("pack.tab"), &target);
        // a followed link would say "no table" (a folder is no file) or, with the target gone, "no such file"
        assert_eq!(
            Err("pack.tab in the content is a link".into()),
            has_table(&arc)
        );
        std::fs::remove_dir_all(&target).unwrap();
        assert_eq!(
            Err("pack.tab in the content is a link".into()),
            has_table(&arc)
        );
        assert!(resolve(dir.local_app_data(), false).is_err());
    }

    /// The game does not walk a name that starts with a dot, so a link inside such a folder is never reached.
    #[cfg(windows)]
    #[test]
    fn a_link_inside_a_folder_the_walk_skips_is_not_visited() {
        let outside = Dir::new("dot-outside");
        outside.file("evil.arc");
        let dir = Dir::new("dot-inside");
        dir.file("good.arc");
        std::fs::create_dir_all(dir.content().join(".hidden")).unwrap();
        junction(
            &dir.content().join(".hidden").join("inner"),
            &outside.content(),
        );
        found(resolve(dir.local_app_data(), false), &dir.content());
    }

    /// A linked `.tab` or `.arc` does not count: whenever the link was made the mount is refused. A file link needs a right some PCs do not give (error 1314), and only that error skips the test, never on GitHub Actions (whose Windows runners have the right).
    #[cfg(windows)]
    #[test]
    fn a_linked_table_or_archive_does_not_count() {
        let real = Dir::new("flink-real");
        real.file("pack.arc");
        for (linked, other) in [("pack.tab", "pack.arc"), ("pack.arc", "pack.tab")] {
            let dir = Dir::new("flink");
            std::fs::write(dir.content().join(other), b"x").unwrap();
            match std::os::windows::fs::symlink_file(
                real.content().join(linked),
                dir.content().join(linked),
            ) {
                Ok(()) => {}
                Err(e)
                    if e.raw_os_error() == Some(1314)
                        && std::env::var_os("GITHUB_ACTIONS").is_none() =>
                {
                    eprintln!("skipped: no right to make file links ({e})");
                    return;
                }
                Err(e) => panic!("the link could not be made: {e}"),
            }
            let Err(why) = resolve(dir.local_app_data(), false) else {
                panic!("a linked {linked} was accepted")
            };
            assert!(why.contains("is a link"), "{why}");
        }
    }
}
