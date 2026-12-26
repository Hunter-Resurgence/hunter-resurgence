use crate::game::{Game, Outcome, check_all, d, h};

/// The lodge count without a time limit (#1632): when a player asks to enter a copy of the trophy lodge that holds 3 players, the host's game asks every game of the session which lodge it is in and refuses every entry until all have answered,
/// and a game that left or was still loading kept the door closed for the rest of the session. The place where the host's game tests whether it is counting is pointed at a routine in a writable page: the first refused request is stamped with
/// `GetTickCount`, and a request 5 s or more after that stamp ends the count there and is judged with the answers received so far. The routine keeps every register and the flags the game's next jump reads.
/// Every value is checked before anything is written, the page is read back, and the place is written last.
#[derive(Debug, Clone, Copy)]
pub struct LodgeRecount {
    /// Offset of the 7 bytes replaced by a jump to the routine and filler: the test of the "counting" byte of the lodge manager.
    pub site: u32,
    /// Offset of the game's code after the replaced bytes, where the routine jumps back.
    pub back: u32,
    /// Offset of the exe's import of `GetTickCount`.
    pub tick: u32,
    /// Offset of its hint and name, which the import holds until the game runs.
    pub tick_name: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl LodgeRecount {
    pub const KNOWN: Self = Self {
        site: 347291,
        back: 347298,
        tick: 9806168,
        tick_name: 11835770,
        checks: &[
            // the start of the function that answers a request to enter: its frame, and the stack guard
            (347264, "55 8B EC 83 E4 F8 83 EC 7C A1"),
            // the manager is kept in esi; the byte is tested (the site); the instructions up to the jump that refuses (they leave the flags as the test set them)
            (
                347289,
                "8B F2 80 BE AA 00 00 00 00 57 89 74 24 14 89 5C 24 1C 89 4C 24 10 0F 85 08 03 00 00",
            ),
            // a count's start: the number of answers expected is stored
            (347833, "89 9F B0 00 00 00"),
            // the byte is set and the answer is a refusal, which the jump above lands on 7 bytes later
            (348086, "C6 87 AA 00 00 00 01 32 C0 5F 5E 5B"),
            // the answer handler: one fewer expected, and on the last one the byte is cleared
            (
                347056,
                "83 EC 10 FF 88 B0 00 00 00 53 56 57 8B F9 75 07 C6 80 AA 00 00 00 00",
            ),
        ],
    };

    /// The stamp's place: the page's last word, aligned.
    pub const CELL: u32 = 96;
    /// The size of the whole page.
    pub const SIZE: usize = 100;
    /// The wait in milliseconds.
    /// The price: when a game of a player in a lodge answers after the wait, the next entry is judged once on a count that can forget the other lodges. Rare, as late answers come from loading games that name no lodge.
    pub const LIMIT: u32 = 5000;

    /// The routine and its stamp for an image loaded at `image`, written at `page`. The stamp starts at 0 (no refused request yet).
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let cell = d(page.wrapping_add(Self::CELL));
        cat(&[
            // the replaced test; the game is not counting: go to the reset
            &h("80BEAA00000000 7446"),
            // counting: keep eax, ecx, edx; eax = GetTickCount()
            &h("505152 FF15"),
            &d(image.wrapping_add(self.tick)),
            // no stamp yet (the first refused request): stamp it and go to the end
            &h("833D"),
            &cell,
            &h("00 7507 A3"),
            &cell,
            &h("EB1E"),
            // a stamp: the time since it is under the limit, go to the end
            &h("2B05"),
            &cell,
            &h("3D"),
            &d(Self::LIMIT),
            &h("7211"),
            // the time is up: the stamp back to 0 and the game is no longer counting
            &h("C705"),
            &cell,
            &h("00000000 C686AA00000000"),
            // the end: the registers back, the test again on the byte as it is now (what the game's next jump reads), and back into the game
            &h("5A5958 80BEAA00000000 E9"),
            &d(image
                .wrapping_add(self.back)
                .wrapping_sub(page.wrapping_add(79))),
            // not counting: the stamp back to 0; the flags are those of the first test; back into the game
            &h("C705"),
            &cell,
            &h("00000000 E9"),
            &d(image
                .wrapping_add(self.back)
                .wrapping_sub(page.wrapping_add(94))),
            // filler up to the stamp, then the stamp
            &h("CCCC"),
            &d(0),
        ])
    }

    /// Checks every place, then writes the page and points the site at it; nothing is written unless every check passed, and until the site is written no code points at the page.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let imports: [(u32, Vec<u8>, &str); 2] = [
            (
                self.tick,
                d(self.tick_name).to_vec(),
                "the import of GetTickCount",
            ),
            (
                self.tick_name.wrapping_add(2),
                b"GetTickCount\0".to_vec(),
                "the name of GetTickCount",
            ),
        ];
        for (at, expected, what) in imports {
            let Some(found) = game.read(image.wrapping_add(at), expected.len()) else {
                return Err("the game's memory could not be read".into());
            };
            if found != expected {
                return Err(format!("other values in {what}"));
            }
        }
        let page = game.allocate(Self::SIZE, true);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        let code = self.code(image, page);
        if !game.write(page, &code) {
            return Err("the routine could not be written".into());
        }
        if game.read(page, code.len()).as_deref() != Some(code.as_slice()) {
            return Err("the routine reads back otherwise".into());
        }
        // after the routine, in one write: jmp to the page, then two filler bytes
        let site = image.wrapping_add(self.site);
        let jump = cat(&[
            &h("E9"),
            &d(page.wrapping_sub(site.wrapping_add(5))),
            &h("9090"),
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
    use iced_x86::{Decoder, DecoderOptions, Instruction};

    const KNOWN: LodgeRecount = LodgeRecount::KNOWN;

    fn hex(bytes: &[u8]) -> String {
        bytes.iter().map(|b| format!("{b:02X}")).collect()
    }

    fn i32_at(bytes: &[u8], at: usize) -> i32 {
        i32::from_le_bytes(bytes[at..at + 4].try_into().unwrap())
    }

    // an image built from the real checks and the import's two places (the exe's size is past the last one)
    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0u8; 11_900_000];
        for (at, expected) in KNOWN.checks {
            let bytes = h(expected);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
        memory[KNOWN.tick as usize..KNOWN.tick as usize + 4].copy_from_slice(&d(KNOWN.tick_name));
        let name = b"GetTickCount\0";
        let at = KNOWN.tick_name as usize + 2;
        memory[at..at + name.len()].copy_from_slice(name);
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_routine_is_the_expected_bytes_at_any_base() {
        // the fields that depend on the image base and the page, written out by hand: the import's address, the stamp's address (five times), the two jumps back into the game
        for (image, page, tick, cell, back, idle_back) in [
            (
                4194304u32,
                67108864u32,
                "58A1D500",
                "60000004",
                "534C45FC",
                "444C45FC",
            ),
            (
                134217728, 67108864, "58A19508", "60000004", "534C0504", "444C0504",
            ),
            (
                4194304, 83886080, "58A1D500", "60000005", "534C45FB", "444C45FB",
            ),
            (
                4194304, 268435456, "58A1D500", "60000010", "534C45F0", "444C45F0",
            ),
        ] {
            let code = KNOWN.code(image, page);
            assert_eq!(LodgeRecount::SIZE, code.len());
            let expected = format!(
                "80BEAA00000000 7446 505152 FF15{tick}833D{cell}00 7507 A3{cell}EB1E 2B05{cell}3D88130000 7211 C705{cell}00000000 C686AA00000000 5A5958 80BEAA00000000 E9{back}C705{cell}00000000 E9{idle_back}CCCC 00000000"
            )
            .replace(' ', "");
            assert_eq!(expected, hex(&code));
        }
    }

    #[test]
    fn the_short_jumps_land_where_the_routine_is_laid_out() {
        let code = KNOWN.code(0, 0);
        // not counting: je to the reset; no stamp yet: jne to the time test; the stamp is written: jmp to the end; time not up: jb to the end
        assert_eq!(0x74, code[7]);
        assert_eq!(79, 9 + code[8] as usize);
        assert_eq!(0x75, code[25]);
        assert_eq!(34, 27 + code[26] as usize);
        assert_eq!(0xEB, code[32]);
        assert_eq!(64, 34 + code[33] as usize);
        assert_eq!(0x72, code[45]);
        assert_eq!(64, 47 + code[46] as usize);
        // the end restores the three registers (pop edx, ecx, eax), the reset is the instruction after the first jump back
        assert_eq!(h("5A5958"), code[64..67]);
        assert_eq!(233, code[74]);
        assert_eq!(h("C705"), code[79..81]);
        assert_eq!(233, code[89]);
        // the stamp is the page's last word, aligned, and the routine's own bytes end before it
        assert_eq!(LodgeRecount::CELL, 94 + 2);
        assert_eq!(LodgeRecount::SIZE, LodgeRecount::CELL as usize + 4);
        assert_eq!(h("CCCC"), code[94..96]);
        // the time test compares with the limit, in milliseconds
        assert_eq!(LodgeRecount::LIMIT as i32, i32_at(&code, 41));
        assert_eq!(5000, LodgeRecount::LIMIT);
    }

    #[test]
    fn the_real_offsets_are_where_the_checked_bytes_show_them() {
        // the site is the test of the byte, 2 bytes into the second check, and what the routine replays at its start and end
        let second = h(KNOWN.checks[1].1);
        assert_eq!(KNOWN.site, KNOWN.checks[1].0 + 2);
        let replaced = &second[2..9];
        let code = KNOWN.code(0, 0);
        assert_eq!(replaced, &code[..7]);
        assert_eq!(replaced, &code[67..74]);
        // the game goes on 7 bytes later, at the instructions that do not touch the flags, up to its jump that refuses
        assert_eq!(KNOWN.site + 7, KNOWN.back);
        let n = second.len();
        assert_eq!(h("0F 85"), second[n - 6..n - 4]);
        // that jump lands on the refusal that the third place sets (after the instruction that sets the byte)
        assert_eq!(
            KNOWN.checks[3].0 as i64 + 7,
            KNOWN.checks[1].0 as i64 + n as i64 + i32_at(&second, n - 4) as i64
        );
        // the byte is at the same offset (170) in the test, in the place that sets it and in the handler that clears it
        assert_eq!(170, i32_at(&second, 4));
        assert_eq!(170, i32_at(&h(KNOWN.checks[3].1), 2));
        assert_eq!(170, i32_at(&h(KNOWN.checks[4].1), 18));
        // the routine's own test uses it too
        assert_eq!(170, i32_at(&code, 2));
    }

    #[test]
    fn on_the_expected_bytes_the_routine_is_written_first_and_then_the_seven_site_bytes_in_one_write()
     {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + KNOWN.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(LodgeRecount::SIZE, game.allocated);
            // the stamp is in the page, which must be writable
            assert!(game.last_writable);
            assert_eq!(KNOWN.code(image, PAGE), game.writes[0].1);
            // the site: jmp to the page, then two filler bytes, ending where the replaced test ended
            let jump = &game.writes[1].1;
            assert_eq!(7, jump.len());
            assert_eq!(233, jump[0]);
            assert_eq!(
                PAGE,
                (image + KNOWN.site + 5)
                    .wrapping_add(u32::from_le_bytes(jump[1..5].try_into().unwrap()))
            );
            assert_eq!(h("9090"), jump[5..]);
            // nothing but the site's seven bytes changed in the image
            let site = KNOWN.site as usize;
            assert_eq!(before[..site], game.memory[..site]);
            assert_eq!(before[site + 7..], game.memory[site + 7..]);
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for (i, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let at = *at as usize + if last { h(expected).len() - 1 } else { 0 };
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
    fn another_import_in_the_slot_or_another_name_writes_nothing_at_all() {
        let mut slot = game(IMAGE);
        slot.memory[KNOWN.tick as usize] += 1;
        assert_eq!(
            Err("other values in the import of GetTickCount".to_string()),
            KNOWN.apply(&mut slot)
        );
        let mut name = game(IMAGE);
        name.memory[KNOWN.tick_name as usize + 2 + 11] += 1;
        assert_eq!(
            Err("other values in the name of GetTickCount".to_string()),
            KNOWN.apply(&mut name)
        );
        for game in [slot, name] {
            assert!(game.writes.is_empty());
            assert_eq!(0, game.allocated);
        }
    }

    #[test]
    fn another_exe_and_an_unreadable_image_write_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; 11_900_000]);
        assert_eq!(
            Err("check 1 holds other values".to_string()),
            KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        assert_eq!(0, other.allocated);
        let mut too_short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".to_string()),
            KNOWN.apply(&mut too_short)
        );
        let mut unknown_image = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            KNOWN.apply(&mut unknown_image)
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn no_memory_and_a_failed_or_lost_write_are_reported_and_the_site_keeps_its_bytes() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut lost = game(IMAGE);
        lost.lost = Some(0); // the routine's write reports success but does not land
        let mut no_jump = game(IMAGE);
        no_jump.writes_allowed = 1; // the routine is written, the site is not
        for (game, why) in [
            (&mut no_page, "no memory could be allocated in the game"),
            (&mut no_routine, "the routine could not be written"),
            (&mut lost, "the routine reads back otherwise"),
            (&mut no_jump, "the jump to the routine could not be written"),
        ] {
            let site = game.at(IMAGE + KNOWN.site, 7);
            assert_eq!(Err(why.to_string()), KNOWN.apply(game));
            assert_eq!(site, game.at(IMAGE + KNOWN.site, 7));
        }
        assert!(no_page.writes.is_empty());
        assert!(no_routine.writes.is_empty());
        assert_eq!(
            vec![PAGE],
            no_jump.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
    }

    #[test]
    fn the_routine_decodes_to_valid_instructions_up_to_its_filler() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864)] {
            let code = KNOWN.code(image, page);
            let routine = &code[..94];
            let mut decoder = Decoder::with_ip(32, routine, page as u64, DecoderOptions::NONE);
            let mut instruction = Instruction::default();
            while decoder.can_decode() {
                decoder.decode_out(&mut instruction);
                assert!(
                    !instruction.is_invalid(),
                    "invalid at {:#x}",
                    instruction.ip()
                );
            }
            assert_eq!(routine.len(), decoder.position());
        }
    }
}
