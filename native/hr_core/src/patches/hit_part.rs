use crate::game::{Game, Outcome, check_all, d, expect, h};

/// For every hit the game reports the hit body part as a value it looks up by name in a table of nine names. The name it looks up is the translated one and the table holds the English ones,
/// so in any other language nothing matches and the part is reported as unknown. The hit record also holds the part's untranslated key: the report is given that key, and the table is pointed at the game's own key strings.
/// The text shown in the game comes from the translated name and stays translated; the parts English does not match either (the ears, the hind legs, the tail) stay unknown.
/// One part key is not a body part key: the feral goat's long hair has a key of its own whose English text is the body's, so the English game reports those hits as the body.
/// Neither ear name of the table matches any text or key, so the left ear's entry is given to the hair's key with the body's value. The exe holds no such string: it is written to a new block of the game's memory.
/// Every value is checked before anything is written; on any other exe or any other value nothing is written.
/// The table and the byte are right only together: the table is written first, and put back when the second write fails.
/// Hits already stored as unknown keep no body part.
#[derive(Debug, Clone, Copy)]
pub struct HitPart {
    /// The offset of the table of nine pairs of a name's address and a value.
    pub table: u32,
    /// The offset of the one byte that says which field of the hit record is given to the report.
    pub argument: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl HitPart {
    pub const KNOWN: Self = Self {
        table: 12846504,
        argument: 2435859,
        checks: &[
            // the report's arguments: the organ list, the part's translated name (the byte to change is the 12th) and the push after it
            (
                2435848,
                "8D 8C 24 78 01 00 00 51 8D 8C 24 24 01 00 00 51 8B 8C 24 EC 00 00 00 51",
            ),
            // the two readers of the table: a name, then its value
            (1660829, "8B 0C CD @12846504"),
            (1660949, "8B 34 C5 @12846508 83 CE 01"),
            // the table as the game has it: the English names and their values
            (12846504, Self::ENGLISH),
            // the hit handler stores the part's key in the hit record, 28 bytes after the translated name
            (
                2225779,
                "8D 8C 24 C0 01 00 00 E8 61 7D DE FF 6A FF 6A 00 8D 84 24 3C 01 00 00 50 8D 8C 24 DC 01 00 00 E8 49 7D DE FF",
            ),
            // the hit record's copy takes the key to the same place
            (2438393, "8D 4E 64 C6 44 24 20 01 53 8D 57 64"),
            // the key strings, each with its final zero: right front leg, right leg, left front leg, left leg, body, neck, head
            (
                10895752,
                "5B 68 75 6E 5F 67 75 69 5F 62 6F 64 79 5F 70 61 72 74 5F 72 69 67 68 74 5F 66 72 6F 6E 74 5F 6C 65 67 5D 00",
            ),
            (
                10895788,
                "5B 68 75 6E 5F 67 75 69 5F 62 6F 64 79 5F 70 61 72 74 5F 72 69 67 68 74 5F 6C 65 67 5D 00",
            ),
            (
                10895820,
                "5B 68 75 6E 5F 67 75 69 5F 62 6F 64 79 5F 70 61 72 74 5F 6C 65 66 74 5F 66 72 6F 6E 74 5F 6C 65 67 5D 00",
            ),
            (
                10895856,
                "5B 68 75 6E 5F 67 75 69 5F 62 6F 64 79 5F 70 61 72 74 5F 6C 65 66 74 5F 6C 65 67 5D 00",
            ),
            (
                10895888,
                "5B 68 75 6E 5F 67 75 69 5F 62 6F 64 79 5F 70 61 72 74 5F 62 6F 64 79 5D 00",
            ),
            (
                10895916,
                "5B 68 75 6E 5F 67 75 69 5F 62 6F 64 79 5F 70 61 72 74 5F 6E 65 63 6B 5D 00",
            ),
            (
                10895944,
                "5B 68 75 6E 5F 67 75 69 5F 62 6F 64 79 5F 70 61 72 74 5F 68 65 61 64 5D 00",
            ),
        ],
    };

    /// The table before: each name's address and its value (head, left ear, right ear, neck, body, left leg, left front leg, right leg, right front leg).
    pub const ENGLISH: &'static str = "@10864172 02 00 00 00 @10864160 04 00 00 00 @10864148 08 00 00 00 @10864140 10 00 00 00 @10864132 20 00 00 00 @10864120 40 00 00 00 @10864104 80 00 00 00 @10864092 00 01 00 00 @10864076 00 02 00 00";
    /// The table after: seven names replaced by the parts' keys, their values unchanged. The second entry (the left ear's, four zero bytes here) is for the goat's hair: the address of [`Self::HAIR`], filled in at run time, and the body's value. The right ear's name stays: it matches nothing.
    /// A new species' body zone with a text key of its own whose English text is one of the nine names would be unknown with the fix: it needs an entry here, and only the right ear's is free.
    pub const KEYS: &'static str = "@10895944 02 00 00 00 00 00 00 00 20 00 00 00 @10864148 08 00 00 00 @10895916 10 00 00 00 @10895888 20 00 00 00 @10895856 40 00 00 00 @10895820 80 00 00 00 @10895788 00 01 00 00 @10895752 00 02 00 00";
    /// The key of the feral goat's long hair, with its final zero.
    pub const HAIR: &'static [u8] = b"[hun_gui_hair]\0";
    /// The new argument byte: the key's place in the hit record instead of the translated name's.
    pub const KEY_FIELD: &'static str = "40";

    /// Checks every place, then writes the hair's key to a new block, then the table and the byte; nothing is written unless every check passed, and the game's own memory is as it was after any failure the outcome does not name otherwise.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let hair = game.allocate(Self::HAIR.len(), false);
        if hair == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(hair, Self::HAIR) {
            return Err("the hair's key could not be written".into());
        }
        let table = image.wrapping_add(self.table);
        let mut names = expect(Self::KEYS, image);
        names[8..12].copy_from_slice(&d(hair));
        if !game.write(table, &names) {
            return Err("the body part names could not be written".into());
        }
        if game.write(image.wrapping_add(self.argument), &h(Self::KEY_FIELD)) {
            return Ok(());
        }
        // the new table with the translated name would match nothing, in English too
        if game.write(table, &expect(Self::ENGLISH, image)) {
            Err("the hit report's argument could not be written".into())
        } else {
            Err("the hit report's argument could not be written, and the body part names could not be put back: the game starts with the names changed, so every hit's body part is reported as unknown, in English too".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use std::sync::LazyLock;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 12_900_000];
        for (at, expected) in HitPart::KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    /// A game whose writes with these numbers (from 0) fail.
    struct Failing {
        game: FakeGame,
        fail: &'static [usize],
        asked: usize,
    }

    impl Game for Failing {
        fn image(&self) -> u32 {
            self.game.image()
        }
        fn read(&mut self, address: u32, count: usize) -> Option<Vec<u8>> {
            self.game.read(address, count)
        }
        fn write(&mut self, address: u32, bytes: &[u8]) -> bool {
            self.asked += 1;
            !self.fail.contains(&(self.asked - 1)) && self.game.write(address, bytes)
        }
        fn allocate(&mut self, size: usize, writable: bool) -> u32 {
            self.game.allocate(size, writable)
        }
    }

    fn word(bytes: &[u8]) -> u32 {
        u32::from_le_bytes(bytes[..4].try_into().unwrap())
    }

    #[test]
    fn on_the_expected_bytes_the_table_is_written_then_the_argument_and_nothing_else_changes() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), HitPart::KNOWN.apply(&mut game));
            // the nine pairs as they must be in memory: where each name is in the image, then its value
            let mut table = Vec::new();
            for (name, value) in [
                (image + 10895944, [0x02, 0x00, 0x00, 0x00]),
                (PAGE, [0x20, 0x00, 0x00, 0x00]),
                (image + 10864148, [0x08, 0x00, 0x00, 0x00]),
                (image + 10895916, [0x10, 0x00, 0x00, 0x00]),
                (image + 10895888, [0x20, 0x00, 0x00, 0x00]),
                (image + 10895856, [0x40, 0x00, 0x00, 0x00]),
                (image + 10895820, [0x80, 0x00, 0x00, 0x00]),
                (image + 10895788, [0x00, 0x01, 0x00, 0x00]),
                (image + 10895752, [0x00, 0x02, 0x00, 0x00]),
            ] {
                table.extend_from_slice(&name.to_le_bytes());
                table.extend_from_slice(&value);
            }
            let hair = [
                0x5B, 0x68, 0x75, 0x6E, 0x5F, 0x67, 0x75, 0x69, 0x5F, 0x68, 0x61, 0x69, 0x72, 0x5D,
                0x00,
            ];
            assert_eq!(
                vec![
                    (PAGE, hair.to_vec()),
                    (image + 12846504, table),
                    (image + 2435859, vec![0x40])
                ],
                game.writes
            );
            // the whole instruction that now gives the report the key: lea ecx,[esp+0x140]
            assert_eq!(
                [0x8D, 0x8C, 0x24, 0x40, 0x01, 0x00, 0x00],
                game.memory[2435856..2435863]
            );
            assert_eq!(15, game.allocated);
            assert!(!game.last_writable);
            for (i, b) in before.iter().enumerate() {
                if !(12846504..12846576).contains(&i) && i != 2435859 {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn each_new_name_is_the_key_of_the_english_text_it_stands_for_with_that_texts_value() {
        let mut game = game(IMAGE);
        let old = expect(HitPart::ENGLISH, IMAGE);
        assert_eq!(Ok(()), HitPart::KNOWN.apply(&mut game));
        let new = game.at(IMAGE + HitPart::KNOWN.table, 72);
        // the right ear keeps its name; the left ear's entry is the hair's, with the body's value
        let entries = [
            ("[hun_gui_body_part_head]\0", 2),
            ("[hun_gui_hair]\0", 32),
            ("Right Ear", 8),
            ("[hun_gui_body_part_neck]\0", 16),
            ("[hun_gui_body_part_body]\0", 32),
            ("[hun_gui_body_part_left_leg]\0", 64),
            ("[hun_gui_body_part_left_front_leg]\0", 128),
            ("[hun_gui_body_part_right_leg]\0", 256),
            ("[hun_gui_body_part_right_front_leg]\0", 512),
        ];
        for (i, (text, value)) in entries.into_iter().enumerate() {
            let entry = 8 * i..8 * i + 8;
            assert_eq!(value, word(&new[entry.start + 4..]));
            if i != 1 {
                assert_eq!(word(&old[entry.start + 4..]), value);
            }
            if i == 2 {
                assert_eq!(old[entry.clone()], new[entry]);
            } else {
                assert_eq!(
                    text.as_bytes(),
                    game.at(word(&new[entry.start..]), text.len())
                );
            }
        }
    }

    #[test]
    fn the_argument_moves_from_the_translated_name_to_the_key_of_the_same_record() {
        let known = HitPart::KNOWN;
        let (at, expected) = known.checks[0];
        let old = expect(expected, IMAGE)[(known.argument - at) as usize];
        assert_eq!(11, known.argument - at);
        // the translated name is at 0x48 of the record, the key at 0x64
        assert_eq!(h(HitPart::KEY_FIELD)[0] - old, 0x64 - 0x48);
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        for n in 1..=HitPart::KNOWN.checks.len() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let (at, expected) = HitPart::KNOWN.checks[n - 1];
                let i = at as usize
                    + if last {
                        expect(expected, IMAGE).len() - 1
                    } else {
                        0
                    };
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    HitPart::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        // each check in turn replaced by a place past the image's end
        static UNREADABLE: LazyLock<Vec<Vec<(u32, &str)>>> = LazyLock::new(|| {
            (0..HitPart::KNOWN.checks.len())
                .map(|i| {
                    let mut checks = HitPart::KNOWN.checks.to_vec();
                    checks[i] = (20_000_000, "00 00 00 00");
                    checks
                })
                .collect()
        });
        let mut game = game(IMAGE);
        for n in 1..=HitPart::KNOWN.checks.len() {
            let patch = HitPart {
                checks: &UNREADABLE[n - 1],
                ..HitPart::KNOWN
            };
            assert_eq!(
                Err(format!("check {n} could not be read")),
                patch.apply(&mut game)
            );
            assert!(game.writes.is_empty());
        }
        let mut unknown_image = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            HitPart::KNOWN.apply(&mut unknown_image)
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn a_second_application_changes_nothing() {
        let mut game = game(IMAGE);
        assert_eq!(Ok(()), HitPart::KNOWN.apply(&mut game));
        let memory = game.memory.clone();
        assert_eq!(
            Err("check 1 holds other values".into()),
            HitPart::KNOWN.apply(&mut game)
        );
        assert_eq!(3, game.writes.len());
        assert_eq!(15, game.allocated);
        assert_eq!(memory, game.memory);
    }

    #[test]
    fn a_failed_step_leaves_the_game_as_it_was_or_says_that_it_could_not() {
        let mut no_memory = game(IMAGE);
        no_memory.can_allocate = false;
        assert_eq!(
            Err("no memory could be allocated in the game".into()),
            HitPart::KNOWN.apply(&mut no_memory)
        );
        assert!(no_memory.writes.is_empty());

        // the writes in order: the hair's key, the table, the byte, the table put back
        let cases: [(&[usize], &str, bool); 4] = [
            (&[0], "the hair's key could not be written", true),
            (&[1], "the body part names could not be written", true),
            (&[2], "the hit report's argument could not be written", true),
            (
                &[2, 3],
                "the hit report's argument could not be written, and the body part names could not be put back: the game starts with the names changed, so every hit's body part is reported as unknown, in English too",
                false,
            ),
        ];
        for (fail, why, restored) in cases {
            let mut failing = Failing {
                game: game(IMAGE),
                fail,
                asked: 0,
            };
            let before = failing.game.memory.clone();
            assert_eq!(Err(why.to_string()), HitPart::KNOWN.apply(&mut failing));
            assert_eq!(restored, before == failing.game.memory, "{why}");
        }
    }
}
