use crate::game::{Game, Outcome, check_all, d, h};

/// A vehicle placed away from a lodge or tent started with an empty tank (#1657): the game gives a placed car the fuel byte its vehicle item holds, and that byte is 0 because the item is created before any fuel row is counted.
/// The 12 bytes of the car's start that copy the item's byte are pointed at a routine: for a car of the local player it takes the game's own total of fuel units for the car's item (the function the lodge refill uses, at most 100),
/// so such a car starts with what the lodge would give it; every other car, and a game with no network object or manager, runs the replaced copy as before.
/// Every value is checked before anything is written, then the routine is written and the site is pointed at it in one write.
/// The server cannot fill the tank by the order of its rows: the game loads a hunt's items sorted by kind, so the vehicle item is always created first.
#[derive(Debug, Clone, Copy)]
pub struct SpawnFuel {
    /// Offset of the 12 bytes that copy the item's fuel byte into the car; they are replaced by a jump to the routine and filler.
    pub site: u32,
    /// Offset of the game's code after the 12 bytes, where the routine jumps back.
    pub back: u32,
    /// Offset of the game's function that totals the fuel units of an item's owner (the item in `eax`, the total in `al`).
    pub calculate: u32,
    /// Offset of the game's network object pointer.
    pub network: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl SpawnFuel {
    pub const KNOWN: Self = Self {
        site: 455983,
        back: 455995,
        calculate: 1047792,
        network: 16310268,
        checks: &[
            // the start of the car's start function (the car is kept in one register for the whole function)
            (455808, "55 8B EC 83 E4 F8 53 55 56 57 8B F1"),
            // the owner's guid (offset 5180 of the car) goes to the player lookup; the shared count read after the site comes from there
            (
                455878,
                "8B BE 3C 14 00 00 E8 2F 4A 2C 00 8B 68 04 8B 08 85 ED",
            ),
            // the search of the owner's character's inventory (offset 5620, then 1092) for the item whose index (offset 272) is the car's (offset 5188); a miss jumps past the site; a hit leaves the item in ecx
            (
                455910,
                "85 C9 74 51 8B 89 F4 15 00 00 8B 89 44 04 00 00 8B 81 24 01 00 00 2B 81 20 01 00 00 33 D2 C1 F8 03 85 C0 74 30 8B B9 20 01 00 00 8B 0F 85 C9 74 0E 8B 99 10 01 00 00 3B 9E 44 14 00 00 74 0A 42 83 C7 08 3B D0 72 E4 EB 0C",
            ),
            // the replaced bytes (the item's fuel byte, at offset 364, into the car's, at offset 4688), then the release of the shared count that follows (the routine returns to its first instruction)
            (
                455983,
                "8A 89 6C 01 00 00 88 8E 50 12 00 00 85 ED 74 2C 8D 45 04 83 C9 FF F0 0F C1 08 75 20 8B 55 00 8B 42 04 8B CD FF D0 8D 4D 08 83 CA FF F0 0F C1 11 75 0A 8B 45 00 8B 50 08 8B CD FF D2",
            ),
            // the rest of the start function: what the routine and the call may change is loaded fresh before it is read
            (
                456043,
                "A1 @16311816 85 C0 75 0D 68 @10762532 E8 22 06 42 00 83 C4 04 8B 40 58 8B 08 8B 81 F4 15 00 00 F3 0F 10 86 88 12 00 00 F3 0F 5C 80 14 01 00 00 F3 0F 10 8E 84 12 00 00 F3 0F 5C 88 10 01 00 00 F3 0F 10 96 8C 12 00 00",
            ),
            // the total-fuel function, whole: the item's owner inventory (offset 152; none gives 0), the fuel units counted, at most 255, then at most 100
            (
                1047792,
                "8B 90 98 00 00 00 83 EC 0C 85 D2 74 3E B9 03 00 00 00 C7 44 24 04 FF 00 00 00 E8 E1 A8 2F 00 89 44 24 08 3D FF 00 00 00 8D 44 24 04 77 04 8D 44 24 08 8A 00 88 44 24 03 3C 64 B8 @10671185 77 04 8D 44 24 03 8A 00 83 C4 0C C3 32 C0 83 C4 0C C3",
            ),
            // the largest fuel the gauge holds (100)
            (10671185, "64"),
            // the sum of fuel units it calls, whole: it keeps the registers the car's start relies on
            (
                4171248,
                "83 EC 08 53 57 8D 79 13 C1 E7 04 8B 4C 17 04 2B 0C 17 03 FA 33 C0 C1 F9 02 33 DB 89 44 24 0C 85 C9 74 65 55 56 E8 26 2E C8 FF 8B 17 8B 0C 9A 8B 90 A8 00 00 00 69 C9 E0 00 00 00 8B 6C 0A 08 8D 74 0A 04 55 FF 15 @9806144 8B 46 09 89 44 24 10 8A 46 08 34 04 30 44 24 10 30 44 24 11 30 44 24 12 30 44 24 13 55 FF 15 @9806160 8B 57 04 2B 17 8B 4C 24 10 01 4C 24 14 43 C1 FA 02 3B DA 72 A3 8B 44 24 14 5E 5D 5F 5B 83 C4 08 C3",
            ),
            // the item manager lookup the sum calls
            (
                513088,
                "A1 @16311796 85 C0 75 0D 68 @10762532 E8 4D 27 41 00 83 C4 04 C3",
            ),
            // the lodge refill: the item by the car's index, the same total-fuel function, the result into the same field of the car
            (
                468049,
                "8B BB 44 14 00 00 E8 64 6A 38 00 85 C0 74 0B E8 8B D8 08 00 88 83 50 12 00 00",
            ),
            // the refill's test of that field (against 100)
            (468024, "80 BB 50 12 00 00 64 74 2A"),
            // the item lookup the refill uses, whole: the same search as the car's start
            (
                4165312,
                "8B 88 24 01 00 00 2B 88 20 01 00 00 33 D2 C1 F9 03 56 85 C9 74 20 8B B0 20 01 00 00 8D 64 24 00 8B 06 85 C0 74 08 39 B8 10 01 00 00 74 0A 42 83 C6 08 3B D1 72 EA 33 C0 5E C3",
            ),
            // the pick-up writes the car's field back to the item's byte (left as it is)
            (453823, "8A 85 50 12 00 00 88 81 6C 01 00 00"),
            // the game's own test of a car's owner in the car's update: the network object (its pointer is read first), the network manager (offset 32), its local player id (offset 416) against the car's owner id (offset 5180)
            // other players' cars are left out because the fuel list held for a remote owner is not numbered like this game's items. The test holds in single player too: a hunt starts with no car, and one comes only from a placement, when manager and id are set
            (
                461300,
                "A1 @16310268 3B C7 75 0D 68 @10762532 E8 99 F1 41 00 83 C4 04 8B 50 20 8B 82 A0 01 00 00 39 83 3C 14 00 00 75 21",
            ),
        ],
    };

    /// The 12 bytes of the game (the item's fuel byte into the car's field); the routine repeats them for every car that is not the local player's.
    pub const WAS: &'static str = "8A 89 6C 01 00 00 88 8E 50 12 00 00";

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 65;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let back = image.wrapping_add(self.back);
        cat(&[
            // eax = the network object; none: the old copy
            &h("A1"),
            &d(image.wrapping_add(self.network)),
            &h("85C0 7427"),
            // eax = the network manager; none: the old copy
            &h("8B40 20 85C0 7420"),
            // eax = the local player's id; not the car's owner id (esi is the car): the old copy
            &h("8B80 A0010000 3B86 3C140000 7512"),
            // the car is the local player's: eax = the item (ecx), the total of its owner's fuel units into the gauge, back to the game's code after the copy
            &h("8BC1 E8"),
            &d(image
                .wrapping_add(self.calculate)
                .wrapping_sub(page.wrapping_add(37))),
            &h("8886 50120000 E9"),
            &d(back.wrapping_sub(page.wrapping_add(48))),
            // the old copy, then back
            &h(Self::WAS),
            &h("E9"),
            &d(back.wrapping_sub(page.wrapping_add(Self::SIZE as u32))),
        ])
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
        // after the routine, in one write: jmp to the page, then seven filler bytes
        let site = image.wrapping_add(self.site);
        let jump = cat(&[
            &h("E9"),
            &d(page.wrapping_sub(site.wrapping_add(5))),
            &h("90909090909090"),
        ]);
        if game.write(site, &jump) {
            Ok(())
        } else {
            Err("the jump to the routine could not be written".into())
        }
    }
}

fn cat(parts: &[&[u8]]) -> Vec<u8> {
    parts.concat()
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;
    use iced_x86::{Decoder, DecoderOptions, Instruction};

    const KNOWN: SpawnFuel = SpawnFuel::KNOWN;
    const IMAGE_SIZE: usize = 11_000_000;
    const SIZE: u32 = SpawnFuel::SIZE as u32;

    fn hex(bytes: &[u8]) -> String {
        bytes.iter().map(|b| format!("{b:02X}")).collect()
    }

    fn u32_at(bytes: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(bytes[at..at + 4].try_into().unwrap())
    }

    // an image built from the real checks (the exe's size is past the last one)
    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0u8; IMAGE_SIZE];
        for (at, expected) in KNOWN.checks {
            let bytes = expect(expected, image);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_routine_is_the_expected_bytes_at_any_base_and_page() {
        // the absolute field and the call and the two jumps back, written out by hand for each image base and page (a page below the image gives a positive call, a page above it a negative one)
        for (image, page, network, call, back, back_old) in [
            (
                4194304u32,
                2097152u32,
                "A1FCDF3801",
                "CBFC2F00",
                "0BF52600",
                "FAF42600",
            ),
            (
                4194304,
                67108864,
                "A1FCDF3801",
                "CBFC4FFC",
                "0BF546FC",
                "FAF446FC",
            ),
            (
                134217728,
                67108864,
                "A1FCDFF808",
                "CBFC0F04",
                "0BF50604",
                "FAF40604",
            ),
            (
                4194304,
                268435456,
                "A1FCDF3801",
                "CBFC4FF0",
                "0BF546F0",
                "FAF446F0",
            ),
            (
                67108864,
                4194304,
                "A1FCDFF804",
                "CBFCCF03",
                "0BF5C603",
                "FAF4C603",
            ),
        ] {
            let code = KNOWN.code(image, page);
            assert_eq!(SpawnFuel::SIZE, code.len());
            assert_eq!(
                format!(
                    "{network}85C074278B402085C074208B80A00100003B863C14000075128BC1E8{call}888650120000E9{back}8A896C010000888E50120000E9{back_old}"
                ),
                hex(&code)
            );
        }
    }

    #[test]
    fn the_routine_relative_fields_land_on_the_checked_function_and_on_the_code_after_the_site_at_any_image_and_page()
     {
        for (image, page) in [
            (IMAGE, PAGE),
            (IMAGE, 2097152u32),
            (134217728, 67108864),
            (67108864, 4194304),
            (IMAGE, 3_000_000_000),
        ] {
            let code = KNOWN.code(image, page);
            // the call (at 37, after the move of the item into eax) lands on the total-fuel function the checks pin
            assert_eq!(h("E8"), code[32..33]);
            assert_eq!(
                image + KNOWN.checks[5].0,
                (page + 37).wrapping_add(u32_at(&code, 33))
            );
            // both ways back land on the code after the 12 bytes
            assert_eq!(
                image + KNOWN.back,
                (page + 48).wrapping_add(u32_at(&code, 44))
            );
            assert_eq!(
                image + KNOWN.back,
                (page + SIZE).wrapping_add(u32_at(&code, 61))
            );
            // the absolute field is the network object's pointer, the same one the checked owner test reads
            assert_eq!(image + KNOWN.network, u32_at(&code, 1));
        }
    }

    #[test]
    fn the_short_jumps_of_the_routine_all_land_on_the_old_copy_and_the_old_copy_is_the_replaced_bytes()
     {
        let code = KNOWN.code(IMAGE, PAGE);
        // each conditional jump (null network, null manager, not the local player's car) ends where the old copy starts, 48 bytes in
        for jump in [7usize, 14, 28] {
            assert_eq!(48, jump + 2 + code[jump + 1] as usize);
        }
        assert_eq!(0x74, code[7]);
        assert_eq!(0x74, code[14]);
        assert_eq!(0x75, code[28]);
        // the old copy is the checked replaced bytes
        assert_eq!(h(SpawnFuel::WAS), code[48..60]);
        assert_eq!(h(SpawnFuel::WAS), h(KNOWN.checks[3].1)[..12]);
        assert_eq!(0xE9, code[60]);
    }

    #[test]
    fn the_real_offsets_and_registers_are_where_the_checked_bytes_show_them() {
        let code = KNOWN.code(IMAGE, PAGE);
        let owner_test = expect(KNOWN.checks[13].1, IMAGE);
        // the site is the start of the fourth check, the replaced bytes; the code after them (where the routine returns) is the next instruction of that check
        assert_eq!(KNOWN.site, KNOWN.checks[3].0);
        assert_eq!(KNOWN.site + 12, KNOWN.back);
        assert_eq!(h("85 ED"), h(KNOWN.checks[3].1)[12..14]);
        // the total-fuel function and the network object are the checked ones: the function's own check starts there, the refill calls it (the call's target from its bytes), the owner test reads the pointer
        assert_eq!(KNOWN.calculate, KNOWN.checks[5].0);
        let refill = h(KNOWN.checks[9].1);
        assert_eq!(0xE8, refill[15]);
        assert_eq!(
            KNOWN.calculate,
            (KNOWN.checks[9].0 + 20).wrapping_add(u32_at(&refill, 16))
        );
        assert_eq!(
            format!("@{}", KNOWN.network),
            KNOWN.checks[13].1.split(' ').nth(1).unwrap()
        );
        assert_eq!(0xA1, owner_test[0]);
        assert_eq!(0xA1, code[0]);
        // the register moves: the car is in esi (check 1: mov esi,ecx; check 2 reads its owner id and check 3 its item index through it), the item in ecx (check 3 tests it, the replaced copy reads it)
        let start = h(KNOWN.checks[0].1);
        assert_eq!(h("8B F1"), start[start.len() - 2..]);
        assert_eq!(6, start[start.len() - 1] >> 3 & 7);
        let owner = h(KNOWN.checks[1].1);
        assert_eq!(6, owner[1] & 7);
        let was = h(SpawnFuel::WAS);
        assert_eq!(1, was[1] & 7); // a byte load from [ecx+364]: the item is in ecx
        assert_eq!(1, was[1] >> 3 & 7); // into cl
        assert_eq!(h("85 C9"), h(KNOWN.checks[2].1)[..2]);
        // the routine: mov eax,ecx (item), the owner id compared with [esi+owner offset] (the same displacement the checks use)
        assert_eq!(h("8B C1"), code[30..32]);
        assert_eq!(6, code[23] & 7); // cmp eax,[esi+...]: the car
        assert_eq!(owner[2..6], code[24..28]);
        let n = owner_test.len();
        assert_eq!(owner[2..6], owner_test[n - 6..n - 2]);
        // the game's own owner test: manager at 32 and local id at 416, the same displacements as in the routine
        let at = owner_test
            .windows(3)
            .position(|w| w == h("8B 50 20").as_slice())
            .unwrap();
        assert!(at > 0);
        assert_eq!(owner_test[at + 2], code[11]);
        assert_eq!(owner_test[at + 5..at + 9], code[18..22]);
        // the gauge store: the same field and the same base register as the replaced store, from al instead of cl
        assert_eq!(was[8..12], code[39..43]);
        assert_eq!(was[7] & 7, code[38] & 7);
        assert_eq!(0, code[38] >> 3 & 7);
        assert_eq!(1, was[7] >> 3 & 7);
        assert_eq!(0x88, code[37]);
        assert_eq!(was[6], code[37]);
        // the refill stores the same field from al too
        assert_eq!(h("88 83 50 12 00 00"), refill[20..26]);
        assert_eq!(was[8..12], refill[22..26]);
        // the clamp constant (the largest gauge value) the function compares with
        assert_eq!(100, h(KNOWN.checks[6].1)[0]);
        assert_eq!(100, h(KNOWN.checks[10].1)[6]);
    }

    #[test]
    fn on_the_expected_bytes_the_routine_is_written_first_and_then_the_twelve_site_bytes_in_one_write()
     {
        // the image above the page, and the page below the image
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864), (IMAGE, 2097152)] {
            let mut game = game(image);
            game.page_at = page;
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                vec![page, image + KNOWN.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(SpawnFuel::SIZE, game.allocated);
            assert_eq!(KNOWN.code(image, page), game.writes[0].1);
            // the site: jmp to the page, then seven filler bytes, ending where the replaced bytes ended
            let jump = &game.writes[1].1;
            assert_eq!(12, jump.len());
            assert_eq!(233, jump[0]);
            assert_eq!(page, (image + KNOWN.site + 5).wrapping_add(u32_at(jump, 1)));
            assert_eq!(h("90909090909090"), jump[5..]);
            // nothing but the site's twelve bytes changed in the image
            let site = KNOWN.site as usize;
            assert_eq!(before[..site], game.memory[..site]);
            assert_eq!(before[site + 12..], game.memory[site + 12..]);
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for (i, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let at = *at as usize
                    + if last {
                        expect(expected, IMAGE).len() - 1
                    } else {
                        0
                    };
                game.memory[at] = game.memory[at].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {} holds other values", i + 1)),
                    KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        for n in 1..=KNOWN.checks.len() {
            let mut checks = KNOWN.checks.to_vec();
            checks[n - 1] = (IMAGE_SIZE as u32 - 1, "00 00 00 00");
            let patch = SpawnFuel {
                checks: Box::leak(checks.into_boxed_slice()),
                ..KNOWN
            };
            let mut game = game(IMAGE);
            assert_eq!(
                Err(format!("check {n} could not be read")),
                patch.apply(&mut game)
            );
            assert!(game.writes.is_empty());
        }
        let mut unknown_image = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            KNOWN.apply(&mut unknown_image)
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_site_keeps_its_bytes() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_jump = game(IMAGE);
        no_jump.writes_allowed = 1; // the routine is written, the site is not
        for (game, why) in [
            (&mut no_page, "no memory could be allocated in the game"),
            (&mut no_routine, "the routine could not be written"),
            (&mut no_jump, "the jump to the routine could not be written"),
        ] {
            assert_eq!(Err(why.to_string()), KNOWN.apply(game));
            assert_eq!(h(SpawnFuel::WAS), game.at(IMAGE + KNOWN.site, 12));
        }
        assert!(no_page.writes.is_empty());
        assert!(no_routine.writes.is_empty());
        assert_eq!(
            vec![PAGE],
            no_jump.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );

        // a second application finds the jump and writes nothing more
        let mut twice = game(IMAGE);
        assert_eq!(Ok(()), KNOWN.apply(&mut twice));
        assert_eq!(
            Err("check 4 holds other values".to_string()),
            KNOWN.apply(&mut twice)
        );
        assert_eq!(2, twice.writes.len());
    }

    #[test]
    fn the_routine_decodes_to_valid_instructions_to_its_end() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864)] {
            let code = KNOWN.code(image, page);
            let mut decoder = Decoder::with_ip(32, &code, page as u64, DecoderOptions::NONE);
            let mut instruction = Instruction::default();
            while decoder.can_decode() {
                decoder.decode_out(&mut instruction);
                assert!(
                    !instruction.is_invalid(),
                    "invalid at {:#x}",
                    instruction.ip()
                );
            }
            assert_eq!(code.len(), decoder.position());
        }
    }
}
