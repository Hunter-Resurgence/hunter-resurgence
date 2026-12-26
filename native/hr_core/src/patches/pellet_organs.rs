use crate::game::{Game, Outcome, check_all, d, h};

/// A shotgun round's later pellets that find the animal's hit record of the shot merge their organ names and damage into it, but never their organ ids, so the Confirm kill screen drew only the first pellet's organs while the Hits: line named them all.
/// The instruction pair that stores the merged damage is pointed at a small routine in a page of the game's memory: it runs the two replaced instructions, then appends to the record's organ ids every organ id of the later pellet
/// that the record does not hold yet, in the pellet's order, with the game's own vector append, and goes back. What changes is the Confirm kill screen and the organ list of a wounded animal that the other players receive; the text, the damage and the hit event are the same.
/// The routine's jump and call are relative; every place is checked before anything is written.
pub struct PelletOrgans {
    /// Offset from the image base of the eight bytes replaced by a jump to the routine and filler.
    pub site: u32,
    /// Offset of the game's code after the replaced bytes, where the routine jumps back.
    pub back: u32,
    /// Offset of the game's vector append, which the routine calls (value pointer in eax, vector in edi).
    pub push: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl PelletOrgans {
    pub const KNOWN: Self = Self {
        site: 2436699,
        back: 2436707,
        push: 2906864,
        checks: &[
            // the pellet's hit copy lies at the same place of the frame as the one the routine reads its organ ids from
            (2434777, "8D 84 24 C4 00 00 00 8B F9 50"),
            // the record's address and offset in registers, the frame's damage slot, the replaced bytes, the game's code after them and the compare that sets the flags
            (
                2436670,
                "8B 44 24 1C 8B 88 54 13 00 00 8B 54 24 18 F3 0F 10 84 24 D8 00 00 00 F3 0F 58 44 11 14 8D 44 11 14 F3 0F 11 00 C6 84 24 58 02 00 00 00 C7 44 24 68 0F 00 00 00 C7 44 24 64 00 00 00 00 C6 44 24 54 00 39 BC 24 84 00 00 00",
            ),
            // the pellet's organ id list: last and first
            (2436811, "8B 84 24 68 01 00 00 2B 84 24 64 01 00 00"),
            // a record's organ id list: first, last (the Confirm kill screen's own read)
            (
                725768,
                "8B 94 31 A4 00 00 00 2B 94 31 A0 00 00 00 8D 84 31 A0 00 00 00",
            ),
            // the game appends to a vector with the value pointer in eax and the vector in edi; its call target pins the append's offset
            (
                2224525,
                "8D 84 24 90 00 00 00 8D BC 24 0C 02 00 00 E8 50 69 0A 00",
            ),
            // the vector append itself: the registers it uses and the vector's layout
            (
                2906864,
                "56 8B F0 8B 47 04 3B F0 73 30 8B 0F 3B CE 77 2A 2B F1 C1 FE 02 3B 47 08 75 0C B9 01 00 00 00 8B C7 E8 CA 47 00 00 8B 47 04 85 C0 74 29 8B 0F 8B 14 B1 89 10 83 47 04 04 5E C3 3B 47 08 75 0C B9 01 00 00 00 8B C7 E8 A5 47 00 00 8B 47 04 85 C0 74 04 8B 0E 89 08 83 47 04 04 5E C3",
            ),
        ],
    };

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 69;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut code = Vec::with_capacity(Self::SIZE);
        // the replaced code: eax = the damage slot of the record, store the merged damage
        code.extend(h("8D441114 F30F1100"));
        // keep every register; edi = the record's organ id list (its distance from the damage slot is the difference of two distances in the checked bytes); esi = the pellet's first organ id (its frame slot plus the 32 bytes just pushed)
        code.extend(h("60 8DB88C000000 8BB424 84010000"));
        // until the pellet's last organ id (the frame slot plus 32): load the id, look for it among the record's ids (first and last are read again after every append)
        code.extend(h(
            "3BB424 88010000 7320 8B06 8B0F 8B5704 3BCA 7309 3901 740C 83C104 EBF3",
        ));
        // not found: append it with the game's own append (the value is the pellet's own slot, so the append never reads from the vector it grows), then the next id
        code.extend(h("8BC6 E8"));
        code.extend(d(image
            .wrapping_add(self.push)
            .wrapping_sub(page.wrapping_add(58))));
        code.extend(h("83C604 EBD7"));
        // restore the registers (eax is the damage slot again) and go back
        code.extend(h("61 E9"));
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
        // after the routine, in one write: jmp to the page, then three filler bytes
        let site = image.wrapping_add(self.site);
        let mut jump = h("E9");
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

    fn u(bytes: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(bytes[at..at + 4].try_into().unwrap())
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 3_000_000];
        for (at, expected) in PelletOrgans::KNOWN.checks {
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
        for (image, page, call, back) in [
            (4194304u32, 67108864u32, "B65A6CFC", "1E2E65FC"),
            (134217728, 67108864, "B65A2C04", "1E2E2504"),
            (4194304, 83886080, "B65A6CFB", "1E2E65FB"),
            (4194304, 268435456, "B65A6CF0", "1E2E65F0"),
        ] {
            let code = PelletOrgans::KNOWN.code(image, page);
            assert_eq!(PelletOrgans::SIZE, code.len());
            assert_eq!(
                format!(
                    "8D441114F30F1100608DB88C0000008BB424840100003BB4248801000073208B068B0F8B57043BCA73093901740C83C104EBF38BC6E8{call}83C604EBD761E9{back}"
                ),
                hex(&code)
            );
        }
    }

    #[test]
    fn the_routine_decodes_to_whole_instructions() {
        for (image, page) in [(IMAGE, PAGE), (134217728u32, 16777216u32)] {
            let code = PelletOrgans::KNOWN.code(image, page);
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
    fn the_routine_replays_the_replaced_code_and_its_short_jumps_land_where_they_should() {
        let known = PelletOrgans::KNOWN;
        let code = known.code(0, 0);
        let block = h(known.checks[1].1);
        let site = (known.site - known.checks[1].0) as usize;
        assert_eq!(block[site..site + 8], code[..8]);
        let to = |at: usize| (at as i32 + 1 + code[at] as i8 as i32) as usize;
        assert_eq!(63, to(30));
        assert_eq!(51, to(41));
        assert_eq!(58, to(45));
        assert_eq!(38, to(50));
        assert_eq!(22, to(62));
        assert_eq!(97, code[63]);
        assert_eq!(233, code[64]);
        assert_eq!(96, code[8]);
    }

    #[test]
    fn the_real_offsets_and_displacements_are_where_the_checked_bytes_show_them() {
        let known = PelletOrgans::KNOWN;
        let block = h(known.checks[1].1);
        let site = (known.site - known.checks[1].0) as usize;
        assert_eq!(h("8D 44 11 14 F3 0F 11 00"), block[site..site + 8]);
        assert_eq!(known.site + 8, known.back);
        assert_eq!(h("C6 84 24 58 02 00 00 00"), block[site + 8..site + 16]);
        let call = h(known.checks[4].1);
        assert_eq!(
            known.push,
            (known.checks[4].0 + 19).wrapping_add(u(&call, 15))
        );
        assert_eq!(known.push, known.checks[5].0);
        let record = h(known.checks[3].1);
        let first = u(&record, 10);
        let damage = block[site + 3] as u32;
        let code = known.code(0, 0);
        assert_eq!(first, u(&record, 17));
        assert_eq!(first - damage, u(&code, 11));
        assert_eq!(first + 4, u(&record, 3));
        assert_eq!(4, code[37]);
        let pellet = h(known.checks[2].1);
        assert_eq!(u(&pellet, 10) + 32, u(&code, 18));
        assert_eq!(u(&pellet, 3) + 32, u(&code, 25));
        assert_eq!(u(&pellet, 10), u(&h(known.checks[0].1), 3) + first);
    }

    #[test]
    fn on_the_expected_bytes_the_routine_is_written_first_and_then_the_eight_site_bytes_in_one_write()
     {
        for image in [IMAGE, 134217728] {
            let known = PelletOrgans::KNOWN;
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), known.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + known.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(PelletOrgans::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(known.code(image, PAGE), game.writes[0].1);
            let jump = game.writes[1].1.clone();
            assert_eq!(8, jump.len());
            assert_eq!(233, jump[0]);
            assert_eq!(PAGE, (image + known.site + 5).wrapping_add(u(&jump, 1)));
            assert_eq!(h("909090"), jump[5..]);
            for i in 0..before.len() {
                if i < known.site as usize || i >= known.site as usize + 8 {
                    assert_eq!(before[i], game.memory[i]);
                }
            }
            assert_eq!(
                image + known.back,
                (PAGE + PelletOrgans::SIZE as u32)
                    .wrapping_add(u(&game.page_memory, PelletOrgans::SIZE - 4))
            );
            assert_eq!(
                image + known.push,
                (PAGE + 58).wrapping_add(u(&game.page_memory, 54))
            );
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for (n, (at, expected)) in PelletOrgans::KNOWN.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let i = *at as usize + if last { h(expected).len() - 1 } else { 0 };
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    PelletOrgans::KNOWN.apply(&mut game)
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
            PelletOrgans::KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        assert_eq!(0, other.allocated);
        let mut too_short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".to_string()),
            PelletOrgans::KNOWN.apply(&mut too_short)
        );
        let mut unknown = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            PelletOrgans::KNOWN.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_site_keeps_its_bytes() {
        let site = IMAGE + PelletOrgans::KNOWN.site;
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
            let before = game.at(site, 8);
            assert_eq!(Err(why.to_string()), PelletOrgans::KNOWN.apply(game));
            assert_eq!(before, game.at(site, 8));
        }
        assert!(no_page.writes.is_empty());
        assert!(no_routine.writes.is_empty());
        assert_eq!(
            vec![PAGE],
            no_jump.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
        assert_eq!(
            PelletOrgans::KNOWN.code(IMAGE, PAGE),
            no_jump.page_memory[..PelletOrgans::SIZE]
        );
        assert_eq!(h("8D 44 11 14 F3 0F 11 00"), no_jump.at(site, 8));
    }
}
