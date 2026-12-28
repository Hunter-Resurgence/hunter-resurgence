use crate::game::{Game, Outcome, check_all, d, h, rel};

/// Canada goose flocks on Hirschfelden came rarely: one every 40 to 70 seconds, each heading for a player with a chance of 0.125 for every player, holding 2 to 13 birds.
/// With the fix a new flock comes every 20 to 40 seconds, the chance is 0.375 and the smallest flock has 6 birds (the largest stays 13).
/// The game reads these numbers from its own data when a hunt loads. The call that reads them is pointed at a routine in a page of the game's memory, which reads them as the game does and then changes them only when the reserve is Hirschfelden, the one kind of flock is the Canada goose and all of the game's numbers are the ones above. Any other reserve, kind or number is left as the game read it.
/// Only the game that hosts (or a single player's) makes flocks, so on a guest the numbers are not used. For the chance, players standing close together count as one.
/// A flock takes its birds from the free geese, males and females apart: once one sex runs short a flock is smaller than the smallest set here, and late in a long hunt with many geese shot there can be fewer than without the fix.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
pub struct GooseFlocks {
    /// The game's call that reads the reserve's waterfowl settings.
    pub site: u32,
    /// The function it calls.
    pub settings: u32,
    /// The game's function that gives a kind's name.
    pub name: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl GooseFlocks {
    pub const KNOWN: GooseFlocks = GooseFlocks {
        site: 1403608,
        settings: 2770240,
        name: 512912,
        checks: &[
            // the call and the loading of its two arguments
            (
                1403592,
                "E8 43 80 F2 FF 8B 40 1C 50 E8 5A 8A F2 FF 8B C8 E8 63 DA 14 00 E8 2E 80 F2 FF",
            ),
            // the function takes the reserve from its argument and the settings' owner from ecx, and gives both back its registers
            (2770299, "8B 9C 24 8C 04 00 00 8B F9"),
            (
                2775613,
                "59 5F 5E 5D 5B 8B 8C 24 60 04 00 00 33 CC E8 09 44 56 00 81 C4 74 04 00 00 C2 04 00",
            ),
            // where it puts the smallest and largest flock, the chance, the two ends of the interval and the list of kinds
            (2772418, "89 83 E8 1C 00 00"),
            (2772520, "89 83 EC 1C 00 00"),
            (2773001, "F3 0F 11 83 08 1D 00 00"),
            (2773689, "F3 0F 11 82 00 1D 00 00"),
            (2773743, "F3 0F 11 80 04 1D 00 00"),
            (2774507, "01 88 E4 11 00 00 8D B8 D4 11 00 00"),
            // where the size of a new flock is rolled from the smallest and largest
            (2792815, "8B 83 EC 1C 00 00 8B 9B E8 1C 00 00 8D 48 FF"),
            // the function that gives a kind's name
            (
                512912,
                "8B 08 B8 1F 85 EB 51 F7 E9 C1 FA 05 8B C2 C1 E8 1F 03 C2 8B D0 6B D2 64 2B CA 8D 14 CD 00 00 00 00 2B D1 8B 0D @16311948 8B 49 04 8B 04 81 83 7C 90 14 10 8D 04 90 72 02 8B 00 C3",
            ),
        ],
    };

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 217;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = Vec::with_capacity(Self::SIZE);
        // keep the settings' owner in esi and read the settings as the game does (the call takes the reserve off)
        c.extend(h("56 8BF1 FF742408 E8"));
        c.extend(rel(
            page.wrapping_add(7),
            5,
            image.wrapping_add(self.settings),
        ));
        // only reserve 4 (Hirschfelden), else to the end. The game counts reserves one lower than the website: its 5 is the game's 4
        c.extend(h("837C240804 0F85BE000000"));
        // only the game's own numbers: interval 40 and 70 s, chance 0.125, flock 2 and 14
        c.extend(h("81BE001D000000002042 0F85AE000000"));
        c.extend(h("81BE041D000000008C42 0F859E000000"));
        c.extend(h("81BE081D00000000003E 0F858E000000"));
        c.extend(h("83BEE81C000002 0F8581000000"));
        c.extend(h("83BEEC1C00000E 0F8574000000"));
        // only one kind of flock, and its name, as the game gives it, is "canada_goose"
        c.extend(h("8B86D4110000 8B96D8110000 2BD0 83FA1C 0F855D000000 E8"));
        c.extend(rel(
            page.wrapping_add(120),
            5,
            image.wrapping_add(self.name),
        ));
        c.extend(h("813863616E61 0F854C000000"));
        c.extend(h("81780464615F67 0F853F000000"));
        c.extend(h("8178086F6F7365 0F8532000000"));
        c.extend(h("80780C00 0F8528000000"));
        // interval 20 and 40 s, chance 0.375, smallest flock 6
        c.extend(h("C786001D00000000A041 C786041D000000002042"));
        c.extend(h("C786081D00000000C03E C786E81C000006000000"));
        // the end: return and take the game's argument off
        c.extend(h("5E C20400"));
        c
    }

    /// Checks every place, then writes the routine and points the call at it; nothing is written unless every check passed.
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
        let site = image.wrapping_add(self.site);
        let mut call = vec![0xE8];
        call.extend(d(page.wrapping_sub(site.wrapping_add(5))));
        if !game.write(site, &call) {
            return Err("the call to the routine could not be written".into());
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;
    use iced_x86::{Mnemonic, Register};

    const KNOWN: GooseFlocks = GooseFlocks::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 2_900_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    fn decode(code: &[u8], at: u32) -> Vec<iced_x86::Instruction> {
        let mut decoder =
            iced_x86::Decoder::with_ip(32, code, at as u64, iced_x86::DecoderOptions::NONE);
        let mut out = Vec::new();
        while decoder.can_decode() {
            let i = decoder.decode();
            assert!(!i.is_invalid());
            out.push(i);
        }
        out
    }

    #[test]
    fn the_routine_is_the_expected_bytes_and_calls_the_games_two_functions_at_any_base() {
        // the page below and above the image
        for (image, page) in [
            (IMAGE, PAGE),
            (134_217_728, PAGE),
            (IMAGE, 268_435_456),
            (268_435_456, 1_048_576),
        ] {
            let mut want = h(concat!(
                "568BF1FF742408E800000000837C2408040F85BE00000081BE001D0000000020420F85AE000000",
                "81BE041D000000008C420F859E00000081BE081D00000000003E0F858E00000083BEE81C000002",
                "0F858100000083BEEC1C00000E0F85740000008B86D41100008B96D81100002BD083FA1C0F855D",
                "000000E800000000813863616E610F854C00000081780464615F670F853F0000008178086F6F73",
                "650F853200000080780C000F8528000000C786001D00000000A041C786041D000000002042C786",
                "081D00000000C03EC786E81C0000060000005EC20400",
            ));
            // each call's field: from the instruction after it to the function
            want[8..12].copy_from_slice(
                &(image + KNOWN.settings)
                    .wrapping_sub(page + 12)
                    .to_le_bytes(),
            );
            want[121..125]
                .copy_from_slice(&(image + KNOWN.name).wrapping_sub(page + 125).to_le_bytes());
            assert_eq!(GooseFlocks::SIZE, want.len());
            assert_eq!(want, KNOWN.code(image, page));
        }
    }

    #[test]
    fn every_test_that_fails_leaves_to_the_end_and_nothing_before_the_last_one_writes() {
        let code = KNOWN.code(IMAGE, PAGE);
        let out = PAGE + GooseFlocks::SIZE as u32 - 4;
        let instructions = decode(&code, PAGE);
        let jumps: Vec<usize> = instructions
            .iter()
            .enumerate()
            .filter(|(_, i)| i.mnemonic() == Mnemonic::Jne)
            .map(|(n, i)| {
                assert_eq!(out, i.near_branch32());
                n
            })
            .collect();
        // reserve, the five numbers, one kind, four pieces of its name
        assert_eq!(11, jumps.len());
        let written: Vec<usize> = instructions
            .iter()
            .enumerate()
            .filter(|(_, i)| i.mnemonic() == Mnemonic::Mov && i.memory_base() == Register::ESI)
            .filter(|(_, i)| i.op0_kind() == iced_x86::OpKind::Memory)
            .map(|(n, _)| n)
            .collect();
        assert_eq!(4, written.len());
        assert!(written[0] > jumps[10]);
    }

    #[test]
    fn the_numbers_tested_are_the_games_and_the_numbers_written_are_the_wanted_ones() {
        let instructions = decode(&KNOWN.code(IMAGE, PAGE), PAGE);
        let of = |mnemonic| {
            instructions
                .iter()
                .filter(|i| i.mnemonic() == mnemonic && i.memory_base() == Register::ESI)
                .filter(|i| i.op0_kind() == iced_x86::OpKind::Memory)
                .map(|i| (i.memory_displacement32(), i.immediate(1) as u32))
                .collect::<Vec<_>>()
        };
        let f = f32::to_bits;
        // the interval's two ends, the chance for each player, the smallest and largest flock
        assert_eq!(
            vec![
                (7424, f(40.0)),
                (7428, f(70.0)),
                (7432, f(0.125)),
                (7400, 2),
                (7404, 14),
            ],
            of(Mnemonic::Cmp)
        );
        assert_eq!(
            vec![
                (7424, f(20.0)),
                (7428, f(40.0)),
                (7432, f(0.375)),
                (7400, 6)
            ],
            of(Mnemonic::Mov)
        );
    }

    #[test]
    fn the_replaced_call_is_the_games_call_of_the_function_the_routine_calls() {
        let (at, expected) = KNOWN.checks[0];
        let bytes = h(expected);
        let at = (KNOWN.site - at) as usize;
        assert_eq!(0xE8, bytes[at]);
        let to = u32::from_le_bytes(bytes[at + 1..at + 5].try_into().unwrap());
        assert_eq!(KNOWN.settings, (KNOWN.site + 5).wrapping_add(to));
    }

    #[test]
    fn the_name_function_the_routine_calls_is_the_checked_one() {
        assert_eq!(KNOWN.name, KNOWN.checks[KNOWN.checks.len() - 1].0);
    }

    #[test]
    fn the_page_is_written_first_and_then_the_call() {
        for image in [IMAGE, 134_217_728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + KNOWN.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(GooseFlocks::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(KNOWN.code(image, PAGE), game.writes[0].1);
            let call = decode(&game.writes[1].1, image + KNOWN.site);
            assert_eq!(1, call.len());
            assert_eq!(Mnemonic::Call, call[0].mnemonic());
            assert_eq!(PAGE, call[0].near_branch32());
            let site = KNOWN.site as usize..KNOWN.site as usize + 5;
            for (i, b) in before.iter().enumerate() {
                if !site.contains(&i) {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for n in 1..=KNOWN.checks.len() {
            let (at, expected) = KNOWN.checks[n - 1];
            for i in 0..expect(expected, IMAGE).len() {
                let mut game = game(IMAGE);
                let i = at as usize + i;
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        assert_eq!(
            Err("no memory could be allocated in the game".into()),
            KNOWN.apply(&mut no_page)
        );
        assert!(no_page.writes.is_empty());
        for (allowed, why) in [
            (0, "the routine could not be written"),
            (1, "the call to the routine could not be written"),
        ] {
            let mut game = game(IMAGE);
            game.writes_allowed = allowed;
            assert_eq!(Err(why.to_string()), KNOWN.apply(&mut game));
            assert_eq!(h("E8 63 DA 14 00"), game.at(IMAGE + KNOWN.site, 5));
        }
    }
}
