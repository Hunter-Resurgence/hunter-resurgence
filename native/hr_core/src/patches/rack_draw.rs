use crate::game::{Game, Outcome, check_all, d, h};

/// A trophy animal's rack is built from the trophy's seed, but the normal random generator behind one value of that build keeps the second value of each pair for the next build of the same species,
/// and the game never drops it on reseeding: every second build got the previous animal's value, so the same trophy could show different racks on the wall mount, the full-body mount and in the hunt.
/// The instructions that load that generator are pointed at a small routine in a page of the game's memory that drops the kept value, runs the two replaced instructions and goes on,
/// so every build draws the first value of its own seed. The routine's jump is relative; every place is checked before anything is written.
/// That value sets the rotations of tines and horns, and so the three spreads; points, lengths, circumferences, volume and weight never depended on it, and the moose's rack does not use it.
pub struct RackDraw {
    /// Offset from the image base of the nine bytes replaced by a jump to the routine and filler.
    pub site: u32,
    /// Offset of the game's code after the replaced bytes, where the routine jumps back.
    pub back: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl RackDraw {
    pub const KNOWN: Self = Self {
        site: 2309996,
        back: 2310005,
        checks: &[
            // the build reseeds the generator of the species record in the same stack slot
            (
                2308421,
                "8B 44 24 34 05 F0 05 00 00 C7 44 24 24 FF FF FF 7F 89 54 24 28 8D 54 24 24 52 50 E8 1B 05 0A 00",
            ),
            // the replaced bytes (the species record, then its generator), then the draw call
            (
                2309996,
                "8B 44 24 34 05 B8 05 00 00 DE C9 D9 5C 24 40 E8 40 8F 06 00",
            ),
            // the draw function: the distribution lies in the generator, and it makes the pair
            (
                2739919,
                "56 57 8D 70 38 8D 78 08 F2 0F 11 44 24 08 E8 CE 6C 03 00",
            ),
            // the pair maker uses the kept second value when the flag in the distribution is set
            (2964400, "51 80 7F 28 00 75 66"),
            // it sets the flag after making a pair and clears it when it hands out the kept value
            (2964503, "C6 47 28 01 EB 04 C6 47 28 00 80 7F 28 00"),
        ],
    };

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 21;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut code = Vec::with_capacity(Self::SIZE);
        // load the species record (replaced code); clear the flag that says a second value is kept (its distance from the record is the sum of three distances in the checked bytes)
        code.extend(h("8B442434 C680E805000000"));
        // load the generator (the rest of the replaced code), and go back
        code.extend(h("05B8050000 E9"));
        code.extend(d(image
            .wrapping_add(self.back)
            .wrapping_sub(page.wrapping_add(Self::SIZE as u32))));
        code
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

    fn u(bytes: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(bytes[at..at + 4].try_into().unwrap())
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 3_000_000];
        for (at, expected) in RackDraw::KNOWN.checks {
            let b = h(expected);
            memory[*at as usize..*at as usize + b.len()].copy_from_slice(&b);
        }
        FakeGame::new(image, memory)
    }

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    #[test]
    fn the_routine_is_the_expected_bytes_at_any_base() {
        for (image, page, back) in [
            (4194304u32, 67108864u32, "603F63FC"),
            (4194304, 83886080, "603F63FB"),
            (4194304, 268435456, "603F63F0"),
            (134217728, 67108864, "603F2304"),
            (134217728, 16777216, "603F2307"),
        ] {
            let code = RackDraw::KNOWN.code(image, page);
            assert_eq!(RackDraw::SIZE, code.len());
            assert_eq!(
                format!("8B442434C680E80500000005B8050000E9{back}"),
                hex(&code)
            );
        }
    }

    #[test]
    fn the_routine_decodes_to_whole_instructions() {
        for (image, page) in [(IMAGE, PAGE), (134217728u32, 16777216u32)] {
            let code = RackDraw::KNOWN.code(image, page);
            let mut decoder =
                iced_x86::Decoder::with_ip(32, &code, page as u64, iced_x86::DecoderOptions::NONE);
            let mut end = 0;
            while decoder.can_decode() {
                let i = decoder.decode();
                assert!(!i.is_invalid());
                end = decoder.position();
            }
            assert_eq!(code.len(), end);
        }
    }

    #[test]
    fn the_routine_replays_the_replaced_code_and_clears_the_flag_at_the_sum_of_the_checked_distances()
     {
        let known = RackDraw::KNOWN;
        let code = known.code(0, 0);
        let site = h(known.checks[1].1);
        assert_eq!(site[..4], code[..4]);
        assert_eq!(site[4..9], code[11..16]);
        let generator = u(&site, 5);
        let distribution = h(known.checks[2].1)[7] as u32;
        let flag = h(known.checks[3].1)[3];
        assert_eq!(h("C680"), code[4..6]);
        assert_eq!(generator + distribution + flag as u32, u(&code, 6));
        assert_eq!(0, code[10]);
        assert_eq!(flag, h(known.checks[4].1)[2]);
        assert_eq!(flag, h(known.checks[4].1)[8]);
        assert_eq!(site[3], h(known.checks[0].1)[3]);
        assert_eq!(233, code[16]);
    }

    #[test]
    fn the_real_offsets_are_where_the_checked_bytes_show_them() {
        let known = RackDraw::KNOWN;
        assert_eq!(known.site, known.checks[1].0);
        assert_eq!(known.site + 9, known.back);
    }

    #[test]
    fn the_five_checked_places_are_one_chain_of_calls_and_jumps() {
        let c: Vec<(u32, Vec<u8>)> = RackDraw::KNOWN
            .checks
            .iter()
            .map(|(a, e)| (*a, h(e)))
            .collect();
        assert_eq!(232, c[1].1[15]);
        assert_eq!(c[2].0 - 15, (c[1].0 + 20).wrapping_add(u(&c[1].1, 16)));
        assert_eq!(232, c[2].1[14]);
        assert_eq!(c[3].0, (c[2].0 + 19).wrapping_add(u(&c[2].1, 15)));
        assert_eq!(117, c[3].1[5]);
        assert_eq!(c[4].0 + 6, c[3].0 + 7 + c[3].1[6] as u32);
        assert_eq!(h("C6 47 28 00"), c[4].1[6..10]);
    }

    #[test]
    fn on_the_expected_bytes_the_routine_is_written_first_and_then_the_nine_site_bytes_in_one_write()
     {
        for image in [IMAGE, 134217728] {
            let known = RackDraw::KNOWN;
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), known.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + known.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(RackDraw::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(known.code(image, PAGE), game.writes[0].1);
            let jump = game.writes[1].1.clone();
            assert_eq!(9, jump.len());
            assert_eq!(233, jump[0]);
            assert_eq!(PAGE, (image + known.site + 5).wrapping_add(u(&jump, 1)));
            assert_eq!(h("90909090"), jump[5..]);
            for i in 0..before.len() {
                if i < known.site as usize || i >= known.site as usize + 9 {
                    assert_eq!(before[i], game.memory[i]);
                }
            }
            assert_eq!(
                image + known.back,
                (PAGE + RackDraw::SIZE as u32)
                    .wrapping_add(u(&game.page_memory, RackDraw::SIZE - 4))
            );
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for (n, (at, expected)) in RackDraw::KNOWN.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let i = *at as usize + if last { h(expected).len() - 1 } else { 0 };
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    RackDraw::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn another_exe_and_an_unreadable_image_write_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; 3_000_000]);
        assert_eq!(
            Err("check 1 holds other values".to_string()),
            RackDraw::KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        assert_eq!(0, other.allocated);
        let mut too_short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".to_string()),
            RackDraw::KNOWN.apply(&mut too_short)
        );
        assert!(too_short.writes.is_empty());
        assert_eq!(0, too_short.allocated);
        let mut unknown = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            RackDraw::KNOWN.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_site_keeps_its_bytes() {
        let site = IMAGE + RackDraw::KNOWN.site;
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
            let before = game.at(site, 9);
            assert_eq!(Err(why.to_string()), RackDraw::KNOWN.apply(game));
            assert_eq!(before, game.at(site, 9));
        }
        assert!(no_page.writes.is_empty());
        assert!(no_routine.writes.is_empty());
        assert_eq!(
            vec![PAGE],
            no_jump.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
        assert_eq!(
            RackDraw::KNOWN.code(IMAGE, PAGE),
            no_jump.page_memory[..RackDraw::SIZE]
        );
        assert_eq!(h("8B 44 24 34 05 B8 05 00 00"), no_jump.at(site, 9));
    }
}
