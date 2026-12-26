use crate::game::{Game, Outcome, check_all, h};

/// After a harvest the confirm kill page shows the kill's score once the game has pushed it, and the game pushes it once: a score that arrives before the page has loaded reaches no page, and the page stays on "Calculating score".
/// Every page tells the game when it has finished loading, and the game queues that as a command no code handles. The one byte that names this command is changed to the number of the game's own command that arms the push of the confirm kill score,
/// so every page's end of load arms the push and the loaded confirm kill page gets the score. The byte is not part of any relocated address.
/// Every value is checked before anything is written; on any other exe or any other value nothing is written.
/// Safe at the end of every page's load: only the score's push reads the flag, which stays set until the game next opens the confirm kill page or one of two others that clear it, and a page that has the score draws it the same way again.
#[derive(Debug, Clone, Copy)]
pub struct ConfirmScore {
    pub site: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl ConfirmScore {
    pub const KNOWN: Self = Self {
        site: 388897,
        checks: &[
            // the last pushes of the end-of-load function: the command's number (the byte to change), the queue's address and the call that queues it, then its return
            (
                388893,
                "56 56 56 6A 21 BE @16399780 E8 74 CA FF FF B0 01 5E C3",
            ),
            // the dispatch: range check of the command's number against 39, then the jump through the table of 40 entries
            (378406, "83 F8 27 0F 87 33 03 00 00 FF 24 85 @379392"),
            // the table's entry of command 26 (the command's code) and of command 33 (the game's default, which only goes on to the next command)
            (379496, "@378839"),
            (379524, "@379234"),
            // the command's code: it takes the game's browser object (a null test) and sets the flag
            (378839, "A1 @16310280 3B C3 75 0D"),
            (378861, "C6 80 D6 00 00 00 01"),
            // the push of the score: it tests the same flag
            (1475455, "33 DB 38 9E D6 00 00 00 0F 84"),
        ],
    };

    /// The number of the command the end of a page's load queued before, and the number of the one it queues now.
    pub const WAS: &'static str = "21";
    pub const NOW: &'static str = "1A";

    /// Checks every place, then writes the byte; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        if game.write(image.wrapping_add(self.site), &h(Self::NOW)) {
            Ok(())
        } else {
            Err("the command's number could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};
    use crate::game::expect;
    use std::sync::LazyLock;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 1_500_000];
        for (at, expected) in ConfirmScore::KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_site_is_the_number_of_the_command_the_end_of_load_queues_and_the_new_number_is_the_one_the_game_handles()
     {
        let known = ConfirmScore::KNOWN;
        let (at, expected) = known.checks[0];
        assert_eq!(known.site, at + 4);
        assert_eq!(h(ConfirmScore::WAS), [expect(expected, IMAGE)[4]]);
        let table: u32 = known.checks[1]
            .1
            .split('@')
            .nth(1)
            .unwrap()
            .parse()
            .unwrap();
        assert_eq!(39, expect(known.checks[1].1, IMAGE)[2]);
        assert_eq!(
            known.checks[2].0,
            table + 4 * h(ConfirmScore::NOW)[0] as u32
        );
        assert_eq!(
            known.checks[3].0,
            table + 4 * h(ConfirmScore::WAS)[0] as u32
        );
        assert_eq!(format!("@{}", known.checks[4].0), known.checks[2].1);
        assert_eq!(h("D6 00 00 00"), h(known.checks[5].1)[2..6]);
        assert_eq!(h("D6 00 00 00"), h(known.checks[6].1)[4..8]);
    }

    #[test]
    fn on_the_expected_bytes_only_the_commands_number_changes() {
        for image in [IMAGE, 134217728] {
            let known = ConfirmScore::KNOWN;
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), known.apply(&mut game));
            assert_eq!(vec![(image + known.site, h("1A"))], game.writes);
            assert_eq!(0, game.allocated);
            for (i, b) in before.iter().enumerate() {
                if i != known.site as usize {
                    assert_eq!(*b, game.memory[i]);
                }
            }
            assert_eq!(0x1A, game.memory[known.site as usize]);
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        for n in 1..=ConfirmScore::KNOWN.checks.len() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let (at, expected) = ConfirmScore::KNOWN.checks[n - 1];
                let i = at as usize
                    + if last {
                        expect(expected, IMAGE).len() - 1
                    } else {
                        0
                    };
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    ConfirmScore::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
            }
        }
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        // each check in turn replaced by a place past the image's end
        static UNREADABLE: LazyLock<Vec<Vec<(u32, &str)>>> = LazyLock::new(|| {
            (0..ConfirmScore::KNOWN.checks.len())
                .map(|i| {
                    let mut checks = ConfirmScore::KNOWN.checks.to_vec();
                    checks[i] = (2_000_000, "00 00 00 00");
                    checks
                })
                .collect()
        });
        for n in 1..=ConfirmScore::KNOWN.checks.len() {
            let patch = ConfirmScore {
                checks: &UNREADABLE[n - 1],
                ..ConfirmScore::KNOWN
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
            Err("the game's memory could not be read".into()),
            ConfirmScore::KNOWN.apply(&mut unknown_image)
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn a_second_application_changes_nothing_and_a_failed_write_is_reported() {
        let mut game = game(IMAGE);
        assert_eq!(Ok(()), ConfirmScore::KNOWN.apply(&mut game));
        let memory = game.memory.clone();
        assert_eq!(
            Err("check 1 holds other values".into()),
            ConfirmScore::KNOWN.apply(&mut game)
        );
        assert_eq!(1, game.writes.len());
        assert_eq!(memory, game.memory);

        let mut refused = self::game(IMAGE);
        refused.writes_allowed = 0;
        assert_eq!(
            Err("the command's number could not be written".into()),
            ConfirmScore::KNOWN.apply(&mut refused)
        );
        assert_eq!(
            h(ConfirmScore::WAS),
            [refused.memory[ConfirmScore::KNOWN.site as usize]]
        );
    }
}
