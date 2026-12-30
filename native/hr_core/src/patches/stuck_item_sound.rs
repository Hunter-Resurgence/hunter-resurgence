use crate::game::{Game, Outcome, check_all, h, rel};

/// A flag or a caller of another hunter is driven on the listener's side by a "button held" field that the other game sets and clears by message, and the clear is sometimes never sent.
/// The listener's copy then keeps playing for as long as the field stays set, also after its user has put the item away.
/// Three places are changed, each in the listener's own game, so the other hunter's version does not matter:
/// the flag clears the field as soon as it starts a wave (one wave per press message); the stop of a caller clears it together with the "was held" field beside it
/// (a release lost at a caller's time limit); and the callers' update of another hunter's caller clears it while the caller is not in that hunter's hand (nine callers have no time limit).
/// Every value is checked before anything is written.
pub struct StuckItemSound {
    /// Offset from the image base of the 12 bytes that set up the flag's repeat timer of looped sounds, which no flag has.
    pub flag: u32,
    /// Offset from the image base of the first byte written in the callers' stop routine: the distance of its first jump to the exit.
    pub stop: u32,
    /// Offset from the image base of the 8 bytes of the callers' update that load "held", replaced by a jump to the routine that first clears it for a caller not in the hand.
    pub update: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl StuckItemSound {
    pub const KNOWN: Self = Self {
        flag: 4256994,
        stop: 4249487,
        update: 4249710,
        checks: &[
            // the start of the callers' stop routine, and its two jumps to the exit
            (4249440, "56 57 8B 7C 24 0C"),
            (4249485, "0F 84 A0 00 00 00"),
            (4249502, "0F 85 8F 00 00 00"),
            // the end of the routine (the state cleared, "was held" cleared, the exit) and the padding behind it
            (4249634, "C7 86 4C 01 00 00 00 00 00 00"),
            (
                4249644,
                "C6 86 48 01 00 00 00 5F 5E C2 08 00 CC CC CC CC CC CC CC CC",
            ),
            // the callers' update of another hunter's caller: its start, then the object in esi, "held" loaded and zero in ebx
            (4249664, "55 8B EC 83 E4 F8"),
            (4249708, "8B F1 8A 86 49 01 00 00 33 DB 3A C3"),
            // the flag's update of the other hunter's flag: its start, the object in esi and zero in ebx
            (4256832, "55 8B EC 83 E4 F8"),
            (4256876, "8B F1 8A 86 49 01 00 00 33 DB 3A C3"),
            // a wave starts, the replaced code, then "held" is copied to "was held"
            (
                4256978,
                "C7 86 4C 01 00 00 02 00 00 00 D9 9E D0 02 00 00 D9 86 E8 02 00 00 D9 9E EC 02 00 00 8A 86 49 01 00 00 88 86 48 01 00 00",
            ),
        ],
    };

    /// The flag's new code: "held" = 0 (from ebx), then a nop.
    pub const FLAG: &'static str = "88 9E 49 01 00 00 66 0F 1F 44 00 00";
    /// The new end of the stop routine: "was held" and "held" cleared by one store, two bytes longer, into the padding.
    pub const END: &'static str = "66 C7 86 48 01 00 00 00 00 5F 5E C2 08 00";
    /// The routine before its jump back: if the in-hand byte is 0, "held" = 0; then the two replaced instructions.
    pub const UPDATE: &'static str =
        "80 BE C6 00 00 00 00 75 07 C6 86 49 01 00 00 00 8A 86 49 01 00 00 33 DB";
    /// The routine and its jump back.
    const SIZE: usize = 29;
    /// From the first byte written in the stop routine to the last.
    const STOP_LEN: usize = 171;
    /// Where the second jump's distance and the new end lie, from that first byte.
    const SECOND_JUMP: usize = 17;
    const END_AT: usize = 157;

    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut code = h(Self::UPDATE);
        let back = image.wrapping_add(self.update).wrapping_add(8);
        let from = page.wrapping_add(code.len() as u32);
        code.push(0xE9);
        code.extend_from_slice(&rel(from, 5, back));
        code
    }

    fn jump(&self, image: u32, page: u32) -> Vec<u8> {
        let mut jump = vec![0xE9];
        jump.extend_from_slice(&rel(image.wrapping_add(self.update), 5, page));
        jump.extend_from_slice(&h("0F 1F 00"));
        jump
    }

    /// Checks every place, then writes the routine, the flag's code and the callers' stop routine, the latter in one write so its jumps never point beside the exit; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let stop = image.wrapping_add(self.stop);
        let Some(mut routine) = game.read(stop, Self::STOP_LEN) else {
            return Err("the game's memory could not be read".into());
        };
        // both jumps to the exit follow it two bytes on
        routine[0] += 2;
        routine[Self::SECOND_JUMP] += 2;
        routine[Self::END_AT..].copy_from_slice(&h(Self::END));
        let page = game.allocate(Self::SIZE, false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if game.write(page, &self.code(image, page))
            && game.write(image.wrapping_add(self.flag), &h(Self::FLAG))
            && game.write(stop, &routine)
            && game.write(image.wrapping_add(self.update), &self.jump(image, page))
        {
            Ok(())
        } else {
            Err("the bytes could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};

    const SIZE: usize = 4_257_100;

    fn game() -> FakeGame {
        let mut memory = vec![0; SIZE];
        for (at, expected) in StuckItemSound::KNOWN.checks {
            let b = h(expected);
            memory[*at as usize..*at as usize + b.len()].copy_from_slice(&b);
        }
        FakeGame::new(IMAGE, memory)
    }

    /// Where a jump with a 4-byte distance at `at` (6 bytes long) goes.
    fn jumps_to(memory: &[u8], at: usize) -> usize {
        at + 6 + u32::from_le_bytes(memory[at + 2..at + 6].try_into().unwrap()) as usize
    }

    #[test]
    fn on_the_expected_bytes_the_flag_and_the_stop_routine_change_and_both_jumps_still_reach_the_exit()
     {
        let known = StuckItemSound::KNOWN;
        let mut game = game();
        let before = game.memory.clone();
        assert_eq!(Ok(()), known.apply(&mut game));

        let changed: Vec<usize> = (0..SIZE).filter(|&i| before[i] != game.memory[i]).collect();
        let flag = known.flag as usize..known.flag as usize + 12;
        let end = 4249644..4249658;
        let update = known.update as usize..known.update as usize + 8;
        assert!(changed.iter().all(|i| flag.contains(i)
            || end.contains(i)
            || update.contains(i)
            || [4249487, 4249504].contains(i)));
        assert_eq!(h(StuckItemSound::FLAG), game.memory[flag]);
        assert_eq!(h(StuckItemSound::END), game.memory[end.clone()]);
        // the exit (pop edi, pop esi, ret 8) moved past the longer store, and both jumps with it
        let exit = end.start + 9;
        assert_eq!(h("5F 5E C2 08 00"), game.memory[exit..exit + 5]);
        for jump in [4249485, 4249502] {
            assert_eq!(exit - 2, jumps_to(&before, jump));
            assert_eq!(exit, jumps_to(&game.memory, jump));
        }
    }

    #[test]
    fn the_callers_update_jumps_to_the_routine_and_the_routine_jumps_back_behind_it() {
        let known = StuckItemSound::KNOWN;
        let mut game = game();
        assert_eq!(Ok(()), known.apply(&mut game));
        let page = game.page_at;
        let site = IMAGE + known.update;
        let jumps_to = |at: u32, bytes: &[u8]| {
            at.wrapping_add(5)
                .wrapping_add(u32::from_le_bytes(bytes[1..5].try_into().unwrap()))
        };
        let jump = &game.memory[known.update as usize..known.update as usize + 8];
        assert_eq!(0xE9, jump[0]);
        assert_eq!(page, jumps_to(site, jump));
        assert_eq!(h("0F 1F 00"), jump[5..]);
        let routine = &game.page_memory[..29];
        assert_eq!(h(StuckItemSound::UPDATE), routine[..24]);
        assert_eq!(0xE9, routine[24]);
        assert_eq!(site + 8, jumps_to(page + 24, &routine[24..]));
        // the routine is written before anything jumps to it
        assert_eq!(page, game.writes[0].0);
        assert_eq!(site, game.writes.last().unwrap().0);
    }

    #[test]
    fn no_memory_is_reported_and_writes_nothing() {
        let mut game = game();
        game.can_allocate = false;
        assert_eq!(
            Err("no memory could be allocated in the game".to_string()),
            StuckItemSound::KNOWN.apply(&mut game)
        );
        assert!(game.writes.is_empty());
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        for (n, (at, expected)) in StuckItemSound::KNOWN.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game();
                let i = *at as usize + if last { h(expected).len() - 1 } else { 0 };
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    StuckItemSound::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
            }
        }
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        // the checks lie in rising order, so an image that ends inside check n reads every check before it
        for (n, (at, expected)) in StuckItemSound::KNOWN.checks.iter().enumerate() {
            let mut game = game();
            game.memory.truncate(*at as usize + h(expected).len() - 1);
            assert_eq!(
                Err(format!("check {} could not be read", n + 1)),
                StuckItemSound::KNOWN.apply(&mut game)
            );
            assert!(game.writes.is_empty());
        }
        let mut unknown = FakeGame::new(0, vec![0; SIZE]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            StuckItemSound::KNOWN.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());
    }

    #[test]
    fn a_second_application_and_a_failed_write_are_reported() {
        let mut game = game();
        assert_eq!(Ok(()), StuckItemSound::KNOWN.apply(&mut game));
        let memory = game.memory.clone();
        assert_eq!(
            Err("check 2 holds other values".to_string()),
            StuckItemSound::KNOWN.apply(&mut game)
        );
        assert_eq!(memory, game.memory);

        let mut refused = self::game();
        refused.writes_allowed = 0;
        assert_eq!(
            Err("the bytes could not be written".to_string()),
            StuckItemSound::KNOWN.apply(&mut refused)
        );
    }
}
