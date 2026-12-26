use crate::game::{Game, Outcome, d, h};
use crate::patches::host_patch;

/// The game's crash reporter is a DLL next to the exe that every start turns off (`-nosentry`), because its reports, with the player's id, would go to the original third-party service.
/// The one call that starts the reporter is pointed at a routine in a page of the game's memory: it finds the reporter's DLL, checks four values of its code, points the reports at `https://<key>@<direct host>/34`
/// (a key of zeros) and changes the text the reporter looks for in the command line to one that never occurs there, then runs the reporter's start unchanged; a failed check returns 0 without starting it, the same as `-nosentry`.
/// Every launcher-side value is checked before anything is written, the page is read back, and the call is written last (#1122).
/// An applied patch means only that the call was retargeted: nothing reports a failed check of the routine inside the game, and the only sign is that the game folder gets no `.sentry-native` run folder.
#[derive(Debug, Clone, Copy)]
pub struct CrashRedirect {
    /// Offset of the call that starts the reporter (`call [slot]`, six bytes), pointed at the routine.
    pub site: u32,
    /// Offset of the exe's import slot of the reporter's start function (checked, never changed); it holds the function's address, which gives the DLL's base.
    pub init: u32,
    /// Offset of the exe's import of `GetModuleHandleA`.
    pub get_module: u32,
    /// Offset of the exe's import of `GetProcAddress`.
    pub get_proc: u32,
}

impl CrashRedirect {
    pub const KNOWN: Self = Self {
        site: 1176200,
        init: 9807272,
        get_module: 9806136,
        get_proc: 9806148,
    };

    /// The DLLs of the game's folder the reporter is made of: both must be the clean files (the launcher checks them).
    pub const DLLS: [&'static str; 2] = ["sentry.dll", "SentryProxy.dll"];

    /// The two texts the game pushes just before the call (checked, never changed): offsets of the game's own text and of the product's.
    const FIRST: u32 = 10816936;
    const SECOND: u32 = 10762032;

    /// Where the page's four texts start: `kernel32.dll`, `VirtualProtect`, the text the reporter looks for instead of `-nosentry` and the address the reports go to; the routine takes the first 201 bytes.
    const KERNEL: u32 = 201;
    const PROTECT: u32 = 214;
    const NEUTRAL: u32 = 229;
    const ADDRESS: u32 = 255;

    /// The bytes of the six-byte call and the two pushes before it that must be there (16 bytes, from ten bytes before the site).
    pub fn before(&self, image: u32) -> Vec<u8> {
        cat(&[
            &h("68"),
            &d(image.wrapping_add(Self::FIRST)),
            &h("68"),
            &d(image.wrapping_add(Self::SECOND)),
            &h("FF15"),
            &d(image.wrapping_add(self.init)),
        ])
    }

    /// The page for an image loaded at `image`, written at `page`: the 201 bytes of the routine, then its four texts. It uses absolute addresses only.
    pub fn code(&self, image: u32, page: u32, host: &str) -> Vec<u8> {
        let (init, get_module, get_proc) = (
            d(image.wrapping_add(self.init)),
            d(image.wrapping_add(self.get_module)),
            d(image.wrapping_add(self.get_proc)),
        );
        let address: Vec<u8> = format!("https://{}@{host}/34\0", "0".repeat(32))
            .chars()
            .map(|c| if c.is_ascii() { c as u8 } else { b'?' })
            .collect();
        cat(&[
            // push ebx, esi; mov esi, [the slot] (the address of the reporter's start function in the DLL); sub esi, that function's offset in the DLL: esi is the DLL's base
            &h("53 56 8B35"),
            &init,
            &h("81EE 60210000"),
            // the four values of the DLL's code, each a jne to the failure: the push of the text the reporter looks for (its opcode, then the text's address), the push of the address the reports go to (the same two)
            &h("80BE 85210000 68 0F85 A9000000  8D86 00420000 3986 86210000 0F85 97000000"),
            &h("80BE C5210000 68 0F85 8A000000  8D86 10420000 3986 C6210000 0F85 78000000"),
            // GetModuleHandleA("kernel32.dll"), then GetProcAddress(it, "VirtualProtect"): each result tested, the failure on 0
            &h("68"),
            &d(page.wrapping_add(Self::KERNEL)),
            &h("FF15"),
            &get_module,
            &h("85C0 0F84 65000000 68"),
            &d(page.wrapping_add(Self::PROTECT)),
            &h("50 FF15"),
            &get_proc,
            &h("85C0 0F84 51000000"),
            // ebx = VirtualProtect; room for the old protection and a scratch; VirtualProtect(the two pushes' operands, 69 bytes, read-write-execute (another thread may run the page meanwhile), &old); 0: the failure that drops the room
            &h("89C3 83EC08 54 6A40 6A45 8D86 86210000 50 FFD3 85C0 0F84 33000000"),
            // the address the reports go to first (while the text still matches the reporter stays off), then the text it looks for
            &h("C786 C6210000"),
            &d(page.wrapping_add(Self::ADDRESS)),
            &h("C786 86210000"),
            &d(page.wrapping_add(Self::NEUTRAL)),
            // the protection back (its result is ignored: the writes are done), the room dropped, the registers back, then jmp [the slot]: the reporter's own start, with the stack as the game left it
            &h("8D442404 50 FF742404 6A45 8D86 86210000 50 FFD3 83C408 5E 5B FF25"),
            &init,
            // the failure that drops the room; the failure: return 0 as the reporter does when switched off, the registers back
            &h("83C408 31C0 5E 5B C3"),
            // the texts
            b"kernel32.dll\0",
            b"VirtualProtect\0",
            b"-redirected-crash-reports\0",
            &address,
        ])
    }

    /// Checks the name, the DLLs (`dlls_clean`: [`Self::DLLS`] are the clean files) and the bytes of the call, then writes the page, reads it back, writes the call last and reads it back;
    /// nothing is written unless every check passed, and until the call is written no code points at the page.
    pub fn apply(&self, game: &mut impl Game, host: &str, dlls_clean: bool) -> Outcome {
        if !host_patch::valid(host) {
            return Err("the announced name is not a name the game can be pointed at".into());
        }
        if !dlls_clean {
            return Err("the DLLs of the crash reporter are not the known ones".into());
        }
        let image = game.image();
        let site = image.wrapping_add(self.site);
        let found = if image == 0 {
            None
        } else {
            game.read(site.wrapping_sub(10), 16)
        };
        let Some(found) = found else {
            return Err("the game's memory could not be read".into());
        };
        if found != self.before(image) {
            return Err("the game's code holds other values at the crash reporter's start".into());
        }
        let size = self.code(image, 0, host).len();
        let page = game.allocate(size, false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        let code = self.code(image, page, host);
        if !game.write(page, &code) {
            return Err("the routine could not be written".into());
        }
        if game.read(page, code.len()).as_deref() != Some(code.as_slice()) {
            return Err("the routine reads back otherwise".into());
        }
        let call = cat(&[
            &h("E8"),
            &d(page.wrapping_sub(site.wrapping_add(5))),
            &h("90"),
        ]);
        if !game.write(site, &call) {
            return Err("the call could not be retargeted".into());
        }
        if game.read(site, call.len()).as_deref() == Some(call.as_slice()) {
            Ok(())
        } else {
            Err("the call reads back otherwise".into())
        }
    }
}

fn cat(parts: &[&[u8]]) -> Vec<u8> {
    parts.concat()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use iced_x86::{Decoder, DecoderOptions, Instruction};

    const KNOWN: CrashRedirect = CrashRedirect::KNOWN;
    const HOST: &str = "play.example.org";

    fn hex(bytes: &[u8]) -> String {
        bytes.iter().map(|b| format!("{b:02X}")).collect()
    }

    fn site() -> u32 {
        IMAGE + KNOWN.site
    }

    /// An image with the call's 16 bytes as the known exe has them, the rest zero.
    fn game() -> FakeGame {
        let mut game = FakeGame::new(IMAGE, vec![0; 1_200_000]);
        let at = KNOWN.site as usize - 10;
        game.memory[at..at + 16].copy_from_slice(&KNOWN.before(IMAGE));
        game
    }

    fn assert_nothing(mut game: FakeGame, host: &str, dlls_clean: bool, why: &str) {
        assert_eq!(
            Err(why.to_string()),
            KNOWN.apply(&mut game, host, dlls_clean)
        );
        assert!(game.writes.is_empty());
        assert_eq!(0, game.allocated);
    }

    #[test]
    fn the_page_is_the_specified_routine_and_its_four_texts() {
        let page = KNOWN.code(4194304, 8126464, HOST);
        assert_eq!(
            concat!(
                "53568B35A8A5D50081EE6021000080BE85210000680F85A90000008D86004200003986862100000F859700000080BEC52100",
                "00680F858A0000008D86104200003986C62100000F857800000068C9007C00FF1538A1D50085C00F846500000068D6007C00",
                "50FF1544A1D50085C00F845100000089C383EC08546A406A458D868621000050FFD385C00F8433000000C786C6210000FF00",
                "7C00C78686210000E5007C008D44240450FF7424046A458D868621000050FFD383C4085E5BFF25A8A5D50083C40831C05E5B",
                "C3"
            ),
            hex(&page[..201])
        );
        assert_eq!(
            format!(
                "kernel32.dll\0VirtualProtect\0-redirected-crash-reports\0https://{}@{HOST}/34\0",
                "0".repeat(32)
            )
            .as_bytes(),
            &page[201..]
        );
        assert_eq!(316, page.len());
        // the two pushes and the call the game has before the patch, at that image
        assert_eq!(
            "68A80DE500683037E400FF15A8A5D500",
            hex(&KNOWN.before(4194304))
        );
    }

    #[test]
    fn on_the_expected_bytes_the_page_is_written_then_the_call_last() {
        let mut game = game();
        assert_eq!(Ok(()), KNOWN.apply(&mut game, HOST, true));
        let code = KNOWN.code(IMAGE, PAGE, HOST);
        assert_eq!(
            vec![PAGE, site()],
            game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
        assert_eq!(code, game.at(PAGE, code.len()));
        assert_eq!(code.len(), game.allocated);
        assert!(!game.last_writable);
        let mut call = vec![232];
        call.extend(d(PAGE.wrapping_sub(site() + 5)));
        call.push(144);
        assert_eq!(call, game.at(site(), 6));
    }

    #[test]
    fn a_name_the_host_patch_refuses_writes_nothing() {
        for host in ["play.example.dev", "localhost", "Play.Example.Org"] {
            assert_nothing(
                game(),
                host,
                true,
                "the announced name is not a name the game can be pointed at",
            );
        }
    }

    #[test]
    fn dlls_that_are_not_clean_write_nothing() {
        assert_nothing(
            game(),
            HOST,
            false,
            "the DLLs of the crash reporter are not the known ones",
        );
    }

    #[test]
    fn any_other_byte_at_the_call_writes_nothing() {
        for at in 0..16 {
            let mut game = game();
            let i = KNOWN.site as usize - 10 + at;
            game.memory[i] = game.memory[i].wrapping_add(1);
            assert_nothing(
                game,
                HOST,
                true,
                "the game's code holds other values at the crash reporter's start",
            );
        }
    }

    #[test]
    fn an_unreadable_game_or_no_page_writes_nothing() {
        assert_nothing(
            FakeGame::new(0, vec![0; 1_200_000]),
            HOST,
            true,
            "the game's memory could not be read",
        );
        let mut no_page = game();
        no_page.can_allocate = false;
        assert_eq!(
            Err("no memory could be allocated in the game".to_string()),
            KNOWN.apply(&mut no_page, HOST, true)
        );
        assert!(no_page.writes.is_empty());
    }

    #[test]
    fn a_page_that_cannot_be_written_or_reads_back_otherwise_leaves_the_call() {
        let mut no_write = game();
        no_write.writes_allowed = 0;
        assert_eq!(
            Err("the routine could not be written".to_string()),
            KNOWN.apply(&mut no_write, HOST, true)
        );
        assert!(no_write.writes.is_empty());
        let mut lost = game();
        lost.lost = Some(0);
        assert_eq!(
            Err("the routine reads back otherwise".to_string()),
            KNOWN.apply(&mut lost, HOST, true)
        );
        assert_eq!(
            vec![PAGE],
            lost.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        ); // the page alone: no code points at it
    }

    #[test]
    fn a_failed_call_write_or_read_back_is_reported() {
        let mut no_call = game();
        no_call.writes_allowed = 1;
        assert_eq!(
            Err("the call could not be retargeted".to_string()),
            KNOWN.apply(&mut no_call, HOST, true)
        );
        let mut lost = game();
        lost.lost = Some(1);
        assert_eq!(
            Err("the call reads back otherwise".to_string()),
            KNOWN.apply(&mut lost, HOST, true)
        );
    }

    #[test]
    fn the_routine_decodes_to_valid_instructions_up_to_its_texts() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864)] {
            let code = KNOWN.code(image, page, HOST);
            let routine = &code[..CrashRedirect::KERNEL as usize];
            let mut decoder = Decoder::with_ip(32, routine, page as u64, DecoderOptions::NONE);
            let mut instruction = Instruction::default();
            while decoder.can_decode() {
                decoder.decode_out(&mut instruction);
                assert!(
                    !instruction.is_invalid(),
                    "invalid at {:#x}",
                    instruction.ip()
                );
            }
            assert_eq!(routine.len(), decoder.position());
        }
    }
}
