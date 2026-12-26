use crate::game::{Game, Outcome, check_all, d, h};

/// In trophy shot mode, the trophy lodge and the profile photo mode the game shows the hint "Toggle H for help", but the help is toggled by the key bound to "Make sound": the letter H is written into the hint's text in every language.
/// The start of the game's text lookup is pointed at a routine in a page of the game's memory. For every other text the routine runs the game's own code unchanged; for this hint it runs the normal lookup first, then, by the first byte of the text found,
/// hands the game the same sentence with the game's own key token for "Make sound" (English and the languages that use the English text, German, Polish, Portuguese of Brazil and Russian); any other text is left as it is.
/// Every value is checked before anything is written; on any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct HelpHint {
    pub site: u32,
    pub back: u32,
    pub assign: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl HelpHint {
    pub const KNOWN: Self = Self {
        site: 6959504,
        back: 6959511,
        assign: 29904,
        checks: &[
            (6959504, "51 53 55 8B 6C 24 14 56 8B F0 57"),
            (29904, "53 8B 5C 24 08 56 57 8B F1 85 DB"),
            (6959377, "8B C5 E8 78 00 00 00"),
        ],
    };

    /// The replacement texts, UTF-8: the first for the languages that read as English, then German, Polish, Portuguese of Brazil and Russian (the first byte of the loaded text tells which).
    /// The game shows its key token as in every prompt: for mouse buttons 4 and 5 with the brackets (`[MOUSE4]`).
    pub const TEXTS: &'static [&'static str] = &[
        "Toggle {[SETTING_MAKE_SOUND]} for help",
        "Drücken Sie {[SETTING_MAKE_SOUND]}, um Hilfe zu erhalten",
        "Naciśnij {[SETTING_MAKE_SOUND]} w celu pomocy",
        "Aperte {[SETTING_MAKE_SOUND]} para ajuda.",
        "Для помощи нажмите {[SETTING_MAKE_SOUND]}",
    ];

    /// The routine takes the first 118 bytes of the page, then padding to the table of five (address, length) pairs at `TABLE`, then the texts at `STRINGS`; `SIZE` is the whole.
    pub const TABLE: usize = 120;
    pub const STRINGS: usize = 160;
    pub const SIZE: usize = 404;

    /// The routine, the table and the texts for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut table = Vec::with_capacity(40);
        let mut texts = Vec::with_capacity(Self::SIZE - Self::STRINGS);
        for text in Self::TEXTS {
            table.extend(d(page
                .wrapping_add(Self::STRINGS as u32)
                .wrapping_add(texts.len() as u32)));
            table.extend(d(text.len() as u32));
            texts.extend_from_slice(text.as_bytes());
            texts.push(0);
        }
        let mut c = Vec::with_capacity(Self::SIZE);
        // cmp [esp+4], the hash of the hint's key; jne to the original's first bytes (offset 106)
        c.extend(h("817C2404 19453210 0F855C000000"));
        // the same two arguments again (the text, the key hash), then call the original lookup (offset 106); test al, al; jz to the plain return false (not found)
        c.extend(h("FF742408 FF742408 E84F000000 84C0 7448"));
        // ecx = the found text; edx = its characters (in place below a capacity of 16, else through the pointer); edx = their first byte
        c.extend(h("8B4C2408 8BD1 83791410 7202 8B11 0FB612"));
        // eax = the table's index of the first byte: T (English), D (German), N (Polish), A (Portuguese), the first byte of the Cyrillic text; any other: return true with the text as found
        c.extend(h(
            "33C0 80FA54 7418 40 80FA44 7412 40 80FA4E 740C 40 80FA41 7406 40 80FAD0 7513",
        ));
        // push the entry's length, push its address; call the game's string assignment (it replaces the text in place)
        c.extend(h("FF34C5"));
        c.extend(d(page.wrapping_add(Self::TABLE as u32 + 4)));
        c.extend(h("FF34C5"));
        c.extend(d(page.wrapping_add(Self::TABLE as u32)));
        c.extend(h("E8"));
        c.extend(d(image
            .wrapping_add(self.assign)
            .wrapping_sub(page.wrapping_add(98))));
        // the return true (also after the assignment), then the return false: both remove the two arguments
        c.extend(h("B001 C20800 C20800"));
        // the original's first 7 bytes, then jmp to the rest of the lookup; filler to the table
        c.extend(h("51 53 55 8B 6C 24 14 E9"));
        c.extend(d(image
            .wrapping_add(self.back)
            .wrapping_sub(page.wrapping_add(118))));
        c.extend(h("CCCC"));
        c.extend(table);
        c.extend(texts);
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
        // jmp to the page, then two filler bytes
        let site = image.wrapping_add(self.site);
        let mut jump = h("E9");
        jump.extend(d(page.wrapping_sub(site.wrapping_add(5))));
        jump.extend(h("9090"));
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
    use std::sync::LazyLock;

    const HINT: HelpHint = HelpHint {
        site: 7300,
        back: 7307,
        assign: 7500,
        checks: &[
            (7300, "51 53 55 8B 6C 24 14 56 8B F0 57"),
            (7500, "53 8B 5C 24 08 56 57 8B F1 85 DB"),
            (7700, "8B C5 E8 78 00 00 00"),
        ],
    };

    fn u32_at(b: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 8192];
        for (at, expected) in HINT.checks {
            let e = h(expected);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    #[test]
    fn the_test_checks_are_the_known_ones() {
        for (i, (_, expected)) in HINT.checks.iter().enumerate() {
            assert_eq!(*expected, HelpHint::KNOWN.checks[i].1);
        }
    }

    #[test]
    fn the_routine_is_the_expected_bytes_at_any_base() {
        let table =
            "A000000426000000C700000439000000010100042E00000030010004290000005A01000439000000";
        assert_eq!(
            format!(
                "817C2404194532100F855C000000FF742408FF742408E84F00000084C074488B4C24088BD18379141072028B110FB61233C080FA5474184080FA4474124080FA4E740C4080FA4174064080FAD07513FF34C57C000004FF34C578000004E86E7440FCB001C20800C208005153558B6C2414E92131AAFCCCCC{table}"
            ),
            hex(&HelpHint::KNOWN.code(4194304, 67108864)[..160])
        );
        assert_eq!(
            format!(
                "817C2404194532100F855C000000FF742408FF742408E84F00000084C074488B4C24088BD18379141072028B110FB61233C080FA5474184080FA4474124080FA4E740C4080FA4174064080FAD07513FF34C57C000004FF34C578000004E86E740004B001C20800C208005153558B6C2414E921316A04CCCC{table}"
            ),
            hex(&HelpHint::KNOWN.code(134217728, 67108864)[..160])
        );
        assert_eq!(HelpHint::SIZE, HelpHint::KNOWN.code(0, 0).len());
    }

    #[test]
    fn the_routine_decodes_to_valid_instructions_ending_at_its_end() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864)] {
            let code = HelpHint::KNOWN.code(image, page);
            let routine = &code[..118];
            let mut decoder = iced_x86::Decoder::with_ip(
                32,
                routine,
                page as u64,
                iced_x86::DecoderOptions::NONE,
            );
            while decoder.can_decode() {
                assert!(!decoder.decode().is_invalid());
            }
            assert_eq!(118, decoder.position());
        }
    }

    #[test]
    fn the_five_texts_are_in_the_page_each_ending_with_a_zero_byte_and_the_table_names_them() {
        let code = HelpHint::KNOWN.code(IMAGE, PAGE);
        assert_eq!(
            vec![84u8, 68, 78, 65, 208],
            HelpHint::TEXTS
                .iter()
                .map(|t| t.as_bytes()[0])
                .collect::<Vec<_>>()
        );
        assert_eq!(
            vec![38, 57, 46, 41, 57],
            HelpHint::TEXTS.iter().map(|t| t.len()).collect::<Vec<_>>()
        );
        let mut at = HelpHint::STRINGS;
        for (i, text) in HelpHint::TEXTS.iter().enumerate() {
            let bytes = text.as_bytes();
            assert_eq!(PAGE + at as u32, u32_at(&code, HelpHint::TABLE + 8 * i));
            assert_eq!(
                bytes.len() as u32,
                u32_at(&code, HelpHint::TABLE + 8 * i + 4)
            );
            assert_eq!(bytes, &code[at..at + bytes.len()]);
            assert_eq!(0, code[at + bytes.len()]);
            at += bytes.len() + 1;
        }
        assert_eq!(code.len(), at);
    }

    #[test]
    fn the_real_offsets_are_where_the_checked_bytes_show_them() {
        let known = HelpHint::KNOWN;
        let routine = known.code(0, 0);
        assert_eq!(known.site, known.checks[0].0);
        assert_eq!(known.assign, known.checks[1].0);
        assert_eq!(known.site + 7, known.back);
        assert_eq!(&h(known.checks[0].1)[..7], &routine[106..113]);
        assert_eq!(known.site, known.checks[2].0 + 2 + 5 + 120);
    }

    #[test]
    fn the_real_patch_runs_through_apply_on_an_image_built_from_its_own_checks() {
        let known = HelpHint::KNOWN;
        let mut memory = vec![0; 7_000_000];
        for (at, expected) in known.checks {
            let e = h(expected);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        let mut game = FakeGame::new(IMAGE, memory);
        assert_eq!(Ok(()), known.apply(&mut game));
        assert_eq!(
            vec![PAGE, IMAGE + known.site],
            game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
        assert_eq!(known.code(IMAGE, PAGE), game.writes[0].1);
        assert_eq!(HelpHint::SIZE, game.allocated);
        assert!(!game.last_writable);
        let jump = &game.writes[1].1;
        assert_eq!(233, jump[0]);
        assert_eq!(PAGE, (IMAGE + known.site + 5).wrapping_add(u32_at(jump, 1)));
        assert_eq!(h("9090"), jump[5..]);
    }

    #[test]
    fn on_the_expected_bytes_the_site_jumps_to_the_routine_and_the_routine_jumps_and_calls_where_the_specification_says()
     {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), HINT.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + 7300],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(HelpHint::SIZE, game.allocated);
            let code = game.writes[0].1.clone();
            assert_eq!(HINT.code(image, PAGE), code);
            assert_eq!(HelpHint::SIZE, code.len());

            let site = game.at(image + 7300, 7);
            assert_eq!(game.writes[1].1, site);
            assert_eq!(233, site[0]);
            assert_eq!(PAGE, (image + 7300 + 5).wrapping_add(u32_at(&site, 1)));
            assert_eq!(h("9090"), site[5..]);

            assert_eq!([15u8, 133], code[8..10]);
            assert_eq!(PAGE + 106, (PAGE + 14).wrapping_add(u32_at(&code, 10)));
            assert_eq!(232, code[22]);
            assert_eq!(PAGE + 106, (PAGE + 27).wrapping_add(u32_at(&code, 23)));
            assert_eq!(PAGE + 103, PAGE + 31 + code[30] as u32);
            assert_eq!(PAGE + 98, PAGE + 79 + code[78] as u32);
            assert_eq!(PAGE + HelpHint::TABLE as u32 + 4, u32_at(&code, 82));
            assert_eq!(PAGE + HelpHint::TABLE as u32, u32_at(&code, 89));
            assert_eq!(232, code[93]);
            assert_eq!(image + 7500, (PAGE + 98).wrapping_add(u32_at(&code, 94)));
            assert_eq!(233, code[113]);
            assert_eq!(image + 7307, (PAGE + 118).wrapping_add(u32_at(&code, 114)));

            for (i, b) in before.iter().enumerate() {
                if !(7300..=7306).contains(&i) {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for n in 1..=HINT.checks.len() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let (at, expected) = HINT.checks[n - 1];
                let i = at as usize + if last { h(expected).len() - 1 } else { 0 };
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    HINT.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn another_exe_writes_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            HINT.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        assert_eq!(0, other.allocated);
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        for n in 1..=HINT.checks.len() {
            // each check in turn replaced by a place past the image's end
            static UNREADABLE: LazyLock<Vec<Vec<(u32, &str)>>> = LazyLock::new(|| {
                (0..HINT.checks.len())
                    .map(|i| {
                        let mut checks = HINT.checks.to_vec();
                        checks[i] = (8190, "00 00 00 00");
                        checks
                    })
                    .collect()
            });
            let hint = HelpHint {
                checks: &UNREADABLE[n - 1],
                ..HINT
            };
            let mut game = game(IMAGE);
            assert_eq!(
                Err(format!("check {n} could not be read")),
                hint.apply(&mut game)
            );
            assert!(game.writes.is_empty());
            assert_eq!(0, game.allocated);
        }
        let mut unknown_image = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            HINT.apply(&mut unknown_image)
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn a_second_application_changes_nothing() {
        let mut game = game(IMAGE);
        assert_eq!(Ok(()), HINT.apply(&mut game));
        let memory = game.memory.clone();
        assert_eq!(
            Err("check 1 holds other values".into()),
            HINT.apply(&mut game)
        );
        assert_eq!(2, game.writes.len());
        assert_eq!(HelpHint::SIZE, game.allocated);
        assert_eq!(memory, game.memory);
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_site_keeps_its_bytes() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_jump = game(IMAGE);
        no_jump.writes_allowed = 1;
        for (game, why) in [
            (&mut no_page, "no memory could be allocated in the game"),
            (&mut no_routine, "the routine could not be written"),
            (&mut no_jump, "the jump to the routine could not be written"),
        ] {
            let site = game.at(IMAGE + 7300, 7);
            assert_eq!(Err(why.to_string()), HINT.apply(game));
            assert_eq!(site, game.at(IMAGE + 7300, 7));
        }
        assert!(no_page.writes.is_empty());
        assert!(no_routine.writes.is_empty());
        assert_eq!(
            vec![PAGE],
            no_jump.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
    }
}
