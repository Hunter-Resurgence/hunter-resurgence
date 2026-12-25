use crate::game::{Game, Outcome, check_all, d, h, rel};

/// A dead animal falls and lies by a physics body, and the game makes a fixed number of them for each body file when a reserve loads: 12 for the birds here, one of them kept for the
/// player's aim. All dead ducks of a reserve share one file, so at the 12th dead duck another one loses its body and stays where it is in a stiff pose, in the air too.
/// The dead Canada geese share one file too; a dead snow or magpie goose keeps its own size and uses the file of that size, three of each. The call that makes a file's bodies is pointed
/// at a routine which turns 12 into 48 for these eight files, then makes them as before.
/// Every other file, and any other number, is left alone. Every value is checked before anything is written.
/// The game that runs a bird, usually the host's, says where it is and sends no pose for a bird without a body: with an unpatched host dead ducks hang in the air on a patched guest's screen too.
/// While all usable bodies of a set (11 in the unpatched game, 47 with the fix) are held by birds still falling, the next bird gets none.
#[derive(Debug, Clone, Copy)]
pub struct DeadBirds {
    /// Offset of the call that makes a file's bodies.
    pub site: u32,
    /// Offset of the function it calls, which takes the file's id and the number of bodies as its first two stack arguments.
    pub create: u32,
    /// The ids of the files: ducks, Canada goose, the three sizes each of snow goose and magpie goose (the rare largest sizes too: they have the same 12 places).
    pub files: [u32; 8],
    pub checks: &'static [(u32, &'static str)],
}

impl DeadBirds {
    pub const KNOWN: Self = Self {
        site: 3356476,
        create: 4977936,
        files: [
            0x9CEA_3B30,
            0x8EC5_0AC6,
            0xCDEC_AF4E,
            0x214F_29BB,
            0x911F_7782,
            0x9A53_A905,
            0xF841_5523,
            0xCD7E_EAC0,
        ],
        checks: &[
            // the reserve's load: the arguments of the call (the id and the number of bodies on top of the stack), the call (the site) and the test of its answer
            (
                3356433,
                "8B4C2460 8B542428 8B742438 83EC08 8BC4 89642420 53 51 8B4C2424 52 55 C70000000000 56 C7400400000000 E8CFBD1800 84C0",
            ),
            // the function: its start, up to where it takes the two arguments
            (
                4977936,
                "6AFF68 @8960488 64A100000000 50 83EC18 53 55 56 57 A1 @12825424 33C4 50 8D44242C 64A300000000 8B6C2440 8B5C243C 53 51 55 C744244000000000",
            ),
            // and where it hands the number of bodies (ecx) and the id to the pool
            (
                4978064,
                "8B54244C 8B442448 8B4C2444 52 50 51 8D54242C 52 53 81C7A0000000 57 8BCD C644244C02 E878DE0100",
            ),
        ],
    };

    /// The bodies the game makes for a file of these birds, and what the routine asks for instead.
    pub const SHIPPED: u8 = 12;
    /// 48 was the maintainer's choice. A reserve has one of the four bird groups, so at most 36 more bodies for ducks or Canada geese and 108 for snow or magpie geese (a scenario makes all eight sets, up to 288 more).
    /// The price is upload: about 2.2 kB/s to each player nearby for each lying duck or Canada goose, about 100 kB/s with 47 lying; a snow goose is nearly half as much again (calculated).
    pub const RAISED: u32 = 48;
    pub const SIZE: usize = 100;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = Vec::with_capacity(Self::SIZE);
        // the id is above the return address; each file but the last goes on to the number's test when it matches (a test is 10 bytes), the last skips it when it does not
        for (i, file) in self.files.iter().enumerate() {
            c.extend(h("817C2404"));
            c.extend(d(*file));
            match self.files.len() - 1 - i {
                0 => c.extend(h("750F")),
                left => c.extend([0x74, (left * 10) as u8]),
            }
        }
        // the shipped number becomes the raised one, in the argument itself
        c.extend(h("837C2408"));
        c.push(Self::SHIPPED);
        c.extend(h("7508 C7442408"));
        c.extend(d(Self::RAISED));
        // on to the function, which returns to the reserve's load
        c.push(0xE9);
        let next = page.wrapping_add(c.len() as u32 + 4);
        c.extend(d(image.wrapping_add(self.create).wrapping_sub(next)));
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
        let mut call = h("E8");
        call.extend(rel(site, 5, page));
        if game.write(site, &call) {
            Ok(())
        } else {
            Err("the call to the routine could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;
    use crate::patches::log_lock::tests::decodes;

    const KNOWN: DeadBirds = DeadBirds::KNOWN;
    const IMAGE_SIZE: usize = 4_978_200;
    const HIGH: u32 = 0x0800_0000;

    // an image built from the real checks (the exe's size is past the last one)
    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0u8; IMAGE_SIZE];
        for (at, expected) in KNOWN.checks {
            let bytes = expect(expected, image);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(image, memory)
    }

    fn u32_at(bytes: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(bytes[at..at + 4].try_into().unwrap())
    }

    #[test]
    fn the_routine_is_the_files_the_number_and_the_jump() {
        // page above the image and below it; the jump's distance worked out from the two addresses alone
        for (image, page, jump) in [(IMAGE, PAGE, "ACF48BFC"), (HIGH, 0x0020_0000, "ACF42B08")] {
            let expected = [
                "817C2404303BEA9C7446",
                "817C2404C60AC58E743C",
                "817C24044EAFECCD7432",
                "817C2404BB294F217428",
                "817C240482771F91741E",
                "817C240405A9539A7414",
                "817C2404235541F8740A",
                "817C2404C0EA7ECD750F",
                "837C24080C7508",
                "C744240830000000",
                "E9",
                jump,
            ]
            .concat();
            assert_eq!(h(&expected), KNOWN.code(image, page));
        }
    }

    // what the routine leaves in the number argument, following its own jumps
    fn run(code: &[u8], file: u32, amount: u32) -> u32 {
        let mut amount = amount;
        let (mut at, mut equal) = (0, false);
        loop {
            match code[at] {
                0x81 => {
                    equal = file == u32_at(code, at + 4);
                    at += 8;
                }
                0x83 => {
                    equal = amount == u32::from(code[at + 4]);
                    at += 5;
                }
                0x74 => at += 2 + if equal { usize::from(code[at + 1]) } else { 0 },
                0x75 => at += 2 + if equal { 0 } else { usize::from(code[at + 1]) },
                0xC7 => {
                    amount = u32_at(code, at + 4);
                    at += 8;
                }
                0xE9 => return amount,
                other => panic!("unexpected {other:02X} at {at}"),
            }
        }
    }

    #[test]
    fn only_the_shipped_number_of_these_bird_files_is_raised() {
        let code = KNOWN.code(IMAGE, PAGE);
        for file in KNOWN.files {
            assert_eq!(48, run(&code, file, 12));
            // a number a content package changed stays
            for other in [0, 8, 13, 48, 100] {
                assert_eq!(other, run(&code, file, other));
            }
        }
        // other sizes of the same birds, a pheasant and a rabbit
        for file in [
            0x86D2_0F4C,
            0x2627_C04F,
            0x8D31_C602,
            0x2CF1_F02A,
            0x2513_4092,
            0x1CC6_23A5,
        ] {
            assert_eq!(12, run(&code, file, 12));
        }
    }

    #[test]
    fn the_routine_decodes_as_whole_instructions() {
        for (image, page) in [(IMAGE, PAGE), (HIGH, 0x0020_0000)] {
            decodes(&KNOWN.code(image, page), page);
        }
    }

    #[test]
    fn the_call_the_routine_replaces_goes_to_the_function_it_jumps_to() {
        let (at, expected) = KNOWN.checks[0];
        let bytes = expect(expected, IMAGE);
        let site = (KNOWN.site - at) as usize;
        assert_eq!(0xE8, bytes[site]);
        assert_eq!(
            KNOWN.create,
            (KNOWN.site + 5).wrapping_add(u32_at(&bytes, site + 1))
        );
        // the function's start is the second check
        assert_eq!(KNOWN.create, KNOWN.checks[1].0);
    }

    #[test]
    fn on_the_expected_bytes_the_call_points_at_the_routine() {
        for (image, page) in [(IMAGE, PAGE), (HIGH, PAGE), (HIGH, 0x0020_0000)] {
            let mut game = game(image);
            game.page_at = page;
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            let site = image + KNOWN.site;
            assert_eq!(
                [page, site],
                *game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(KNOWN.code(image, page), game.writes[0].1);
            assert_eq!(DeadBirds::SIZE, game.allocated);
            assert_eq!(DeadBirds::SIZE, game.writes[0].1.len());
            assert!(!game.last_writable);
            let call = game.writes[1].1.clone();
            assert_eq!((5, 0xE8), (call.len(), call[0]));
            assert_eq!(page, (site + 5).wrapping_add(u32_at(&call, 1)));
            // the routine's jump lands on the function
            let code = &game.writes[0].1;
            assert_eq!(
                image + KNOWN.create,
                (page + 100).wrapping_add(u32_at(code, 96))
            );
            // nothing else in the image changed
            let mut after = game.memory.clone();
            let site = KNOWN.site as usize;
            after[site..site + 5].copy_from_slice(&before[site..site + 5]);
            assert_eq!(before, after);
        }
    }

    #[test]
    fn any_other_byte_in_the_checks_writes_nothing() {
        let mut game = game(IMAGE);
        for (i, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for byte in 0..expect(expected, IMAGE).len() {
                let place = *at as usize + byte;
                game.memory[place] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", i + 1)),
                    KNOWN.apply(&mut game),
                    "byte {byte}"
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
                game.memory[place] ^= 1;
            }
        }
    }

    #[test]
    fn an_unknown_image_no_memory_or_a_failed_write_is_reported_and_the_call_keeps_its_bytes() {
        let mut unknown = game(IMAGE);
        unknown.image = 0;
        assert_eq!(
            Err("the game's memory could not be read".into()),
            KNOWN.apply(&mut unknown)
        );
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
            let call = game.at(IMAGE + KNOWN.site, 5);
            assert_eq!(Err(why.into()), KNOWN.apply(&mut game));
            assert_eq!(allowed, game.writes.len());
            assert_eq!(call, game.at(IMAGE + KNOWN.site, 5));
        }
    }
}
