use crate::game::{Game, Outcome, d, h};

/// The game's own HTTP requests never ask for a compressed reply, and the connect reply is 400 to 940 KB of JSON that compresses to about 15% (#1252). The game's call of its session setup, right after `WinHttpOpen`, is pointed at a routine
/// that finds `WinHttpSetOption` through the game's imports of `GetModuleHandleA` and `GetProcAddress`, sets `WINHTTP_OPTION_DECOMPRESSION` to gzip and deflate on the new session and jumps to the session setup.
/// WinHTTP then asks for compressed replies and hands the game the reply decompressed; a failure is ignored (before Windows 8.1 the option does not exist).
/// Every value is checked before anything is written, the page is read back, and the call is written last.
/// Safe only because each read returns exactly the announced count and 0 is announced only at the end: the game grows its reply by WinHTTP's "data available" count and never looks at how many bytes the read returned.
/// It matters on a slow path (about 6 KB/s), where the uncompressed reply took 60 to 140 s, past the game's connect and receive time-outs of 30 and 60 s.
#[derive(Debug, Clone, Copy)]
pub struct Decompression {
    /// Offset of the call of the session setup (`call`, five bytes) after `WinHttpOpen`, pointed at the routine.
    pub site: u32,
    /// Offset of the game's session setup, where the routine jumps (its first instruction checked, never changed).
    pub setup: u32,
    /// Offset of the game's session handle, which the setup reads.
    pub session: u32,
    /// Offset of the exe's import of `WinHttpOpen`.
    pub open: u32,
    /// Offset of the exe's import of `GetModuleHandleA`.
    pub get_module: u32,
    /// Offset of its hint and name, which the import holds until the game runs.
    pub get_module_name: u32,
    /// Offset of the exe's import of `GetProcAddress`.
    pub get_proc: u32,
    /// Offset of its hint and name.
    pub get_proc_name: u32,
}

impl Decompression {
    pub const KNOWN: Self = Self {
        site: 6139257,
        setup: 7030832,
        session: 14214128,
        open: 9807472,
        get_module: 9806136,
        get_module_name: 11835946,
        get_proc: 9806148,
        get_proc_name: 11835882,
    };

    /// Where the page's data start, after the routine (53 bytes) and a filler: the flags (gzip and deflate), `winhttp.dll` and `WinHttpSetOption`; [`Self::SIZE`] is the whole.
    pub const FLAGS: u32 = 56;
    pub const DLL: u32 = 60;
    pub const NAME: u32 = 72;
    pub const SIZE: usize = 89;

    /// The routine and its data for an image loaded at `image`, written at `page`. It uses absolute addresses but for the jump.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        cat(&[
            // GetModuleHandleA("winhttp.dll") (the game imports it, so it is loaded); 0: jz to the jump
            &h("68"),
            &d(page.wrapping_add(Self::DLL)),
            &h("FF15"),
            &d(image.wrapping_add(self.get_module)),
            &h("85C0 7421"),
            // GetProcAddress(it, "WinHttpSetOption"); 0: jz to the jump
            &h("68"),
            &d(page.wrapping_add(Self::NAME)),
            &h("50 FF15"),
            &d(image.wrapping_add(self.get_proc)),
            &h("85C0 7411"),
            // WinHttpSetOption(the session, WINHTTP_OPTION_DECOMPRESSION, &flags, 4); its result is ignored
            &h("6A04 68"),
            &d(page.wrapping_add(Self::FLAGS)),
            &h("6A76 FF35"),
            &d(image.wrapping_add(self.session)),
            &h("FFD0"),
            // the jump: the game's session setup, which returns to the game's call; filler up to the data
            &h("E9"),
            &d(image
                .wrapping_add(self.setup)
                .wrapping_sub(page.wrapping_add(53))),
            &h("CCCCCC"),
            // WINHTTP_DECOMPRESSION_FLAG_ALL (gzip and deflate), the module's name, the function's name
            &d(3),
            b"winhttp.dll\0",
            b"WinHttpSetOption\0",
        ])
    }

    /// The call at the site of an image loaded at `image` when it calls `target`.
    fn call(&self, image: u32, target: u32) -> Vec<u8> {
        cat(&[
            &h("E8"),
            &d(target.wrapping_sub(image.wrapping_add(self.site).wrapping_add(5))),
        ])
    }

    /// Checks every place, then writes the page, reads it back, points the call at it and reads that back; nothing is written unless every check passed, and until the call is written no code points at the page.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        let checks: [(u32, Vec<u8>, &str); 6] = [
            // call [WinHttpOpen]; mov [session], eax; cmp eax, ebx; jz past the call; call the setup
            (
                self.site.wrapping_sub(15),
                cat(&[
                    &h("FF15"),
                    &d(image.wrapping_add(self.open)),
                    &h("A3"),
                    &d(image.wrapping_add(self.session)),
                    &h("3BC3 7405"),
                    &self.call(image, image.wrapping_add(self.setup)),
                ]),
                "the session's opening",
            ),
            // mov eax, [session]
            (
                self.setup,
                cat(&[&h("A1"), &d(image.wrapping_add(self.session))]),
                "the session setup",
            ),
            (
                self.get_module,
                d(self.get_module_name).to_vec(),
                "the import of GetModuleHandleA",
            ),
            (
                self.get_module_name.wrapping_add(2),
                b"GetModuleHandleA\0".to_vec(),
                "the name of GetModuleHandleA",
            ),
            (
                self.get_proc,
                d(self.get_proc_name).to_vec(),
                "the import of GetProcAddress",
            ),
            (
                self.get_proc_name.wrapping_add(2),
                b"GetProcAddress\0".to_vec(),
                "the name of GetProcAddress",
            ),
        ];
        for (at, expected, what) in checks {
            let Some(found) = game.read(image.wrapping_add(at), expected.len()) else {
                return Err("the game's memory could not be read".into());
            };
            if found != expected {
                return Err(format!("other values in {what}"));
            }
        }
        let page = game.allocate(Self::SIZE, false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        let code = self.code(image, page);
        if !game.write(page, &code) {
            return Err("the routine could not be written".into());
        }
        if game.read(page, code.len()).as_deref() != Some(code.as_slice()) {
            return Err("the routine reads back otherwise".into());
        }
        let site = image.wrapping_add(self.site);
        let call = self.call(image, page);
        if !game.write(site, &call) {
            return Err("the call could not be written".into());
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

    // a synthetic exe: the session's opening from 4000 (its call of the setup at 4015), the setup at 4100, the two imports at 4300 and 4304 with their names at 4400 and 4500; the rest is zero
    const SYNTHETIC: Decompression = Decompression {
        site: 4015,
        setup: 4100,
        session: 4200,
        open: 4204,
        get_module: 4300,
        get_module_name: 4400,
        get_proc: 4304,
        get_proc_name: 4500,
    };

    fn hex(bytes: &[u8]) -> String {
        bytes.iter().map(|b| format!("{b:02X}")).collect()
    }

    /// `game` with the places of `patch` as the known exe holds them while it is suspended.
    fn put(mut game: FakeGame, patch: &Decompression) -> FakeGame {
        let image = game.image;
        let mut at = |at: u32, bytes: &[u8]| {
            game.memory[at as usize..at as usize + bytes.len()].copy_from_slice(bytes)
        };
        at(
            patch.site - 15,
            &cat(&[
                &h("FF15"),
                &d(image + patch.open),
                &h("A3"),
                &d(image + patch.session),
                &h("3BC37405E8"),
                &d(patch.setup.wrapping_sub(patch.site + 5)),
            ]),
        );
        at(patch.setup, &cat(&[&h("A1"), &d(image + patch.session)]));
        at(patch.get_module, &d(patch.get_module_name));
        at(patch.get_module_name + 2, b"GetModuleHandleA\0");
        at(patch.get_proc, &d(patch.get_proc_name));
        at(patch.get_proc_name + 2, b"GetProcAddress\0");
        game
    }

    fn game(image: u32) -> FakeGame {
        put(FakeGame::new(image, vec![0; 8192]), &SYNTHETIC)
    }

    #[test]
    fn on_the_expected_bytes_the_call_of_the_setup_points_at_the_routine() {
        // the page above the image, and the page below the image
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            assert_eq!(Ok(()), SYNTHETIC.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + 4015],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(
                SYNTHETIC.code(image, PAGE),
                game.at(PAGE, Decompression::SIZE)
            );
            assert_eq!(Decompression::SIZE, game.allocated);
            let call = game.at(image + 4015, 5);
            assert_eq!(0xE8, call[0]);
            assert_eq!(
                PAGE,
                (image + 4020).wrapping_add(u32::from_le_bytes(call[1..5].try_into().unwrap()))
            );
        }
    }

    #[test]
    fn any_other_value_at_a_checked_place_writes_nothing() {
        for (at, why) in [
            (4000, "other values in the session's opening"), // the call of WinHttpOpen
            (4006, "other values in the session's opening"), // the store of the session handle
            (4019, "other values in the session's opening"), // the call of the setup
            (4103, "other values in the session setup"),
            (4301, "other values in the import of GetModuleHandleA"),
            (4410, "other values in the name of GetModuleHandleA"),
            (4306, "other values in the import of GetProcAddress"),
            (4515, "other values in the name of GetProcAddress"), // its ending zero
        ] {
            let mut game = game(IMAGE);
            game.memory[at] = game.memory[at].wrapping_add(1);
            assert_eq!(Err(why.to_string()), SYNTHETIC.apply(&mut game));
            assert!(game.writes.is_empty());
            assert_eq!(0, game.allocated);
        }
    }

    #[test]
    fn an_unreadable_game_no_memory_or_a_failed_write_is_reported_and_the_call_keeps_its_bytes() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut routine_lost = game(IMAGE);
        routine_lost.lost = Some(0);
        let mut no_call = game(IMAGE);
        no_call.writes_allowed = 1;
        let mut call_lost = game(IMAGE);
        call_lost.lost = Some(1);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            SYNTHETIC.apply(&mut FakeGame::new(0, vec![0; 8192]))
        );
        for (mut game, why) in [
            (
                FakeGame::new(IMAGE, vec![0; 4010]),
                "the game's memory could not be read",
            ),
            (no_page, "no memory could be allocated in the game"),
            (no_routine, "the routine could not be written"),
            (routine_lost, "the routine reads back otherwise"),
            (no_call, "the call could not be written"),
            (call_lost, "the call reads back otherwise"),
        ] {
            let call = game.read(IMAGE + 4015, 5);
            assert_eq!(Err(why.to_string()), SYNTHETIC.apply(&mut game));
            assert_eq!(call, game.read(IMAGE + 4015, 5));
        }
    }

    #[test]
    fn the_routine_finds_win_http_set_option_sets_the_option_and_jumps_to_the_setup_at_any_base() {
        // push "winhttp.dll"; call [GetModuleHandleA]; test; jz; push "WinHttpSetOption"; push eax; call [GetProcAddress]; test; jz; push 4; push &flags; push 118; push [session]; call eax; jmp setup; filler; 3; the two names
        assert_eq!(
            concat!(
                "683C000004FF1538A1D50085C07421684800000450FF1544A1D50085C074116A0468380000046A76FF35F0E31801FFD0E9FB47ABFCCCCCCC",
                "0300000077696E687474702E646C6C0057696E487474705365744F7074696F6E00"
            ),
            hex(&Decompression::KNOWN.code(4194304, 67108864))
        );
        assert_eq!(Decompression::SIZE, Decompression::KNOWN.code(0, 0).len());
    }

    #[test]
    fn the_routine_decodes_to_valid_instructions_up_to_its_filler() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864)] {
            let code = Decompression::KNOWN.code(image, page);
            let routine = &code[..53];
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
