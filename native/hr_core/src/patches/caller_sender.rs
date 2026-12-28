use crate::game::{Game, Outcome, check_all, d, h, rel};

/// In a multiplayer game a player who switches an electronic caller on or off tells every other game, and the host passes it on. The handler looks the sender up among its players and reads through the
/// answer without asking whether there is a player, so a message from a sender this game does not have closes it, and the same message closes the games of the others. The read of the player and of
/// his character is pointed at a routine that leaves through the handler's own exit when the lookup gave no player (the message is ignored and counts as handled, like the other messages of an unknown
/// player), and else does what the two instructions did and goes on. The routine changes no register the two instructions did not, and the flags are not read before they are set again.
/// Every value is checked before anything is written; on any other value nothing is written.
/// Every player needs it: the host passes the message on, so a patched host protects only its own game.
#[derive(Debug, Clone, Copy)]
pub struct CallerSender {
    /// The offset of the eight bytes: the read of the player from the lookup's answer and of his character.
    pub site: u32,
    /// The offset where they end.
    pub back: u32,
    /// The offset of the handler's exit, which answers with the "handled" value it was entered with.
    pub exit: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl CallerSender {
    pub const KNOWN: Self = Self {
        site: 1346334,
        back: 1346342,
        exit: 1347657,
        checks: &[
            // the start of the switch over the kinds of message: "handled" is set to yes before it
            (
                1345038,
                "C6 44 24 1B 01 83 F8 16 0F 87 28 0A 00 00 FF 24 85 @1347704",
            ),
            // the switch's entry of the caller's kind
            (1347740, "@1346306"),
            // the caller's case: its log line, the sender's lookup, the site and the loads after it
            (
                1346306,
                "68 @10837412 E8 64 A3 49 00 83 C4 04 E8 EC 50 F3 FF 8B 7D 04 8B D0 E8 E2 B3 1E 00 8B 00 8B 80 F4 15 00 00 8B 4D 14 8B 55 10 89 4C 24 20",
            ),
            // the handler's exit
            (
                1347657,
                "8A 44 24 1B 8B 8C 24 DC 02 00 00 64 89 0D 00 00 00 00 59 5F 5E 5D 5B 8B 8C 24 C0 02 00 00 33 CC E8 EB 0D 6C 00 81 C4 D4 02 00 00 C2 0C 00",
            ),
            // the lookup of a player by his number: an unknown one gives a pointer to an empty entry, whose first word is null
            (
                3358464,
                "8B 42 5C 2B 42 58 55 C1 F8 03 33 C9 56 85 C0 74 17 8B 72 58 8B D6 8B 2A 39 BD 00 1A 00 00 74 41 41 83 C2 08 3B C8 72 EE F6 05 @16316444 01 75 28 83 0D @16316444 01 68 @9758912 C7 05 @16316436 00 00 00 00 C7 05 @16316440 00 00 00 00 E8 78 63 4D 00 83 C4 04 5E B8 @16316436 5D C3 8D 04 CE 5E 5D C3",
            ),
        ],
    };

    /// The size of the routine.
    pub const SIZE: usize = 21;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        // the player from the lookup's answer; none: the handler's exit
        let mut c = h("8B00 85C0 0F84");
        c.extend(rel(page.wrapping_add(4), 6, image.wrapping_add(self.exit)));
        // else the character, as before, and on
        c.extend(h("8B80F4150000 E9"));
        c.extend(rel(page.wrapping_add(16), 5, image.wrapping_add(self.back)));
        c
    }

    /// Checks every place, then writes the routine and points the site at it; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let page = game.allocate(Self::SIZE, false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(page, &self.code(image, page)) {
            return Err("the routine could not be written".into());
        }
        // after the routine, in one write: jmp to it, and nops over the rest of the second instruction
        let site = image.wrapping_add(self.site);
        let mut jump = vec![0xE9];
        jump.extend(d(page.wrapping_sub(site.wrapping_add(5))));
        jump.extend(h("909090"));
        if game.write(site, &jump) {
            Ok(())
        } else {
            Err("the jump to the routine could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;
    use iced_x86::{Decoder, DecoderOptions, Mnemonic};

    const KNOWN: CallerSender = CallerSender::KNOWN;

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    fn u32_at(b: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 3_600_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_routine_is_the_expected_bytes_at_any_base_with_the_page_above_or_below() {
        for (image, page) in [
            (4194304, 536870912),
            (134217728, 536870912),
            (4194304, 65536),
            (134217728, 83886080),
        ] {
            let exit = hex(&d((image + KNOWN.exit).wrapping_sub(page + 10)));
            let back = hex(&d((image + KNOWN.back).wrapping_sub(page + 21)));
            let code = KNOWN.code(image, page);
            assert_eq!(CallerSender::SIZE, code.len());
            assert_eq!(
                format!("8B0085C00F84{exit}8B80F4150000E9{back}"),
                hex(&code)
            );
        }
    }

    #[test]
    fn an_unknown_sender_leaves_through_the_exit_and_a_known_one_goes_back_after_the_site() {
        let code = KNOWN.code(IMAGE, PAGE);
        let mut decoder = Decoder::with_ip(32, &code, u64::from(PAGE), DecoderOptions::NONE);
        let got: Vec<_> =
            std::iter::from_fn(|| decoder.can_decode().then(|| decoder.decode())).collect();
        assert_eq!(
            vec![
                Mnemonic::Mov,
                Mnemonic::Test,
                Mnemonic::Je,
                Mnemonic::Mov,
                Mnemonic::Jmp
            ],
            got.iter().map(|i| i.mnemonic()).collect::<Vec<_>>()
        );
        assert_eq!(IMAGE + KNOWN.exit, got[2].near_branch32());
        assert_eq!(IMAGE + KNOWN.back, got[4].near_branch32());
    }

    #[test]
    fn the_real_offsets_are_where_the_checked_bytes_show_them() {
        let (at, case) = (KNOWN.checks[2].0, expect(KNOWN.checks[2].1, IMAGE));
        let site = (KNOWN.site - at) as usize;
        // the routine's two instructions are the site's own, in their order
        let code = KNOWN.code(IMAGE, PAGE);
        assert_eq!(case[site..site + 2], code[..2]);
        assert_eq!(case[site + 2..site + 8], code[10..16]);
        assert_eq!(KNOWN.back, KNOWN.site + 8);
        // the call before the site is the lookup the last check holds
        assert_eq!(0xE8, case[site - 5]);
        assert_eq!(
            KNOWN.checks[4].0,
            KNOWN.site.wrapping_add(u32_at(&case, site - 4))
        );
        // the exit is the fourth check's, and the case is the switch table's entry
        assert_eq!(KNOWN.exit, KNOWN.checks[3].0);
        assert_eq!(IMAGE + at, u32_at(&expect(KNOWN.checks[1].1, IMAGE), 0));
    }

    #[test]
    fn on_the_expected_bytes_the_routine_is_written_first_and_then_the_eight_site_bytes() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + KNOWN.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(CallerSender::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(KNOWN.code(image, PAGE), game.writes[0].1);
            let jump = &game.writes[1].1;
            assert_eq!(8, jump.len());
            assert_eq!(0xE9, jump[0]);
            assert_eq!(PAGE, (image + KNOWN.site + 5).wrapping_add(u32_at(jump, 1)));
            assert_eq!([0x90, 0x90, 0x90], jump[5..]);
            let site = KNOWN.site as usize;
            for (i, b) in before.iter().enumerate() {
                if i < site || i >= site + 8 {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn every_byte_written_is_the_literal_one_with_the_page_above_or_below_the_image() {
        let le = |v: u32| v.to_le_bytes().map(|b| format!("{b:02X}")).concat();
        for image in [4_194_304u32, 134_217_728] {
            let mut game = game(image);
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            let routine = format!(
                "8B0085C00F84{}8B80F4150000E9{}",
                le((image + 1_347_657).wrapping_sub(PAGE + 10)),
                le((image + 1_346_342).wrapping_sub(PAGE + 21))
            );
            let site = format!("E9{}909090", le(PAGE.wrapping_sub(image + 1_346_334 + 5)));
            assert_eq!(
                vec![(PAGE, h(&routine)), (image + 1_346_334, h(&site))],
                game.writes
            );
        }
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing() {
        let mut game = game(IMAGE);
        for (n, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for i in *at as usize..*at as usize + expect(expected, IMAGE).len() {
                game.memory[i] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    KNOWN.apply(&mut game)
                );
                game.memory[i] ^= 1;
            }
        }
        assert!(game.writes.is_empty());
        assert_eq!(0, game.allocated);
    }

    #[test]
    fn an_unreadable_image_and_an_unknown_one_write_nothing() {
        let mut short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".into()),
            KNOWN.apply(&mut short)
        );
        let mut unknown = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            KNOWN.apply(&mut unknown)
        );
        assert!(short.writes.is_empty() && unknown.writes.is_empty());
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_site_keeps_its_bytes() {
        let site = (KNOWN.site) as usize;
        let was = game(IMAGE).memory[site..site + 8].to_vec();
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_jump = game(IMAGE);
        no_jump.writes_allowed = 1;
        for (mut game, why) in [
            (no_page, "no memory could be allocated in the game"),
            (no_routine, "the routine could not be written"),
            (no_jump, "the jump to the routine could not be written"),
        ] {
            assert_eq!(Err(why.to_string()), KNOWN.apply(&mut game));
            assert_eq!(was, game.memory[site..site + 8]);
        }
    }
}
