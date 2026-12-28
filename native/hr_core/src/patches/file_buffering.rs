use super::content_folder::Folder;
use crate::game::{Game, Outcome, check_all};

/// The game opens every archive, its own and those of the content folder, and every loose file it streams in one place, unbuffered, and reads them in steps of 2048 bytes. Windows refuses an
/// unbuffered read that does not start and end on a sector of the drive, so on a drive with 4096-byte sectors most reads fail at once. The game then waits for itself: it freezes at every start.
/// This opens the files buffered, where a read may start and end anywhere; the reads stay asynchronous and return the same bytes, also at the end of a file. What the game opens elsewhere
/// (settings, saves, sounds that play from a file) is buffered already.
/// Only for a drive that needs it (`needed`): elsewhere the game reads faster past Windows' file cache (a hunt loaded in 23.5 s, and in 25.4 s buffered with nothing in the cache yet).
#[derive(Debug, Clone, Copy)]
pub struct FileBuffering {
    /// The offset of the highest byte of the flags the file is opened with.
    pub flags: u32,
    pub checks: &'static [(u32, &'static str)],
}

/// The highest byte of the flags: asynchronous (0x40) and, before the fix, unbuffered (0x20).
const BUFFERED: u8 = 0x40;

/// The game reads in steps of this many bytes.
const STEP: u32 = 2048;

/// Whether Windows refuses the game's own way to read on a drive it reads from. Asked of the game's folder, of every link in it (a player may have linked a folder or a single archive to another
/// drive; everything else lies on its folder's drive) and of the content folder. Without a usable answer the fix is applied: it works on every drive, and slower loading is better than a freeze.
#[cfg(windows)]
pub fn needed(content: &Folder) -> bool {
    let exe = std::env::current_exe().ok();
    exe.as_deref()
        .and_then(std::path::Path::parent)
        .is_none_or(|game| needed_in(game, content))
}

#[cfg(windows)]
fn needed_in(game: &std::path::Path, content: &Folder) -> bool {
    if let Ok(Some(folder)) = content
        // in the code page the game opens it with; it holds no links (`content_folder::resolve`)
        && refuses(sector(Name::Ansi([folder.as_slice(), &[0]].concat())))
    {
        return true;
    }
    refuses(sector(Name::wide(game)))
        // a linked folder is asked about but not searched, except the archives' own
        || [game, &game.join("archives")]
            .iter()
            .any(|folder| a_link_needs_it(folder).unwrap_or(true))
}

/// An error when a folder could not be listed.
#[cfg(windows)]
fn a_link_needs_it(folder: &std::path::Path) -> std::io::Result<bool> {
    for entry in std::fs::read_dir(folder)? {
        let entry = entry?;
        // said by the listing itself, nothing is opened; a junction counts as a link
        let kind = entry.file_type()?;
        if kind.is_symlink() && refuses(sector(Name::wide(&entry.path())))
            || kind.is_dir() && a_link_needs_it(&entry.path())?
        {
            return Ok(true);
        }
    }
    Ok(false)
}

/// A step fits only a sector size it is a multiple of; none, or 0, is no answer.
fn refuses(sector: Option<u32>) -> bool {
    sector.is_none_or(|bytes| bytes == 0 || !STEP.is_multiple_of(bytes))
}

/// A path with its ending NUL.
#[cfg(windows)]
enum Name {
    Wide(Vec<u16>),
    Ansi(Vec<u8>),
}

#[cfg(windows)]
impl Name {
    fn wide(path: &std::path::Path) -> Self {
        use std::os::windows::ffi::OsStrExt;
        Self::Wide(path.as_os_str().encode_wide().chain([0]).collect())
    }
}

/// The logical sector size of the drive a file or folder lies on, links followed.
#[cfg(windows)]
fn sector(path: Name) -> Option<u32> {
    use core::ptr::{null, null_mut};
    use windows_sys::Win32::Foundation::{CloseHandle, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::Storage::FileSystem::{
        CreateFileA, CreateFileW, FILE_FLAG_BACKUP_SEMANTICS, FILE_SHARE_DELETE, FILE_SHARE_READ,
        FILE_SHARE_WRITE, FILE_STORAGE_INFO, FileStorageInfo, GetFileInformationByHandleEx,
        OPEN_EXISTING,
    };

    let share = FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE;
    let (how, flags) = (OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS);
    let mut info = FILE_STORAGE_INFO::default();
    // SAFETY: both names end with a NUL, the structure is as long as the call is told, and the handle is closed once.
    unsafe {
        let handle = match &path {
            Name::Wide(n) => CreateFileW(n.as_ptr(), 0, share, null(), how, flags, null_mut()),
            Name::Ansi(n) => CreateFileA(n.as_ptr(), 0, share, null(), how, flags, null_mut()),
        };
        if handle == INVALID_HANDLE_VALUE {
            return None;
        }
        let ok = GetFileInformationByHandleEx(
            handle,
            FileStorageInfo,
            (&raw mut info).cast(),
            size_of::<FILE_STORAGE_INFO>() as u32,
        );
        CloseHandle(handle);
        (ok != 0).then_some(info.LogicalBytesPerSector)
    }
}

impl FileBuffering {
    pub const KNOWN: Self = Self {
        flags: 6_970_604,
        checks: &[
            // the only call that opens a file for these reads, from the choice of the name to the check of the result
            (
                6_970_584,
                "83 7C 24 3C 10 8B 44 24 28 73 04 8D 44 24 28 57 68 00 00 00 60 6A 03 57 6A 01 68 00 00 00 80 50 FF 15 @9806040 89 45 3C 83 F8 FF",
            ),
        ],
    };

    /// Checks the call, then writes one byte.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        if !game.write(image.wrapping_add(self.flags), &[BUFFERED]) {
            return Err("the byte could not be written, nothing was changed".into());
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use crate::game::expect;

    const KNOWN: FileBuffering = FileBuffering::KNOWN;

    fn game() -> FakeGame {
        let (at, expected) = KNOWN.checks[0];
        let call = expect(expected, IMAGE);
        let mut memory = vec![0; at as usize + call.len()];
        memory[at as usize..].copy_from_slice(&call);
        FakeGame::new(IMAGE, memory)
    }

    #[test]
    fn a_drive_whose_sectors_the_steps_do_not_fit_and_an_answer_that_is_none_need_it() {
        assert!([512, 1024, 2048].iter().all(|&s| !refuses(Some(s))));
        assert!([4096, 8192, 0, 520].iter().all(|&s| refuses(Some(s))));
        assert!(refuses(None));
    }

    #[cfg(windows)]
    #[test]
    fn windows_is_asked_about_every_place_the_game_reads_and_one_it_cannot_open_needs_it() {
        let game = std::env::temp_dir().join(format!("hr_buffering_{}", std::process::id()));
        let archives = game.join("archives");
        std::fs::create_dir_all(&archives).unwrap();
        std::fs::write(archives.join("a.arc"), b"a").unwrap();
        // the root of the same drive: ASCII whatever the user is called
        let root = game.components().next().unwrap().as_os_str();
        let root = [root.to_str().unwrap().as_bytes(), b"\\"].concat();

        // the test's own drive, whichever sectors it has
        let size = sector(Name::wide(&game));
        assert!(matches!(size, Some(512 | 4096)), "{size:?}");
        let here = refuses(size);
        assert_eq!(here, needed_in(&game, &Ok(None)));
        assert_eq!(here, needed_in(&game, &Err("not mounted".into())));
        assert_eq!(here, needed_in(&game, &Ok(Some(root.clone()))));

        let none = [&root[..], b"no such folder"].concat();
        assert!(needed_in(&game, &Ok(Some(none))));
        // a linked folder and one linked archive of several: a junction (no rights needed) to a folder that is not there
        let junction = |link: &std::path::Path, target: &std::path::Path| {
            let done = std::process::Command::new("cmd")
                .args(["/C", "mklink", "/J"])
                .args([link, target])
                .output()
                .unwrap();
            assert!(done.status.success(), "{done:?}");
        };
        for link in [game.join("more"), archives.join("b.arc")] {
            junction(&link, &game.join("none"));
            assert!(needed_in(&game, &Ok(None)), "{link:?}");
            std::fs::remove_dir(&link).unwrap();
        }
        // the archives' folder is a link itself, and one archive in it is linked on
        let moved = game.with_extension("moved");
        std::fs::rename(&archives, &moved).unwrap();
        junction(&archives, &moved);
        assert_eq!(here, needed_in(&game, &Ok(None)));
        junction(&moved.join("b.arc"), &game.join("none"));
        assert!(needed_in(&game, &Ok(None)));
        std::fs::remove_dir(moved.join("b.arc")).unwrap();
        std::fs::remove_dir(&archives).unwrap();
        std::fs::remove_dir_all(&moved).unwrap();
        std::fs::remove_dir_all(&game).unwrap();
        assert!(needed_in(&game, &Ok(None)));
    }

    /// The operand of the `push` that hands over the flags.
    fn flags(game: &FakeGame) -> u32 {
        let end = KNOWN.flags as usize + 1;
        assert_eq!(0x68, game.memory[end - 5]);
        u32::from_le_bytes(game.memory[end - 4..end].try_into().unwrap())
    }

    #[test]
    fn the_files_are_opened_asynchronous_as_before_but_no_longer_unbuffered() {
        let mut game = game();
        let before = game.memory.clone();
        assert_eq!(0x6000_0000, flags(&game));
        assert_eq!(Ok(()), KNOWN.apply(&mut game));
        assert_eq!(0x4000_0000, flags(&game));
        let changed = (0..before.len()).filter(|&i| before[i] != game.memory[i]);
        assert_eq!(vec![KNOWN.flags as usize], changed.collect::<Vec<_>>());
    }

    #[test]
    fn another_byte_anywhere_in_the_call_a_second_application_and_a_refused_write_change_nothing() {
        let (at, expected) = KNOWN.checks[0];
        for i in 0..expect(expected, IMAGE).len() {
            let mut game = game();
            game.memory[at as usize + i] ^= 1;
            assert_eq!(
                Err("check 1 holds other values".to_string()),
                KNOWN.apply(&mut game)
            );
            assert!(game.writes.is_empty());
        }

        let mut twice = game();
        assert_eq!(Ok(()), KNOWN.apply(&mut twice));
        assert_eq!(
            Err("check 1 holds other values".to_string()),
            KNOWN.apply(&mut twice)
        );
        assert_eq!(1, twice.writes.len());

        let mut refused = game();
        refused.writes_allowed = 0;
        assert!(KNOWN.apply(&mut refused).is_err());
        assert_eq!(0x6000_0000, flags(&refused));
        assert!(KNOWN.apply(&mut FakeGame::new(0, Vec::new())).is_err());
    }
}
