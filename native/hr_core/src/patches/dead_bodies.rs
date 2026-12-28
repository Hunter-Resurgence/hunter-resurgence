use crate::game::{Game, Outcome, check_all, d, h, rel};

/// A dead animal falls and lies by a physics body, and the game makes a fixed number of them for each body file when a reserve loads: 8 or 12, one of them kept for the player's aim.
/// At the last free one another dead animal of that file loses its body and stays where it is in a stiff pose, in the air too. The call that makes a file's bodies is pointed at a
/// routine which changes the number, then makes them as before: 48 for the files of dead wild ducks, geese and ptarmigan, 24 for every other animal, and the people's file as it is.
/// A number other than 8 or 12 is left alone. Every value is checked before anything is written.
///
/// Why these numbers: ducks, geese and ptarmigan are shot in flocks, so their files need the most. A body adds no upload until a dead animal lies on it, but its memory is taken when the
/// reserve loads (on the reserve with the most files about 75 to 79 MB more right after loading and 40 MB after 20 minutes, about 140 MB more in a tutorial, which makes every file).
///
/// The add-on mandarin duck gets 24, not 48: its files are not in the list.
/// The game that runs a dead animal, usually the host's, says where it is and sends no pose for one without a body: with an unpatched host dead animals stop in their stiff pose on a
/// patched guest's screen too.
/// While all usable bodies of a file (7 or 11 in the unpatched game, 23 or 47 with the fix) are held by animals still falling, the next one gets none.
#[derive(Debug, Clone, Copy)]
pub struct DeadBodies {
    /// Offset of the call that makes a file's bodies.
    pub site: u32,
    /// Offset of the function it calls, which takes the file's id and the number of bodies as its first two stack arguments.
    pub create: u32,
    /// The ids of the files that get 48: ducks, Canada goose, the three sizes each of snow goose and magpie goose (the rare largest sizes too: they have the same places), ptarmigan.
    pub many: [u32; 9],
    /// The id of the people's file, the only one that is no animal's.
    pub people: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl DeadBodies {
    pub const KNOWN: Self = Self {
        site: 3356476,
        create: 4977936,
        many: [
            0x9CEA_3B30,
            0x8EC5_0AC6,
            0xCDEC_AF4E,
            0x214F_29BB,
            0x911F_7782,
            0x9A53_A905,
            0xF841_5523,
            0xCD7E_EAC0,
            0x757C_1635,
        ],
        people: 0xA177_1382,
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

    /// The numbers the game ships, and what the routine asks for instead: `MANY` for the listed files (all ship 12), `OTHERS` for every other animal.
    pub const SHIPPED: [u8; 2] = [8, 12];
    /// 48 and 24 were the maintainer's choice. The price is upload, to each player nearby for each lying animal: about 2.2 kB/s for a duck or Canada goose, about 5 kB/s for the biggest
    /// animals (28 dead bison, one guest: the host sent 132 kB/s instead of 58).
    pub const MANY: u32 = 48;
    pub const OTHERS: u32 = 24;
    pub const SIZE: usize = 118;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        // where the listed files' part and the jump to the function start
        const TO_MANY: usize = 98;
        const ON: usize = 113;
        let [few, shipped] = Self::SHIPPED;
        let mut c = Vec::with_capacity(Self::SIZE);
        // the id is above the return address; eax is free, the function's start overwrites it
        c.extend(h("8B442404"));
        for file in self.many {
            c.push(0x3D);
            c.extend(d(file));
            c.extend([0x74, (TO_MANY - c.len() - 2) as u8]);
        }
        c.push(0x3D);
        c.extend(d(self.people));
        c.extend([0x74, (ON - c.len() - 2) as u8]);
        // every other file: either shipped number becomes `OTHERS`, in the argument itself
        c.extend(h("837C2408"));
        c.push(few);
        c.extend(h("7407 837C2408"));
        c.push(shipped);
        c.extend([0x75, (ON - c.len() - 2) as u8]);
        c.extend(h("C7442408"));
        c.extend(d(Self::OTHERS));
        c.extend([0xEB, (ON - c.len() - 2) as u8]);
        // a listed file: its shipped number becomes `MANY`
        c.extend(h("837C2408"));
        c.push(shipped);
        c.extend([0x75, (ON - c.len() - 2) as u8]);
        c.extend(h("C7442408"));
        c.extend(d(Self::MANY));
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

    const KNOWN: DeadBodies = DeadBodies::KNOWN;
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
    fn the_routine_is_the_lists_the_numbers_and_the_jump() {
        // page above the image and below it; the jump's distance worked out from the two addresses alone
        for (image, page, jump) in [(IMAGE, PAGE, "9AF48BFC"), (HIGH, 0x0020_0000, "9AF42B08")] {
            let expected = [
                "8B442404",
                "3D303BEA9C7457",
                "3DC60AC58E7450",
                "3D4EAFECCD7449",
                "3DBB294F217442",
                "3D82771F91743B",
                "3D05A9539A7434",
                "3D235541F8742D",
                "3DC0EA7ECD7426",
                "3D35167C75741F",
                "3D821377A17427",
                "837C2408087407",
                "837C24080C7519",
                "C744240818000000EB0F",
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
        let short =
            |at: usize, taken: bool| at + 2 + if taken { usize::from(code[at + 1]) } else { 0 };
        loop {
            match code[at] {
                0x8B => at += 4,
                0x3D => {
                    equal = file == u32_at(code, at + 1);
                    at += 5;
                }
                0x83 => {
                    equal = amount == u32::from(code[at + 4]);
                    at += 5;
                }
                0x74 => at = short(at, equal),
                0x75 => at = short(at, !equal),
                0xEB => at = short(at, true),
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
    fn listed_files_get_48_other_animals_24_and_people_and_changed_numbers_stay() {
        let code = KNOWN.code(IMAGE, PAGE);
        for file in KNOWN.many {
            assert_eq!(48, run(&code, file, 12));
        }
        // another size of a duck, a pheasant, a rabbit, a deer
        for file in [0x86D2_0F4C, 0x2513_4092, 0x1CC6_23A5, 0x1234_5678] {
            assert_eq!(24, run(&code, file, 8));
            assert_eq!(24, run(&code, file, 12));
        }
        assert_eq!(8, run(&code, KNOWN.people, 8));
        assert_eq!(12, run(&code, KNOWN.people, 12));
        // a number a content package changed stays
        for file in [KNOWN.many[0], 0x2513_4092] {
            for other in [0, 7, 13, 24, 48, 100] {
                assert_eq!(other, run(&code, file, other));
            }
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
            assert_eq!(DeadBodies::SIZE, game.allocated);
            assert_eq!(DeadBodies::SIZE, game.writes[0].1.len());
            assert!(!game.last_writable);
            let call = game.writes[1].1.clone();
            assert_eq!((5, 0xE8), (call.len(), call[0]));
            assert_eq!(page, (site + 5).wrapping_add(u32_at(&call, 1)));
            // the routine's jump lands on the function
            let code = &game.writes[0].1;
            assert_eq!(
                image + KNOWN.create,
                (page + 118).wrapping_add(u32_at(code, 114))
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
