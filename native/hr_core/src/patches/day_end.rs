use crate::game::{Game, Outcome, check_all, d};

/// The game ends the day at 19:00: once the hour is past its limit, the session's host (or a single player) gets the "retire to a lodge, tent or camp site" page, the hour becomes 05:00
/// and the guests are told to do the same. A seasonal event that starts its hunts in the evening needs the day to go on. The game compares the hour with the limit in two places, the host's
/// update and the retire page's own test; both are pointed at the game's own constant 24.0 instead, which the hour (always below 24, it wraps at midnight) never passes. The limit itself is
/// left as it is, for its other reader (the fog's default). Every value is checked before anything is written.
/// Only the host or a single player ends the day; the retire page's own test is also reached from the border timer, a lodge heal and fainting, so both compares move.
/// Both writes fail with the same reason: a refused second one leaves half the fix in place while it reads as not applied.
#[derive(Debug, Clone, Copy)]
pub struct DayEnd {
    /// Offsets of the two 4-byte addresses to change: the limit's address in each compare.
    pub sites: [u32; 2],
    /// Offset of the constant 24.0: the address that replaces the limit's.
    pub new_limit: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl DayEnd {
    pub const KNOWN: Self = Self {
        sites: [1845564, 1862431],
        new_limit: 12950240,
        checks: &[
            // the host's update: the hour's load, its compare with the limit (the address to change), the jump past the retire when the hour is not above it, and the call of the retire page
            (
                1845556,
                "F3 0F 10 40 20 0F 2F 05 @12832816 76 7E 53 E8 B8 3F 00 00",
            ),
            // the retire page's own test: the hour's load and its compare with the limit (the address to change); above it, the hour becomes 05:00
            (
                1862423,
                "F3 0F 10 42 20 0F 2F 05 @12832816 F3 0F 11 44 24 14 0F 86",
            ),
            // the limit, 19.0
            (12832816, "00 00 98 41"),
            // the new limit, 24.0
            (12950240, "00 00 C0 41"),
        ],
    };

    /// Checks every place, then writes both addresses; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let limit = d(image.wrapping_add(self.new_limit));
        for site in self.sites {
            if !game.write(image.wrapping_add(site), &limit) {
                return Err("the address could not be written".into());
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use crate::game::{expect, h};

    const KNOWN: DayEnd = DayEnd::KNOWN;
    const IMAGE_SIZE: usize = 13_000_000;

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
    fn the_sites_are_the_limit_addresses_of_both_compares_and_the_new_address_holds_24() {
        let limit = KNOWN.checks[2].0;
        for (i, site) in KNOWN.sites.iter().enumerate() {
            // each site is the 4-byte memory operand of a `comiss xmm0` that follows a load of the hour, and it holds the limit's address
            let (at, expected) = KNOWN.checks[i];
            let bytes = expect(expected, IMAGE);
            assert_eq!(h("0F 2F 05"), bytes[5..8]);
            assert_eq!(*site, at + 8);
            assert_eq!(IMAGE + limit, u32_at(&bytes, 8));
        }
        // the limit is 19.0 and the new one 24.0
        assert_eq!(
            19.0,
            f32::from_le_bytes(expect(KNOWN.checks[2].1, IMAGE).try_into().unwrap())
        );
        assert_eq!(KNOWN.new_limit, KNOWN.checks[3].0);
        assert_eq!(
            24.0,
            f32::from_le_bytes(expect(KNOWN.checks[3].1, IMAGE).try_into().unwrap())
        );
        // the host's update calls, past its compare, the function of the second compare (the retire page)
        let update = expect(KNOWN.checks[0].1, IMAGE);
        assert_eq!(h("E8"), update[15..16]);
        let called = (KNOWN.checks[0].0 + 20).wrapping_add(u32_at(&update, 16));
        assert!(called < KNOWN.checks[1].0 && KNOWN.checks[1].0 - called < 1024);
    }

    #[test]
    fn on_the_expected_bytes_only_the_two_addresses_change() {
        // the new address follows the image
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                KNOWN.sites.iter().map(|s| image + s).collect::<Vec<_>>(),
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(0, game.allocated);
            let mut after = game.memory.clone();
            for site in KNOWN.sites {
                let site = site as usize;
                assert_eq!(image + KNOWN.new_limit, u32_at(&after, site));
                after[site..site + 4].copy_from_slice(&before[site..site + 4]);
            }
            assert_eq!(before, after);
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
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
            }
        }
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        // the places lie in rising order: memory that ends inside the n-th leaves only that one unreadable
        for (n, (at, expected)) in KNOWN.checks.iter().enumerate() {
            let mut game = game(IMAGE);
            game.memory
                .truncate(*at as usize + expect(expected, IMAGE).len() - 1);
            assert_eq!(
                Err(format!("check {} could not be read", n + 1)),
                KNOWN.apply(&mut game)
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
    fn a_second_application_changes_nothing_and_a_failed_write_is_reported() {
        let mut game = game(IMAGE);
        assert_eq!(Ok(()), KNOWN.apply(&mut game));
        let memory = game.memory.clone();
        assert_eq!(
            Err("check 1 holds other values".to_string()),
            KNOWN.apply(&mut game)
        );
        assert_eq!(2, game.writes.len());
        assert_eq!(memory, game.memory);

        // a refused first write leaves both compares as they were; a refused second one is reported too
        for allowed in [0, 1] {
            let mut refused = self::game(IMAGE);
            refused.writes_allowed = allowed;
            assert_eq!(
                Err("the address could not be written".to_string()),
                KNOWN.apply(&mut refused)
            );
            let second = KNOWN.sites[1] as usize;
            assert_eq!(
                self::game(IMAGE).memory[second..second + 4],
                refused.memory[second..second + 4]
            );
        }
    }
}
