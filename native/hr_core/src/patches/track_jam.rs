use crate::game::{Game, Outcome, check_all, d, h, rel};

/// The pool of ground marks has 600 places for the clue decals of all tracks near the player, and a track takes 1 to 8 of them. With a herd near a trail more than 600 are wanted, and the tracks took them from each other: they
/// flickered, showed another animal's print for a moment, and the HunterMate, which only takes a track that is drawn, often missed it (#2401). The lost track patch keeps those tracks, this one stops the taking: a track is drawn only
/// out to the distance up to which everything wanted fits in [`BUDGET`] places. Without the two patches only about 180 marks were drawn at a time.
/// The game tests a track's distance to the player against two constants, 25 m to draw it and 30 m to drop its marks. The load of the first is replaced by a jump to a routine and the second test's operand points at a number the
/// routine writes, both per track. The routine adds the track's marks to a count by distance (72 steps of 12.5 m², up to 30 m), one count for the tracks of wounded animals and of the animal the player follows, one for all others.
/// Each time the game's round over its tracks starts again, the places are handed out from the nearest step on, the first count first: the distance to drop is where a step no longer fits, the distance to draw is 90 % of it (squared),
/// and with room for all they stay 25 and 30 m. Clues without ground marks (droppings) always keep 25 and 30 m. No track is removed here: what is not drawn is the game's own "too far away" case.
/// The routine runs in the clue update only (one thread), touches its own page and reads the game's records; it changes no register the game uses but the one the replaced instruction loads.
/// Every value is checked before anything is written. The order of the writes keeps every first part harmless: the page, then the drop distance's address (the page holds the game's 30 m until the routine runs), then the jump.
/// On arriving in a crowd by vehicle or fast travel most tracks can blink for a few seconds (without `lost_track` many are deleted then). Above about 600 wanted marks the game's 64 red hints are all in use, so many drawn tracks have none.
#[derive(Debug, Clone, Copy)]
pub struct TrackJam {
    /// Offset of the 8 bytes that load the draw distance; they become a jump to the routine and filler.
    pub site: u32,
    /// Offset of the 4-byte address in the drop test after the draw test.
    pub drop_operand: u32,
    /// Offset of the game's code after the 8 bytes, where the routine jumps back.
    pub back: u32,
    /// Offset of the game's character manager pointer (its first player is the local one).
    pub characters: u32,
    pub checks: &'static [(u32, &'static str)],
}

/// The places the routine hands out, of the pool's 600.
/// Wounded and followed tracks keep the full 25 m only up to about a hundred such footprint tracks within 30 m; above that other animals' tracks are not drawn at all. Two exceptions to "with few tracks nothing changes" were accepted:
/// with 516 to 576 marks wanted within 25 m the outermost tracks (22 to 25 m) are drawn a little less often, and a lone track can be gone with a second one for a frame or two as that appears.
const BUDGET: u32 = 582;
/// The page: the routine's numbers, then the routine at this offset.
const CODE: u32 = 1024;
/// The page's offset of the drop distance of the track the routine ran for last.
const DROP: u32 = 24;

impl TrackJam {
    pub const KNOWN: Self = Self {
        site: 2674894,
        drop_operand: 2674929,
        back: 2674902,
        characters: 16311816,
        checks: &[
            // the clue update's next record: the index goes up and starts again at the count of records, the record is 164 bytes times the index into the manager's array, and an unused one is skipped
            (
                2674621,
                "8B 85 24 01 00 00 39 44 24 34 0F 8D 9F 02 00 00 B9 01 00 00 00 01 4C 24 34 01 8D 2C 01 00 00 39 85 2C 01 00 00 7C 06 89 9D 2C 01 00 00 8B B5 2C 01 00 00 69 F6 A4 00 00 00 03 B5 18 01 00 00 84 4E 08 0F 84 0B 02 00 00",
            ),
            // the squared distance of the record to the player, in square metres
            (
                2674780,
                "8B 44 24 44 F3 0F 11 4E 34 F3 0F 10 48 04 F3 0F 10 00 F3 0F 5C 46 10 F3 0F 5C 4E 14 F3 0F 59 C0 F3 0F 59 C9 F3 0F 58 C1 F3 0F 59 05 @11105316",
            ),
            // the replaced load, the draw test with its call, the drop test with its operand and its call
            (
                2674894,
                "F3 0F 10 0D @10730952 0F 2F C8 72 13 F6 46 08 04 75 0D 56 8B CD E8 B7 03 00 00 E9 C7 00 00 00 0F 2F 05 @12832308 76 11 F6 46 08 04 74 0B 55 E8 0D 0D 00 00 E9 AD 00 00 00",
            ),
            // the game's drawing of a track reads the track's kind and that kind's count of marks
            (2683760, "8B 56 3C 8B 44 82 44"),
            // a new blood clue's place is noted in the animal (offset 4660; zero until it bled)
            (
                2455244,
                "8B 57 08 8B 74 24 1C 8B 4C 24 30 83 C7 08 89 96 34 12 00 00",
            ),
            // the character manager and its list of players
            (
                2682084,
                "A1 @16311816 3B C5 75 0D 68 @10762532 E8 A9 0E 20 00 83 C4 04 8B 48 5C 2B 48 58 33 FF C1",
            ),
            // a player's followed animal (offset 6628)
            (2682270, "8B 89 E4 19 00 00 85 C9"),
        ],
    };

    /// The size of the page: the numbers and the routine.
    pub const SIZE: usize = CODE as usize + 342;

    /// The page at `page` for an image loaded at `image`: the numbers, then the routine.
    pub fn page(&self, image: u32, page: u32) -> Vec<u8> {
        let mut bytes = vec![0; CODE as usize];
        let number = |bytes: &mut Vec<u8>, at: usize, value: f32| {
            bytes[at..at + 4].copy_from_slice(&value.to_le_bytes());
        };
        // draw and drop distance of the first count and of the others, and the drop distance read by the game
        for (at, value) in [
            (8, 625.0),
            (12, 900.0),
            (16, 625.0),
            (20, 900.0),
            (DROP as usize, 900.0),
            // the last distance counted, the steps per square metre, the square metres of a step, the draw share of the drop distance, the largest draw distance
            (40, 900.0),
            (44, 1.0 / 12.5),
            (48, 12.5),
            (52, 0.9),
            (56, 625.0),
        ] {
            number(&mut bytes, at, value);
        }
        bytes.extend(self.code(image, page));
        bytes
    }

    /// The routine. Numbers in the page: 0 the last record index, 8 and 12 draw and drop distance of the first count, 16 and 20 of the others, 28 the rounds done, 32 the marks wanted in the last one, 36 the followed animal,
    /// 40 to 56 see [`TrackJam::page`], 64 the first count's 72 steps, 352 the others'. Registers on entry: esi the record, ebp the clue manager, xmm0 the squared distance; out: xmm1 the squared draw distance.
    fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let at = |n: u32| d(page.wrapping_add(n));
        let players = d(image.wrapping_add(self.characters));
        // the jump back starts at the page offset CODE + 163
        let back = rel(
            page.wrapping_add(CODE + 163),
            5,
            image.wrapping_add(self.back),
        );
        [
            // push eax, ecx, edx, edi; a smaller record index than last time: a new round, hand out the places
            &h("50 51 52 57 8B 85 2C 01 00 00 3B 05")[..],
            &at(0),
            &h("A3"),
            &at(0),
            &h("7D 05 E8 8C 00 00 00"),
            // edx = the track's kind; no marks: the game's own two distances
            &h("8B 56 3C 83 7A 44 00 75 14 A1"),
            &at(40),
            &h("A3"),
            &at(DROP),
            &h("F3 0F 10 0D"),
            &at(56),
            &h("EB 66"),
            // eax = the others' count, edi = their distances; edx = the record's animal (none: others)
            &h("B8"),
            &at(352),
            &h("BF"),
            &at(16),
            &h("8B 56 38 85 D2 74 23"),
            // wounded (it bled), or the animal the player follows: the first count and its distances
        // an animal is wounded only in the game of the player who hit it: a partner's tracks of it come first once he follows it
            &h("83 BA 34 12 00 00 00 75 10 52 8B 0D"),
            &at(36),
            &h("85 C9 5A 74 0E 39 CA 75 0A B8"),
            &at(64),
            &h("BF"),
            &at(8),
            // closer than 30 m: add the kind's marks to the step of the squared distance
            &h("F3 0F 10 0D"),
            &at(40),
            &h("0F 2F C1 73 19 F3 0F 10 C8 F3 0F 59 0D"),
            &at(44),
            &h("F3 0F 2C C9 8B 56 3C 8B 52 44 01 14 88"),
            // the drop distance for the game, xmm1 = the draw distance, pop, back
            &h("8B 47 04 A3"),
            &at(DROP),
            &h("F3 0F 10 0F 5F 5A 59 58 E9"),
            &back,
            // the round: ebx = the places, esi = the marks seen; the first count, then the others, then the followed animal
            &h("53 56 FF 05"),
            &at(28),
            &h("BB"),
            &d(BUDGET),
            &h("31 F6 BF"),
            &at(64),
            &h("BA"),
            &at(8),
            &h("E8 1D 00 00 00 BF"),
            &at(352),
            &h("BA"),
            &at(16),
            &h("E8 0E 00 00 00 89 35"),
            &at(32),
            &h("E8 54 00 00 00 5E 5B C3"),
            // fit: distances 625 and 900; each step takes its marks from ebx and is cleared; the first step that does not fit ends the distances
            &h("31 C9 C7 02 00 40 1C 44 C7 42 04 00 00 61 44 8B 04 8F 01 C6 83 24 8F 00 29 C3 79 2E 81 7A 04 00 00 61 44 75 25 F3 0F 2A C9 F3 0F 59 0D"),
            &at(48),
            &h("F3 0F 11 4A 04 F3 0F 59 0D"),
            &at(52),
            &h("F3 0F 5D 0D"),
            &at(56),
            &h("F3 0F 11 0A 41 83 F9 48 72 BF C3"),
            // the followed animal of the local player (the first of the list), 0 when there is no manager or player
            &h("31 C0 8B 0D"),
            &players,
            &h("85 C9 74 10 8B 51 58 3B 51 5C 74 08 8B 12 8B 82 E4 19 00 00 A3"),
            &at(36),
            &h("C3"),
        ]
        .concat()
    }

    /// Checks every place, then writes the page, the drop test's address and the jump; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let page = game.allocate(Self::SIZE, true);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(page, &self.page(image, page)) {
            return Err("the routine could not be written".into());
        }
        if !game.write(
            image.wrapping_add(self.drop_operand),
            &d(page.wrapping_add(DROP)),
        ) {
            return Err("the drop distance could not be pointed at the routine's number".into());
        }
        let site = image.wrapping_add(self.site);
        let jump = [
            &h("E9")[..],
            &rel(site, 5, page.wrapping_add(CODE)),
            &h("0F 1F 00"),
        ]
        .concat();
        if game.write(site, &jump) {
            Ok(())
        } else {
            Err(
                "the jump to the routine could not be written; the write before it is harmless"
                    .into(),
            )
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;
    use crate::patches::lost_track::LostTrack;
    use iced_x86::{Decoder, DecoderOptions, Instruction, OpKind};

    const KNOWN: TrackJam = TrackJam::KNOWN;
    const IMAGE_SIZE: usize = 2_700_000;

    // an image built from the real checks (the last one lies below IMAGE_SIZE)
    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0u8; IMAGE_SIZE];
        for (at, expected) in KNOWN.checks {
            let bytes = expect(expected, image);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(image, memory)
    }

    // the whole routine, with the page's and the image's addresses written out
    const LOW_IMAGE_HIGH_PAGE: (u32, u32, &str) = (
        4194304,
        33554432,
        "50 51 52 57 8B 85 2C 01 00 00 3B 05 00 00 00 02 A3 00 00 00 02 7D 05 E8 8C 00 00 00 8B 56 3C 83
         7A 44 00 75 14 A1 28 00 00 02 A3 18 00 00 02 F3 0F 10 0D 38 00 00 02 EB 66 B8 60 01 00 02 BF 10
         00 00 02 8B 56 38 85 D2 74 23 83 BA 34 12 00 00 00 75 10 52 8B 0D 24 00 00 02 85 C9 5A 74 0E 39
         CA 75 0A B8 40 00 00 02 BF 08 00 00 02 F3 0F 10 0D 28 00 00 02 0F 2F C1 73 19 F3 0F 10 C8 F3 0F
         59 0D 2C 00 00 02 F3 0F 2C C9 8B 56 3C 8B 52 44 01 14 88 8B 47 04 A3 18 00 00 02 F3 0F 10 0F 5F
         5A 59 58 E9 2E CC 68 FE 53 56 FF 05 1C 00 00 02 BB 46 02 00 00 31 F6 BF 40 00 00 02 BA 08 00 00
         02 E8 1D 00 00 00 BF 60 01 00 02 BA 10 00 00 02 E8 0E 00 00 00 89 35 20 00 00 02 E8 54 00 00 00
         5E 5B C3 31 C9 C7 02 00 40 1C 44 C7 42 04 00 00 61 44 8B 04 8F 01 C6 83 24 8F 00 29 C3 79 2E 81
         7A 04 00 00 61 44 75 25 F3 0F 2A C9 F3 0F 59 0D 30 00 00 02 F3 0F 11 4A 04 F3 0F 59 0D 34 00 00
         02 F3 0F 5D 0D 38 00 00 02 F3 0F 11 0A 41 83 F9 48 72 BF C3 31 C0 8B 0D 08 E6 38 01 85 C9 74 10
         8B 51 58 3B 51 5C 74 08 8B 12 8B 82 E4 19 00 00 A3 24 00 00 02 C3",
    );
    const HIGH_IMAGE_LOW_PAGE: (u32, u32, &str) = (
        134217728,
        2097152,
        "50 51 52 57 8B 85 2C 01 00 00 3B 05 00 00 20 00 A3 00 00 20 00 7D 05 E8 8C 00 00 00 8B 56 3C 83
         7A 44 00 75 14 A1 28 00 20 00 A3 18 00 20 00 F3 0F 10 0D 38 00 20 00 EB 66 B8 60 01 20 00 BF 10
         00 20 00 8B 56 38 85 D2 74 23 83 BA 34 12 00 00 00 75 10 52 8B 0D 24 00 20 00 85 C9 5A 74 0E 39
         CA 75 0A B8 40 00 20 00 BF 08 00 20 00 F3 0F 10 0D 28 00 20 00 0F 2F C1 73 19 F3 0F 10 C8 F3 0F
         59 0D 2C 00 20 00 F3 0F 2C C9 8B 56 3C 8B 52 44 01 14 88 8B 47 04 A3 18 00 20 00 F3 0F 10 0F 5F
         5A 59 58 E9 2E CC 08 08 53 56 FF 05 1C 00 20 00 BB 46 02 00 00 31 F6 BF 40 00 20 00 BA 08 00 20
         00 E8 1D 00 00 00 BF 60 01 20 00 BA 10 00 20 00 E8 0E 00 00 00 89 35 20 00 20 00 E8 54 00 00 00
         5E 5B C3 31 C9 C7 02 00 40 1C 44 C7 42 04 00 00 61 44 8B 04 8F 01 C6 83 24 8F 00 29 C3 79 2E 81
         7A 04 00 00 61 44 75 25 F3 0F 2A C9 F3 0F 59 0D 30 00 20 00 F3 0F 11 4A 04 F3 0F 59 0D 34 00 20
         00 F3 0F 5D 0D 38 00 20 00 F3 0F 11 0A 41 83 F9 48 72 BF C3 31 C0 8B 0D 08 E6 F8 08 85 C9 74 10
         8B 51 58 3B 51 5C 74 08 8B 12 8B 82 E4 19 00 00 A3 24 00 20 00 C3",
    );

    // the numbers at the start of the page: distances, then the constants the routine reads; the rest is zero
    const NUMBERS: &str = "00 00 00 00 00 00 00 00 00 40 1C 44 00 00 61 44 00 40 1C 44 00 00 61 44 00 00 61 44 00 00 00 00
                           00 00 00 00 00 00 00 00 00 00 61 44 0A D7 A3 3D 00 00 48 41 66 66 66 3F 00 40 1C 44 00 00 00 00";

    fn hex(text: &str) -> Vec<u8> {
        h(&text.split_whitespace().collect::<Vec<_>>().join(" "))
    }

    #[test]
    fn the_page_is_the_expected_bytes_at_any_base_and_page() {
        for (image, page, code) in [LOW_IMAGE_HIGH_PAGE, HIGH_IMAGE_LOW_PAGE] {
            let mut expected = hex(NUMBERS);
            expected.resize(1024, 0);
            expected.extend(hex(code));
            assert_eq!(TrackJam::SIZE, expected.len());
            assert_eq!(
                expected,
                KNOWN.page(image, page),
                "image {image} page {page}"
            );
        }
    }

    #[test]
    fn the_routine_decodes_and_every_jump_and_call_lands_on_an_instruction_or_back_in_the_game() {
        let (image, page, _) = LOW_IMAGE_HIGH_PAGE;
        let code = &KNOWN.page(image, page)[1024..];
        let start = page + 1024;
        let mut decoder = Decoder::with_ip(32, code, u64::from(start), DecoderOptions::NONE);
        let (mut instructions, mut targets) = (Vec::new(), Vec::new());
        let mut one = Instruction::default();
        while decoder.can_decode() {
            decoder.decode_out(&mut one);
            assert!(!one.is_invalid(), "at {:X}", one.ip());
            instructions.push(one.ip() as u32);
            if one.op0_kind() == OpKind::NearBranch32 {
                targets.push(one.near_branch32());
            }
        }
        let back = image + KNOWN.site + 8;
        assert_eq!(1, targets.iter().filter(|t| **t == back).count());
        for target in targets.iter().filter(|t| **t != back) {
            assert!(instructions.contains(target), "{target:X}");
        }
    }

    #[test]
    fn on_the_expected_bytes_the_page_the_drop_address_and_the_jump_are_written_in_that_order() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(TrackJam::SIZE, game.allocated);
            // the routine writes its counts into its own page
            assert!(game.last_writable);
            let jump = [
                &[233][..],
                &(PAGE.wrapping_add(1024).wrapping_sub(image + 2674894 + 5)).to_le_bytes(),
                &[15, 31, 0],
            ]
            .concat();
            assert_eq!(
                vec![
                    (PAGE, KNOWN.page(image, PAGE)),
                    (image + 2674929, (PAGE + 24).to_le_bytes().to_vec()),
                    (image + 2674894, jump),
                ],
                game.writes
            );
            for (i, b) in before.iter().enumerate() {
                if !(2674894..2674902).contains(&i) && !(2674929..2674933).contains(&i) {
                    assert_eq!(*b, game.memory[i], "{i}");
                }
            }
        }
        // the address written is the operand of the drop test in the checked bytes
        let tested = hex("0F 2F 05");
        let code = expect(KNOWN.checks[2].1, IMAGE);
        let at = (KNOWN.drop_operand - KNOWN.site) as usize;
        assert_eq!(tested, code[at - 3..at]);
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        for (n, (at, expected)) in KNOWN.checks.iter().enumerate() {
            let length = expect(expected, IMAGE).len();
            for i in 0..length {
                let mut game = game(IMAGE);
                let i = *at as usize + i;
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn an_unreadable_place_or_an_unknown_base_writes_nothing() {
        for (n, (at, expected)) in KNOWN.checks.iter().enumerate() {
            let mut game = game(IMAGE);
            game.memory
                .truncate(*at as usize + expect(expected, IMAGE).len() - 1);
            // the checks are not in rising order: the first one past the end of the image is reported
            let first = KNOWN
                .checks
                .iter()
                .position(|(a, e)| *a as usize + expect(e, IMAGE).len() > game.memory.len())
                .unwrap();
            assert!(first <= n);
            assert_eq!(
                Err(format!("check {} could not be read", first + 1)),
                KNOWN.apply(&mut game)
            );
            assert!(game.writes.is_empty());
        }
        let mut unknown = FakeGame::new(0, vec![0; IMAGE_SIZE]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            KNOWN.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());
    }

    #[test]
    fn a_second_application_and_refused_writes_leave_only_harmless_states() {
        let mut twice = game(IMAGE);
        assert_eq!(Ok(()), KNOWN.apply(&mut twice));
        let memory = twice.memory.clone();
        assert_eq!(
            Err("check 3 holds other values".to_string()),
            KNOWN.apply(&mut twice)
        );
        assert_eq!(memory, twice.memory);

        for (allowed, why) in [
            (0, "the routine could not be written"),
            (
                1,
                "the drop distance could not be pointed at the routine's number",
            ),
            (
                2,
                "the jump to the routine could not be written; the write before it is harmless",
            ),
        ] {
            let mut part = game(IMAGE);
            part.writes_allowed = allowed;
            assert_eq!(Err(why.to_string()), KNOWN.apply(&mut part));
            // the game's code is as before, or only the drop test reads the page, which holds the same 900
            let mut expected = game(IMAGE).memory;
            if allowed == 2 {
                expected[2674929..2674933].copy_from_slice(&(PAGE + 24).to_le_bytes());
            }
            assert_eq!(expected, part.memory);
        }
    }

    #[test]
    fn it_applies_with_the_lost_track_patch_in_either_order_to_the_same_bytes() {
        let both = |first: bool| {
            let mut game = game(IMAGE);
            game.memory.resize(6_000_000, 0);
            for (at, expected) in LostTrack::KNOWN.checks {
                let bytes = h(expected);
                game.memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
            }
            if first {
                assert_eq!(Ok(()), LostTrack::KNOWN.apply(&mut game));
                assert_eq!(Ok(()), KNOWN.apply(&mut game));
            } else {
                assert_eq!(Ok(()), KNOWN.apply(&mut game));
                assert_eq!(Ok(()), LostTrack::KNOWN.apply(&mut game));
            }
            game.memory
        };
        assert_eq!(both(true), both(false));
    }
}
