use crate::game::{Game, Outcome, check_all, d, h};

/// While a dog carries a bird to its owner, its bird pointer can become empty while the retrieve action is still in its carry step (a confirm kill of that bird is one way); when the dog is stuck, that step moves the bird into the dog's mouth with no check, and the game closed with an access violation.
/// The two instructions that load the bird and its character are pointed at a routine in a page of the game's memory, which moves the bird as before when the dog has a bird and the bird has a character, and otherwise skips the move and goes on to the game's reset of the stuck timer.
/// The routine keeps every register but the one the replaced instructions load, and the stack; its jumps are relative, so it is built for any base.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
/// The step takes a dog as stuck when it got no closer for 3 s, moves it 10 m toward the player and gives it the bird; a confirm kill from any player's game can have cleared that bird.
#[derive(Debug, Clone, Copy)]
pub struct EmptyFetch {
    pub site: u32,
    pub back: u32,
    pub skip: u32,
    pub character: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl EmptyFetch {
    pub const KNOWN: Self = Self {
        site: 3765498,
        back: 3765507,
        skip: 3765519,
        character: 2473728,
        checks: &[
            // the dog's animal record and the dog data getter
            (3765303, "8B 8B 74 04 00 00 E8 1E 61 EC FF"),
            // the bird pointer is the dog data's field
            (3765322, "8B 80 A0 00 00 00"),
            // the bird is stored on the stack
            (3765361, "89 44 24 1C"),
            // the call before the site
            (3765493, "E8 66 48 30 00"),
            // the replaced bytes, the bird's move through its table, and the stuck timer reset the routine skips to
            (
                3765498,
                "8B 44 24 1C E8 FD 49 EC FF 8B 10 8B 52 74 8B CE 51 8B C8 FF D2 8B 44 24 24 0F 57 C0 F3 0F 11 80 B0 00 00 00",
            ),
            // the function that returns the character
            (
                2473728,
                "8B 80 6C 12 00 00 85 C0 74 0D 8B 40 0C 85 C0 74 06 05 4C FF FF FF C3 33 C0 C3",
            ),
        ],
    };

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 27;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = Vec::with_capacity(Self::SIZE);
        // load the bird (replaced code); with no bird, go to the skip
        c.extend(h("8B44241C 85C0 740E"));
        // the call to the character function (replaced code); with no character, go to the skip
        c.extend(h("E8"));
        c.extend(d(image
            .wrapping_add(self.character)
            .wrapping_sub(page.wrapping_add(13))));
        c.extend(h("85C0 7405"));
        // a bird with a character: back to the bird's move
        c.extend(h("E9"));
        c.extend(d(image
            .wrapping_add(self.back)
            .wrapping_sub(page.wrapping_add(22))));
        // nothing to move: the timer reset
        c.extend(h("E9"));
        c.extend(d(image
            .wrapping_add(self.skip)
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
    use crate::game::expect;
    use crate::patches::dog_answer::DogAnswer;

    fn u32_at(b: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 3_800_000];
        for (at, expected) in EmptyFetch::KNOWN.checks {
            let e = h(expected);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_routine_is_the_expected_bytes_at_any_base() {
        for (image, page, character, back, skip) in [
            (4194304, 67108864, "F3BE65FC", "ED7479FC", "F47479FC"),
            (134217728, 67108864, "F3BE2504", "ED743904", "F4743904"),
            (4194304, 83886080, "F3BE65FB", "ED7479FB", "F47479FB"),
            (4194304, 268435456, "F3BE65F0", "ED7479F0", "F47479F0"),
        ] {
            let code = EmptyFetch::KNOWN.code(image, page);
            assert_eq!(EmptyFetch::SIZE, code.len());
            assert_eq!(
                format!("8B44241C85C0740EE8{character}85C07405E9{back}E9{skip}"),
                hex(&code)
            );
        }
    }

    #[test]
    fn the_routine_decodes_to_valid_instructions_ending_at_its_end() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864)] {
            let code = EmptyFetch::KNOWN.code(image, page);
            let mut decoder =
                iced_x86::Decoder::with_ip(32, &code, page as u64, iced_x86::DecoderOptions::NONE);
            while decoder.can_decode() {
                assert!(!decoder.decode().is_invalid());
            }
            assert_eq!(EmptyFetch::SIZE, decoder.position());
        }
    }

    #[test]
    fn the_routine_replays_the_replaced_code_and_its_short_jumps_land_on_the_jump_to_the_timer_reset()
     {
        let known = EmptyFetch::KNOWN;
        let code = known.code(0, 0);
        let site = h(known.checks[4].1);
        assert_eq!(site[..4], code[..4]);
        assert_eq!(site[4], code[8]);
        assert_eq!(22, 8 + code[7] as usize);
        assert_eq!(22, 17 + code[16] as usize);
        assert_eq!(233, code[22]);
        assert_eq!(233, code[17]);
    }

    #[test]
    fn the_real_offsets_are_where_the_checked_bytes_show_them() {
        let known = EmptyFetch::KNOWN;
        let site = h(known.checks[4].1);
        assert_eq!(known.site, known.checks[4].0);
        assert_eq!(h("8B 44 24 1C E8"), site[..5]);
        assert_eq!(
            known.character,
            (known.site + 9).wrapping_add(u32_at(&site, 5))
        );
        assert_eq!(known.character, known.checks[5].0);
        assert_eq!(known.site + 9, known.back);
        assert_eq!(h("8B 10"), site[9..11]);
        assert_eq!(known.site + 21, known.skip);
        assert_eq!(h("8B 44 24 24 0F 57 C0"), site[21..28]);
        assert_eq!(known.site, known.checks[3].0 + 5);
    }

    #[test]
    fn the_checks_do_not_collide_with_the_dog_answer_patch_which_writes_the_same_function() {
        // the dog answer patch changes the target of one call: the four bytes after its opcode
        let (from, to) = (DogAnswer::KNOWN.site + 1, DogAnswer::KNOWN.site + 5);
        for (at, expected) in EmptyFetch::KNOWN.checks {
            assert!(!(*at < to && from < at + h(expected).len() as u32));
        }
        for (at, expected) in DogAnswer::KNOWN.checks {
            assert!(
                !(*at < EmptyFetch::KNOWN.site + 9
                    && EmptyFetch::KNOWN.site < at + expect(expected, IMAGE).len() as u32)
            );
        }
        let mut game = game(IMAGE);
        for (at, expected) in DogAnswer::KNOWN.checks {
            let e = expect(expected, IMAGE);
            game.memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        assert_eq!(Ok(()), DogAnswer::KNOWN.apply(&mut game));
        assert_eq!(Ok(()), EmptyFetch::KNOWN.apply(&mut game));
    }

    #[test]
    fn on_the_expected_bytes_the_routine_is_written_first_and_then_the_nine_site_bytes_in_one_write()
     {
        for image in [IMAGE, 134217728] {
            let known = EmptyFetch::KNOWN;
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), known.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + known.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(EmptyFetch::SIZE, game.allocated);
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
        for n in 1..=EmptyFetch::KNOWN.checks.len() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let (at, expected) = EmptyFetch::KNOWN.checks[n - 1];
                let i = at as usize + if last { h(expected).len() - 1 } else { 0 };
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    EmptyFetch::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn another_exe_and_an_unreadable_image_write_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; 3_800_000]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            EmptyFetch::KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        assert_eq!(0, other.allocated);
        let mut too_short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".into()),
            EmptyFetch::KNOWN.apply(&mut too_short)
        );
        let mut unknown_image = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            EmptyFetch::KNOWN.apply(&mut unknown_image)
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_site_keeps_its_bytes() {
        let at = IMAGE + EmptyFetch::KNOWN.site;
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
            assert_eq!(Err(why.to_string()), EmptyFetch::KNOWN.apply(game));
            assert_eq!(site, game.at(at, 9));
        }
        assert!(no_page.writes.is_empty());
        assert!(no_routine.writes.is_empty());
        // a failed final write leaves the routine present but not activated
        assert_eq!(
            vec![PAGE],
            no_jump.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
        assert_eq!(
            EmptyFetch::KNOWN.code(IMAGE, PAGE),
            no_jump.page_memory[..EmptyFetch::SIZE]
        );
    }
}
