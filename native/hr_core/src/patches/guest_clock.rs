use crate::game::{Game, Outcome, check_all, d, h};

/// A guest's game pulls its hour toward the hour the host broadcasts, but only when the broadcast hour is above its own: the pull is a plain compare of the two hours. Across midnight the compare is wrong
/// either way: when the host has wrapped to 0.1 first, the guest at 23.95 sees a broadcast far below its own and is never pulled, so it stays at 23.95 until its own clock wraps; when the guest wraps first,
/// the broadcast it still holds (23.97) is far above its 0.02 and it is pulled back to the evening (its day was already counted and is not taken back, so each repeat adds a day). The first five bytes of the pull are pointed at a routine in a page of the game's memory
/// which takes the difference of the two hours modulo 24 (a difference below -12 gets 24 added, one above 12 gets 24 taken off) and pulls forward only when that difference is positive, through the game's own
/// hour setter, which wraps past 24 and counts the day like the guest's own tick.
/// The routine is built for any base (its constants are in its own page); the jump back is relative. Every place is checked before anything is written; on any other exe or any other value nothing is written.
/// The end of the day (the hour back to 05:00) stays safe: a guest's retire sets both his hour and the host's hour he holds to 05:00, so nothing is left to pull across midnight.
/// Known limit: when the host's end-of-day message is lost and sent again, a periodic 05:00 hour message can arrive first; the guest then runs forward through midnight and counts one extra day (rare).
#[derive(Debug, Clone, Copy)]
pub struct GuestClock {
    /// The offset of the first instruction of the pull (the load of the guest's own hour).
    pub site: u32,
    /// The offset where the pull ends and the weather's pull follows.
    pub back: u32,
    /// The offset of the game's hour setter.
    pub setter: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl GuestClock {
    pub const KNOWN: Self = Self {
        site: 1964306,
        back: 1964353,
        setter: 147216,
        checks: &[
            // the guest's update: the broadcast hour's load and compare with its limit, the game's clock (a missing one only calls a handler that does nothing), the pull itself with its multiplier and the call of the hour setter
            (
                1964266,
                "F3 0F 10 46 0C 0F 2F 05 @10666164 0F 86 92 00 00 00 A1 @16311904 85 C0 75 0D 68 @10762532 E8 91 02 2B 00 83 C4 04 F3 0F 10 48 20 0F 2F C1 F3 0F 10 54 24 04 76 1F F3 0F 59 15 @10759808 F3 0F 5C C1 F3 0F 59 C2 F3 0F 58 C1 E8 D5 45 E4 FF F3 0F 10 54 24 04",
            ),
            // the multiplier of the pull, 3.0
            (10759808, "00 00 40 40"),
            // the whole hour setter through both returns: the routine relies on its plain return and its day count at the wrap
            (
                147216,
                "66 0F 6E 48 0C 0F 5B C9 0F 2F C1 F3 0F 11 40 20 72 0E FF 40 1C F3 0F 5C C1 F3 0F 11 40 20 EB 14 0F 57 D2 0F 2F D0 76 0C FF 48 1C F3 0F 58 C8 F3 0F 11 48 20 8B 50 1C 8B 48 10 3B D1 7E 0B C7 40 1C 01 00 00 00 FF 40 18 C3 85 D2 79 06 FF 48 18 89 48 1C C3",
            ),
        ],
    };

    /// The offset of the routine's code in its page; the constants (-12.0, 12.0, 24.0, 3.0) come before it.
    const CODE: u32 = 16;

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 111;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let k = |i: u32| d(page.wrapping_add(4 * i));
        let mut c = Vec::with_capacity(Self::SIZE);
        for v in [-12.0f32, 12.0, 24.0, 3.0] {
            c.extend(v.to_le_bytes());
        }
        // the guest's hour (replaced code); the difference wanted - current
        c.extend(h("F30F104820 0F28D8 F30F5CD9"));
        // below -12: the host wrapped first, add 24
        c.extend(h("0F2F1D"));
        c.extend(k(0));
        c.extend(h("7308 F30F581D"));
        c.extend(k(2));
        // above 12: the guest wrapped first and the broadcast is stale, take 24 off
        c.extend(h("0F2F1D"));
        c.extend(k(1));
        c.extend(h("7608 F30F5C1D"));
        c.extend(k(2));
        // not above 0: no pull; else the game's own pull on the wrapped difference
        c.extend(h("0F57D2 0F2FDA 761E"));
        c.extend(h("F30F10542404 F30F5915"));
        c.extend(k(3));
        c.extend(h("F30F59DA F30F58D9 0F28C3 E8"));
        c.extend(d(image
            .wrapping_add(self.setter)
            .wrapping_sub(page.wrapping_add(c.len() as u32 + 4))));
        // the join the replaced code ended with: the delta time in the register the weather's pull reads
        c.extend(h("F30F10542404 E9"));
        c.extend(d(image
            .wrapping_add(self.back)
            .wrapping_sub(page.wrapping_add(c.len() as u32 + 4))));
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
        // after the routine, in one write: jmp to the routine's code
        let site = image.wrapping_add(self.site);
        let mut jump = h("E9");
        jump.extend(d(page
            .wrapping_add(Self::CODE)
            .wrapping_sub(site.wrapping_add(5))));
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
    use iced_x86::{Decoder, DecoderOptions, Mnemonic};

    const KNOWN: GuestClock = GuestClock::KNOWN;

    fn u32_at(b: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 12_000_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_routine_is_the_expected_bytes_at_any_base() {
        for (image, page) in [
            (4194304, 536870912),
            (134217728, 536870912),
            (4194304, 83886080),
            (134217728, 83886080),
        ] {
            let code = KNOWN.code(image, page);
            assert_eq!(GuestClock::SIZE, code.len());
            let k = |i: u32| hex(&d(page + 4 * i));
            let setter = hex(&d((image + KNOWN.setter).wrapping_sub(page + 100)));
            let back = hex(&d((image + KNOWN.back).wrapping_sub(page + 111)));
            assert_eq!(
                format!(
                    "000040C1 00004041 0000C041 00004040 F30F104820 0F28D8 F30F5CD9 0F2F1D{} 7308 F30F581D{} 0F2F1D{} 7608 F30F5C1D{} 0F57D2 0F2FDA 761E F30F10542404 F30F5915{} F30F59DA F30F58D9 0F28C3 E8{setter} F30F10542404 E9{back}",
                    k(0),
                    k(2),
                    k(1),
                    k(2),
                    k(3)
                )
                .replace(' ', ""),
                hex(&code)
            );
        }
    }

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    #[test]
    fn the_code_decodes_to_valid_instructions_ending_in_the_jump_back_and_its_jumps_land_on_instructions()
     {
        let (image, page) = (IMAGE, PAGE);
        let code = KNOWN.code(image, page);
        let mut decoder =
            Decoder::with_ip(32, &code[16..], u64::from(page + 16), DecoderOptions::NONE);
        let mut starts = vec![];
        let mut jumps = vec![];
        let mut last = None;
        while decoder.can_decode() {
            let i = decoder.decode();
            assert!(!i.is_invalid());
            starts.push(i.ip32());
            if i.mnemonic() == Mnemonic::Jae || i.mnemonic() == Mnemonic::Jbe {
                jumps.push(i.near_branch32());
            }
            last = Some(i);
        }
        let last = last.unwrap();
        assert_eq!(Mnemonic::Jmp, last.mnemonic());
        assert_eq!(image + KNOWN.back, last.near_branch32());
        assert_eq!(page + GuestClock::SIZE as u32, last.next_ip32());
        assert_eq!(3, jumps.len());
        for to in jumps {
            assert!(starts.contains(&to), "a jump lands inside an instruction");
        }
    }

    #[test]
    fn the_real_offsets_are_where_the_checked_bytes_show_them() {
        let (start, all) = (KNOWN.checks[0].0, expect(KNOWN.checks[0].1, IMAGE));
        // the replaced load is at the site, and the first check ends where the pull ends
        let at = (KNOWN.site - start) as usize;
        assert_eq!("F30F104820", hex(&all[at..at + 5]));
        assert_eq!(start + all.len() as u32, KNOWN.back);
        // the game's own "no pull" jump after the frame-time load (jbe, 54 bytes into the check) lands on the same join
        assert_eq!(0x76, all[54]);
        assert_eq!(KNOWN.back, start + 54 + 2 + u32::from(all[55]));
        // the call of the hour setter inside the pull, from its relative displacement: the last call before the join
        let call = all.len() - 6 - 5;
        assert_eq!(0xE8, all[call]);
        assert_eq!(
            KNOWN.setter,
            (start + call as u32 + 5).wrapping_add(u32_at(&all, call + 1))
        );
        assert_eq!(KNOWN.setter, KNOWN.checks[2].0);
        // the multiplier's address is the one the pull's multiply reads: the four bytes before the subtraction
        assert_eq!(
            KNOWN.checks[1].0,
            u32_at(&all, call - 16).wrapping_sub(IMAGE)
        );
    }

    #[test]
    fn on_the_expected_bytes_the_routine_is_written_first_and_then_the_five_site_bytes_in_one_write()
     {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + KNOWN.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(GuestClock::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(KNOWN.code(image, PAGE), game.writes[0].1);
            let jump = &game.writes[1].1;
            assert_eq!(5, jump.len());
            assert_eq!(233, jump[0]);
            assert_eq!(
                PAGE + 16,
                (image + KNOWN.site + 5).wrapping_add(u32_at(jump, 1))
            );
            let site = KNOWN.site as usize;
            for (i, b) in before.iter().enumerate() {
                if i < site || i >= site + 5 {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for n in 1..=KNOWN.checks.len() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let (at, expected) = KNOWN.checks[n - 1];
                let i = at as usize
                    + if last {
                        expect(expected, IMAGE).len() - 1
                    } else {
                        0
                    };
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn another_exe_and_an_unreadable_image_write_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; 12_000_000]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        assert_eq!(0, other.allocated);
        let mut too_short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".into()),
            KNOWN.apply(&mut too_short)
        );
        let mut unknown_image = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            KNOWN.apply(&mut unknown_image)
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_site_keeps_its_bytes() {
        let at = IMAGE + KNOWN.site;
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
            let site = game.at(at, 5);
            assert_eq!(Err(why.to_string()), KNOWN.apply(game));
            assert_eq!(site, game.at(at, 5));
        }
        assert!(no_page.writes.is_empty());
        assert!(no_routine.writes.is_empty());
        // a failed final write leaves the routine present but not activated
        assert_eq!(
            vec![PAGE],
            no_jump.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
    }
}
