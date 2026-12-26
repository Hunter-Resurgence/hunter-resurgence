use crate::game::{Game, Outcome, check_all, d, h};

/// The Halloween polar bear never charged: when the game senses a threat it checks the animals spawned near the animal against the animal's predator list, and the check does not leave out the animal itself; the polar bear lists its own species, so it always counted itself as a predator and fled.
/// The start of that check's loop body is pointed at a routine in a page of the game's memory, which goes on to the next animal when the candidate is the animal's own record and the animal's behaviour has the "aggressive on land" flag set;
/// for every other candidate it runs the replaced code and goes on as the game does. The routine keeps every register but the one the replaced code loads, and the flags the game's next jump reads; its jumps are relative, so it is built for any base.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
/// Only that bear both lists its own species and has the flag. Another polar bear within the predator entry's radius still counts, so the bear can flee then.
#[derive(Debug, Clone, Copy)]
pub struct PredatorSelf {
    pub site: u32,
    pub back: u32,
    pub skip: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl PredatorSelf {
    pub const KNOWN: Self = Self {
        site: 2167008,
        back: 2167017,
        skip: 2167234,
        checks: &[
            (2166816, "8B 44 24 44 38 58 2E"),
            (2166829, "8B 4C 24 50 8B 81 74 04 00 00"),
            (2167008, "8B 04 AE 38 98 9C 1E 00 00 0F 85 D3 00 00 00"),
            (2167157, "8B 44 24 50"),
            (2167232, "33 DB 45 3B EF 0F 82 15 FF FF FF"),
        ],
    };

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 44;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = Vec::with_capacity(Self::SIZE);
        // load the candidate (replaced code); compare it with the animal's own record; if it is another animal, go to the replayed test
        c.extend(h("8B04AE 51 8B4C2454 3B8174040000 7510"));
        // without the aggressive on land flag, go to the replayed test
        c.extend(h("8B4C2448 80792E00 7406"));
        // the animal itself with the flag: restore the register and go to the next animal
        c.extend(h("59 E9"));
        c.extend(d(image
            .wrapping_add(self.skip)
            .wrapping_sub(page.wrapping_add(32))));
        // restore the register, replay the rest of the replaced code (it sets the flags the game's next jump reads) and jump back to that jump
        c.extend(h("59 38989C1E0000 E9"));
        c.extend(d(image
            .wrapping_add(self.back)
            .wrapping_sub(page.wrapping_add(Self::SIZE as u32))));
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
        // after the routine, in one write: jmp to the page, then four filler bytes
        let site = image.wrapping_add(self.site);
        let mut jump = h("E9");
        jump.extend(d(page.wrapping_sub(site.wrapping_add(5))));
        jump.extend(h("90909090"));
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

    fn u32_at(b: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 2_300_000];
        for (at, expected) in PredatorSelf::KNOWN.checks {
            let e = h(expected);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_routine_is_the_expected_bytes_at_any_base() {
        for (image, page, skip, back) in [
            (4194304, 67108864, "A21161FC", "BD1061FC"),
            (134217728, 67108864, "A2112104", "BD102104"),
            (4194304, 83886080, "A21161FB", "BD1061FB"),
            (4194304, 268435456, "A21161F0", "BD1061F0"),
        ] {
            let code = PredatorSelf::KNOWN.code(image, page);
            assert_eq!(PredatorSelf::SIZE, code.len());
            assert_eq!(
                format!(
                    "8B04AE518B4C24543B817404000075108B4C244880792E00740659E9{skip}5938989C1E0000E9{back}"
                ),
                hex(&code)
            );
        }
    }

    #[test]
    fn the_routine_decodes_to_valid_instructions_ending_at_its_end() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864)] {
            let code = PredatorSelf::KNOWN.code(image, page);
            let mut decoder =
                iced_x86::Decoder::with_ip(32, &code, page as u64, iced_x86::DecoderOptions::NONE);
            while decoder.can_decode() {
                assert!(!decoder.decode().is_invalid());
            }
            assert_eq!(PredatorSelf::SIZE, decoder.position());
        }
    }

    #[test]
    fn the_routine_replays_the_replaced_code_and_its_short_jumps_land_on_the_replay() {
        let known = PredatorSelf::KNOWN;
        let code = known.code(0, 0);
        let site = h(known.checks[2].1);
        assert_eq!(site[..3], code[..3]);
        assert_eq!(site[3..9], code[33..39]);
        assert_eq!(32, 16 + code[15] as usize);
        assert_eq!(32, 26 + code[25] as usize);
        assert_eq!(89, code[32]);
        assert_eq!(233, code[39]);
    }

    #[test]
    fn the_real_offsets_are_where_the_checked_bytes_show_them() {
        let known = PredatorSelf::KNOWN;
        assert_eq!(known.site, known.checks[2].0);
        assert_eq!(known.site + 9, known.back);
        let site = h(known.checks[2].1);
        assert_eq!(h("0F 85"), site[9..11]);
        assert_eq!(known.skip, known.back + 6 + u32_at(&site, 11));
        assert_eq!(known.skip, known.checks[4].0 + 2);
    }

    #[test]
    fn on_the_expected_bytes_the_routine_is_written_first_and_then_the_nine_site_bytes_in_one_write()
     {
        for image in [IMAGE, 134217728] {
            let known = PredatorSelf::KNOWN;
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), known.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + known.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(PredatorSelf::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(known.code(image, PAGE), game.writes[0].1);
            let jump = &game.writes[1].1;
            assert_eq!(9, jump.len());
            assert_eq!(233, jump[0]);
            assert_eq!(PAGE, (image + known.site + 5).wrapping_add(u32_at(jump, 1)));
            assert_eq!(h("90909090"), jump[5..]);
            let site = known.site as usize;
            for (i, b) in before.iter().enumerate() {
                if i < site || i >= site + 9 {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for n in 1..=PredatorSelf::KNOWN.checks.len() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let (at, expected) = PredatorSelf::KNOWN.checks[n - 1];
                let i = at as usize + if last { h(expected).len() - 1 } else { 0 };
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    PredatorSelf::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn another_exe_and_an_unreadable_image_write_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; 2_300_000]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            PredatorSelf::KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        assert_eq!(0, other.allocated);
        let mut too_short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".into()),
            PredatorSelf::KNOWN.apply(&mut too_short)
        );
        let mut unknown_image = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            PredatorSelf::KNOWN.apply(&mut unknown_image)
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_site_keeps_its_bytes() {
        let at = IMAGE + PredatorSelf::KNOWN.site;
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
            let site = game.at(at, 9);
            assert_eq!(Err(why.to_string()), PredatorSelf::KNOWN.apply(game));
            assert_eq!(site, game.at(at, 9));
        }
        assert!(no_page.writes.is_empty());
        assert!(no_routine.writes.is_empty());
        assert_eq!(
            vec![PAGE],
            no_jump.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
    }
}
