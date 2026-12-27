use crate::game::{Game, Outcome, check_all, d};

/// On the two hot reserves the hunter overheats: a level grows from a start to a limit, where he faints (the warning comes three quarters of the way). This makes that way twice as long
/// without touching how fast the level grows, which is the sum of the reserve's value and the worn clothes' values (both game data): slowing only the reserve's value would leave the clothes'
/// share as it is, and slowing the clothes too would also change the cold reserve.
/// The game computes the start as `undercooling + (overheating - undercooling) * 0.5`, with 0 and 100, and uses it for hot and cold alike. Two operands change: the routine that sets this up
/// is given the game's own constant 150.0 as the overheating limit, and the half becomes the game's own constant one third, so the start stays exactly 50 (in `f32`, 150 * 1/3 rounds to 50)
/// and the cold side, 50 down to 0, is what it was, while the hot side grows from 50 to 100 units. Only both together do that (the limit alone moves the start to 75, the third alone to 33),
/// so a second write that fails puts the first one back. The level is each player's own and is never sent, so players with and without this can hunt together.
/// With this, the overheating limit of the player's settings is no longer used, and the start stays at 50 only while the settings' undercooling limit is 0.
#[derive(Debug, Clone, Copy)]
pub struct Overheating {
    /// Offset of the end of the instruction that loads the overheating limit from the player's settings: its addressing byte and displacement, which become a load from `limit`.
    pub limit_site: u32,
    /// Offset of the 4-byte address of the factor in the start level's multiplication.
    pub factor_site: u32,
    /// Offsets of the constants 150.0 and one third, which the game reads and never writes.
    pub limit: u32,
    pub third: u32,
    pub checks: &'static [(u32, &'static str)],
}

/// The bytes at `limit_site` before the fix: a load from the player's settings.
const OLD_LIMIT: [u8; 5] = [145, 168, 26, 0, 0];
/// The addressing byte of the same load from a fixed address (the address follows it).
const FROM_ADDRESS: u8 = 21;

impl Overheating {
    pub const KNOWN: Self = Self {
        limit_site: 2742540,
        factor_site: 1966619,
        limit: 10753568,
        third: 10751744,
        checks: &[
            // the load of both limits from the player's settings and the call that hands them to the hazard's setup
            (
                2742529,
                "F3 0F 10 89 AC 1A 00 00 F3 0F 10 91 A8 1A 00 00 8B 47 5C 8B 4F 48 F3 0F 10 80 80 00 00 00 83 EC 08 F3 0F 11 4C 24 04 F3 0F 11 14 24 55 E8 7D 28 F4 FF",
            ),
            // the setup: it keeps the overheating limit and computes the start level with the half (the address to change)
            (
                1966588,
                "F3 0F 10 8C 24 90 00 00 00 F3 0F 10 84 24 8C 00 00 00 F3 0F 11 46 28 F3 0F 5C C1 F3 0F 59 05 @10755664 F3 0F 58 C1 F3 0F 11 46 34 F3 0F 11 46 18",
            ),
            // the new limit, 150.0
            (10753568, "00 00 16 43"),
            // the new factor, one third
            (10751744, "AB AA AA 3E"),
        ],
    };

    /// Checks every place, then writes both operands or neither.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let limit_site = image.wrapping_add(self.limit_site);
        let mut load = [FROM_ADDRESS, 0, 0, 0, 0];
        load[1..].copy_from_slice(&d(image.wrapping_add(self.limit)));
        if !game.write(limit_site, &load) {
            return Err("the limit's load could not be written".into());
        }
        if !game.write(
            image.wrapping_add(self.factor_site),
            &d(image.wrapping_add(self.third)),
        ) {
            return Err(if game.write(limit_site, &OLD_LIMIT) {
                "the start level's factor could not be written".into()
            } else {
                "the start level's factor could not be written and the limit's load could not be put back".into()
            });
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use crate::game::{expect, h};

    const KNOWN: Overheating = Overheating::KNOWN;
    const IMAGE_SIZE: usize = 10_800_000;

    // an image built from the real checks
    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0u8; IMAGE_SIZE];
        for (at, expected) in KNOWN.checks {
            let bytes = expect(expected, image);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn on_the_expected_bytes_only_the_two_operands_change() {
        let mut game = game(IMAGE);
        let mut after = game.memory.clone();
        assert_eq!(Ok(()), KNOWN.apply(&mut game));
        // the limit is loaded from 150.0 and the start is multiplied by one third, at the image the game is usually loaded at
        after[2742537..2742545].copy_from_slice(&h("F3 0F 10 15 20 16 E4 00"));
        after[1966615..1966623].copy_from_slice(&h("F3 0F 59 05 00 0F E4 00"));
        assert_eq!(after, game.memory);
        assert_eq!(2, game.writes.len());
        assert_eq!(0, game.allocated);
    }

    #[test]
    fn the_addresses_follow_the_image() {
        let image = 134_217_728;
        let mut game = game(image);
        assert_eq!(Ok(()), KNOWN.apply(&mut game));
        assert_eq!(d(image + KNOWN.limit), game.memory[2742541..2742545]);
        assert_eq!(d(image + KNOWN.third), game.memory[1966619..1966623]);
    }

    #[test]
    fn the_start_level_stays_50_and_the_hot_way_doubles() {
        let limit = f32::from_le_bytes(expect(KNOWN.checks[2].1, IMAGE).try_into().unwrap());
        let third = f32::from_le_bytes(expect(KNOWN.checks[3].1, IMAGE).try_into().unwrap());
        // the game's own formula, with the undercooling limit 0
        let start = (limit - 0.0) * third + 0.0;
        assert_eq!(50.0, start);
        assert_eq!(100.0, limit - start);
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing() {
        let mut game = game(IMAGE);
        for (i, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for byte in 0..expect(expected, IMAGE).len() {
                let at = *at as usize + byte;
                game.memory[at] = game.memory[at].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {} holds other values", i + 1)),
                    KNOWN.apply(&mut game)
                );
                game.memory[at] = game.memory[at].wrapping_sub(1);
            }
        }
        assert!(game.writes.is_empty());
    }

    #[test]
    fn an_unknown_image_writes_nothing() {
        let mut game = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            KNOWN.apply(&mut game)
        );
        assert!(game.writes.is_empty());
    }

    #[test]
    fn a_refused_write_leaves_the_game_as_it_was() {
        for (refused, reason) in [
            (0, "the limit's load could not be written"),
            (1, "the start level's factor could not be written"),
        ] {
            let mut game = game(IMAGE);
            game.refused = Some(refused);
            assert_eq!(Err(reason.to_string()), KNOWN.apply(&mut game));
            assert_eq!(self::game(IMAGE).memory, game.memory);
        }
        // when the first write cannot be put back either, the reason says so
        let mut game = game(IMAGE);
        game.writes_allowed = 1;
        assert_eq!(
            Err(
                "the start level's factor could not be written and the limit's load could not be put back"
                    .to_string()
            ),
            KNOWN.apply(&mut game)
        );
    }

    #[test]
    fn a_second_application_changes_nothing() {
        let mut game = game(IMAGE);
        assert_eq!(Ok(()), KNOWN.apply(&mut game));
        let memory = game.memory.clone();
        assert_eq!(
            Err("check 1 holds other values".to_string()),
            KNOWN.apply(&mut game)
        );
        assert_eq!(memory, game.memory);
        assert_eq!(2, game.writes.len());
    }
}
