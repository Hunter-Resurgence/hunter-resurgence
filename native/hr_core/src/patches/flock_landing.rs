use crate::game::{Game, Outcome, check_all, d, h, rel};

/// The game could close when the last bird of a flock landed: once a second the host lets a few birds of a flock land, and when the flock's last bird is out it deletes the flock and then reads the flock's bird list once more in the loop's own test.
/// Mostly that reads an empty list, but another thread can get the memory in that instant, and its data is followed as bird pointers. The same is in two places: birds landing near a player and birds moved to water or land farther away.
/// The call that deletes the flock is pointed, in both places, at a routine in a page of the game's memory, which deletes it as the game does and then sets the number of birds wanted to the number already taken, so the loop's own next test leaves the loop, without reading the flock.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
/// Guests do not run the landing, so only the host or a single player needs it. The flock number in the game's log line about the deleted flock can still be wrong.
#[derive(Debug, Clone, Copy)]
pub struct FlockLanding {
    /// The call that deletes the flock, landing near a player.
    pub near: u32,
    /// The same call, moving birds to water or land.
    pub far: u32,
    /// The function both call.
    pub delete: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl FlockLanding {
    pub const KNOWN: Self = Self {
        near: 2796535,
        far: 2798679,
        delete: 2807664,
        checks: &[
            (
                2796521,
                "4B F7 C1 FC FF FF FF 75 0A 56 8B 74 24 18 E8 74 2B 00 00 8B 54 24 14 8B 82 F0 12 00 00 8B 4C 24 24 8B 04 88",
            ),
            (2796557, "F3 0F 10 05 @10759808"),
            (
                2796565,
                "F3 0F 11 40 30 8B 54 24 2C 03 54 24 28 3B D5 74 16 8B 44 24 1C 8B 48 1C 2B 48 18 43 C1 F9 02 3B D9 0F 82 2A FE FF FF",
            ),
            (2796781, "33 ED"),
            (
                2798662,
                "FF 4C 24 18 F7 C1 FC FF FF FF 75 0A 8B 74 24 20 55 E8 14 23 00 00 8B 54 24 20 8B 82 F0 12 00 00 8B 1C 03",
            ),
            (2798697, "F3 0F 10 05 @10759808"),
            (
                2798705,
                "8B 7C 24 1C F3 0F 11 43 30 8B 4C 24 24 03 4C 24 28 3B CF 74 22",
            ),
        ],
    };

    /// The size of both routines, the whole page.
    pub const SIZE: usize = 44;
    /// Where in the page the second routine starts.
    pub const FAR_ENTRY: u32 = 20;

    /// The routines for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let delete = image.wrapping_add(self.delete);
        let mut c = Vec::with_capacity(Self::SIZE);
        // near: push the flock again and delete it as the game does (the call takes the argument off)
        c.extend(h("FF742404 E8"));
        c.extend(rel(page.wrapping_add(4), 5, delete));
        // the number wanted (ebp) = females + males taken; return and take the game's argument off
        c.extend(h("8B6C2434 036C2430 C20400"));
        // far: the same, with the number wanted kept in a stack slot
        c.extend(h("FF742404 E8"));
        c.extend(rel(page.wrapping_add(Self::FAR_ENTRY + 4), 5, delete));
        c.extend(h("8B44242C 03442430 89442424 C20400"));
        c
    }

    /// Checks every place, then writes the routines and points the two calls at them; nothing is written unless every check passed.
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
        // after the routines, one write for each call; each place works without the other
        for (site, routine) in [
            (self.near, page),
            (self.far, page.wrapping_add(Self::FAR_ENTRY)),
        ] {
            let site = image.wrapping_add(site);
            let mut call = vec![0xE8];
            call.extend(d(routine.wrapping_sub(site.wrapping_add(5))));
            if !game.write(site, &call) {
                return Err("the call to the routine could not be written".into());
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;

    const KNOWN: FlockLanding = FlockLanding::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 2_900_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    fn decode(code: &[u8], at: u32) -> Vec<iced_x86::Instruction> {
        let mut decoder =
            iced_x86::Decoder::with_ip(32, code, at as u64, iced_x86::DecoderOptions::NONE);
        let mut out = Vec::new();
        while decoder.can_decode() {
            let i = decoder.decode();
            assert!(!i.is_invalid());
            out.push(i);
        }
        out
    }

    #[test]
    fn the_routines_are_the_expected_bytes_and_call_the_deleting_function_at_any_base() {
        // the page below and above the image
        for (image, page) in [
            (IMAGE, PAGE),
            (134_217_728, PAGE),
            (IMAGE, 268_435_456),
            (268_435_456, 1_048_576),
        ] {
            let code = KNOWN.code(image, page);
            assert_eq!(FlockLanding::SIZE, code.len());
            let mut want = h("FF742404 E8 00000000 8B6C2434 036C2430 C20400");
            want.extend(h("FF742404 E8 00000000 8B44242C 03442430 89442424 C20400"));
            for call in [4, 24] {
                want[call + 1..call + 5].copy_from_slice(&code[call + 1..call + 5]);
            }
            assert_eq!(want, code);
            let calls: Vec<u32> = decode(&code, page)
                .iter()
                .filter(|i| i.mnemonic() == iced_x86::Mnemonic::Call)
                .map(|i| i.near_branch32())
                .collect();
            assert_eq!(vec![image + KNOWN.delete; 2], calls);
        }
    }

    #[test]
    fn the_replaced_calls_are_the_games_calls_of_the_deleting_function() {
        for (site, check) in [(KNOWN.near, KNOWN.checks[0]), (KNOWN.far, KNOWN.checks[4])] {
            let bytes = h(check.1);
            let at = (site - check.0) as usize;
            assert_eq!(0xE8, bytes[at]);
            let to = u32::from_le_bytes(bytes[at + 1..at + 5].try_into().unwrap());
            assert_eq!(KNOWN.delete, (site + 5).wrapping_add(to));
        }
    }

    #[test]
    fn the_page_is_written_first_and_then_the_two_calls() {
        for image in [IMAGE, 134_217_728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + KNOWN.near, image + KNOWN.far],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(FlockLanding::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(KNOWN.code(image, PAGE), game.writes[0].1);
            for (write, site, entry) in [
                (1, KNOWN.near, PAGE),
                (2, KNOWN.far, PAGE + FlockLanding::FAR_ENTRY),
            ] {
                let call = decode(&game.writes[write].1, image + site);
                assert_eq!(1, call.len());
                assert_eq!(iced_x86::Mnemonic::Call, call[0].mnemonic());
                assert_eq!(entry, call[0].near_branch32());
            }
            for (i, b) in before.iter().enumerate() {
                let written = [KNOWN.near, KNOWN.far]
                    .iter()
                    .any(|s| (*s as usize..*s as usize + 5).contains(&i));
                if !written {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for n in 1..=KNOWN.checks.len() {
            let (at, expected) = KNOWN.checks[n - 1];
            for i in 0..expect(expected, IMAGE).len() {
                let mut game = game(IMAGE);
                let i = at as usize + i;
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
    fn no_memory_and_a_failed_write_are_reported() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        assert_eq!(
            Err("no memory could be allocated in the game".into()),
            KNOWN.apply(&mut no_page)
        );
        assert!(no_page.writes.is_empty());
        for (allowed, why) in [
            (0, "the routine could not be written"),
            (1, "the call to the routine could not be written"),
            (2, "the call to the routine could not be written"),
        ] {
            let mut game = game(IMAGE);
            game.writes_allowed = allowed;
            assert_eq!(Err(why.to_string()), KNOWN.apply(&mut game));
            assert_eq!(h("E8 14 23 00 00"), game.at(IMAGE + KNOWN.far, 5));
        }
    }
}
