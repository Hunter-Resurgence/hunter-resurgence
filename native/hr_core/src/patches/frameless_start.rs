use crate::game::{Game, Outcome, check_all, h};

/// At a Borderless start the game's window used to start with the framed style, which Windows limits to about the desktop plus its frame, so the device started 9 rows short and was reset once the window was made monitor-sized (#1650, #1689).
/// The window style the game passes at the two places of its start-up code that size and create its window is changed from the framed style to a popup style (the other style flags stay); the full-screen branch is not touched.
/// Every value is checked before anything is written; a refused second write leaves a window that is created framed as today.
/// The game's own resize also appears to leave a quarter-size screen effect at the old size: a shaded band along the bottom edge, which goes away without the resize (Direct3D 9 and DXVK alike).
#[derive(Debug, Clone, Copy)]
pub struct FramelessStart {
    /// The bytes written, in order: the offset from the image base and the new bytes as hex (each lies inside a check). Nothing is relocated.
    pub writes: &'static [(u32, &'static str)],
    pub checks: &'static [(u32, &'static str)],
}

impl FramelessStart {
    pub const KNOWN: Self = Self {
        writes: &[
            // the style of the call that sizes the window: popup instead of overlapped
            (9206, "00 00 0A 86"),
            // the style of the call that creates it
            (9345, "00 00 0A 86"),
        ],
        checks: &[
            // the full-screen branch: its own style, and its jump to after the creation call's style (so it never sees the writes below)
            (9184, "68 00 00 00 86 E9 9B 00 00 00"),
            // the window sizing's arguments, ending in the framed style that is replaced
            (9202, "33 DB 53 68 00 00 CA 06 8D 54 24 74 52"),
            // the window creation's arguments, with the framed style that is replaced
            (9339, "56 03 C3 50 51 68 00 00 CA 06 68"),
        ],
    };

    /// Checks every place, then writes the bytes in order; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        for (i, (site, now)) in self.writes.iter().enumerate() {
            if !game.write(image.wrapping_add(*site), &h(now)) {
                return Err(if i == 0 {
                    "the bytes could not be written, nothing was changed".into()
                } else {
                    format!(
                        "the bytes of write {} could not be written; the {i} before it is in place",
                        i + 1
                    )
                });
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE};

    const KNOWN: FramelessStart = FramelessStart::KNOWN;

    // the style the game passes now (overlapped, with a caption, a system menu and the minimize box: no sizing border, no maximize box) and the one written (popup, no frame)
    const FRAMED: u32 = 113901568;
    const POPUP: u32 = 2248802304;

    fn u32_at(bytes: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(bytes[at..at + 4].try_into().unwrap())
    }

    // an image built from the real checks (the exe's size is past the last one)
    fn game() -> FakeGame {
        let mut memory = vec![0u8; 20_000];
        for (at, expected) in KNOWN.checks {
            let bytes = h(expected);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(IMAGE, memory)
    }

    #[test]
    fn each_write_replaces_the_framed_style_of_a_checked_push_with_the_popup_style_and_keeps_the_other_flags()
     {
        assert_eq!(2, KNOWN.writes.len());
        for (site, now) in KNOWN.writes {
            // the check around the site holds the push of the framed style (68, the style) right before it
            let around: Vec<_> = KNOWN
                .checks
                .iter()
                .filter(|c| c.0 <= *site && site + 4 <= c.0 + h(c.1).len() as u32)
                .collect();
            assert_eq!(1, around.len());
            let (at, expected) = around[0];
            let was = h(expected);
            let i = (site - at) as usize;
            assert_eq!(104, was[i - 1]);
            assert_eq!(FRAMED, u32_at(&was, i));
            let bytes = h(now);
            assert_eq!(4, bytes.len());
            // the same flags without the caption (and with it the border), plus popup
            assert_eq!((FRAMED & !12582912) | 2147483648, u32_at(&bytes, 0));
            assert_eq!(POPUP, u32_at(&bytes, 0));
        }
    }

    #[test]
    fn on_the_expected_bytes_only_the_two_styles_change_and_the_full_screen_branch_is_untouched() {
        let mut game = game();
        let before = game.memory.clone();
        assert_eq!(Ok(()), KNOWN.apply(&mut game));
        assert_eq!(
            KNOWN.writes.iter().map(|w| IMAGE + w.0).collect::<Vec<_>>(),
            game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
        for ((_, now), (_, bytes)) in KNOWN.writes.iter().zip(&game.writes) {
            assert_eq!(&h(now), bytes);
        }
        let changed: Vec<usize> = KNOWN
            .writes
            .iter()
            .flat_map(|w| w.0 as usize..w.0 as usize + h(w.1).len())
            .collect();
        for i in 0..before.len() {
            if !changed.contains(&i) {
                assert_eq!(before[i], game.memory[i]);
            }
        }
        // the full-screen branch (the first check) pushes its own style and jumps to after the creation call's style, so it never reaches a written byte
        let (at, expected) = KNOWN.checks[0];
        let bytes = h(expected);
        let target = (at as i64 + 5 + 5 + u32_at(&bytes, 6) as i32 as i64) as u32;
        assert!(
            !changed
                .iter()
                .any(|c| *c >= at as usize && *c < at as usize + bytes.len())
        );
        assert_eq!(KNOWN.writes[1].0 + 4, target); // right after the creation call's style, which is the only one the branch must not reach
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        for (i, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for last in [false, true] {
                let mut game = game();
                let at = *at as usize + if last { h(expected).len() - 1 } else { 0 };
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
        for n in 1..=KNOWN.checks.len() {
            let mut checks = KNOWN.checks.to_vec();
            checks[n - 1] = (19_999, "00 00 00 00");
            let patch = FramelessStart {
                checks: Box::leak(checks.into_boxed_slice()),
                ..KNOWN
            };
            let mut game = game();
            assert_eq!(
                Err(format!("check {n} could not be read")),
                patch.apply(&mut game)
            );
            assert!(game.writes.is_empty());
        }
        let mut unknown_image = FakeGame::new(0, vec![0; 20_000]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            KNOWN.apply(&mut unknown_image)
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn a_second_application_and_a_failed_write_change_nothing_more() {
        let mut twice = game();
        assert_eq!(Ok(()), KNOWN.apply(&mut twice));
        let memory = twice.memory.clone();
        assert_eq!(
            Err("check 2 holds other values".to_string()),
            KNOWN.apply(&mut twice)
        );
        assert_eq!(2, twice.writes.len());
        assert_eq!(memory, twice.memory);

        // a refused first write leaves both styles framed; a refused second one leaves the first (the reason names it)
        let mut refused = game();
        refused.writes_allowed = 0;
        assert_eq!(
            Err("the bytes could not be written, nothing was changed".to_string()),
            KNOWN.apply(&mut refused)
        );
        for (site, _) in KNOWN.writes {
            assert_eq!(FRAMED, u32_at(&refused.memory, *site as usize));
        }
        let mut half = game();
        half.writes_allowed = 1;
        assert_eq!(
            Err(
                "the bytes of write 2 could not be written; the 1 before it is in place"
                    .to_string()
            ),
            KNOWN.apply(&mut half)
        );
        assert_eq!(POPUP, u32_at(&half.memory, KNOWN.writes[0].0 as usize));
        assert_eq!(FRAMED, u32_at(&half.memory, KNOWN.writes[1].0 as usize));
    }
}
