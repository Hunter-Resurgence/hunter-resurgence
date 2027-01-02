use crate::game::{Game, Outcome, check_all, d, h, rel};

/// The game asks its camera whether a point is in the picture before a track, a blood trail or a bed can be picked with the HunterMate (with the track pick patch on, only from a stand, tower or blind), before it draws the small birds and insects or presses down the grass at the beds and
/// feeding places nearby, before it shows another player's name, the range finder's distance or an interface window over a point in the world, and before it plays a location's music. How far to the sides the picture reaches is worked out from the angle of view: the game takes the tangent of half the height's angle times the picture's shape (width / height), where the tangent
/// times the shape is right. Up to 21:9 that only makes the test too wide. With the walking view (65 degrees high) the angle passes 90 degrees at a shape of about 2.77 and its tangent is negative up to about 5.5 (32:9 is 3.56, 48:9 is 5.33): no point is in the picture (#2293).
/// Past that the tangent is positive again but at first too small (three 21:9 screens side by side, 7.17): the points near the sides are missed.
/// Droppings and animals are tested as boxes, another way, so they still work. The call of that tangent is pointed at a routine in a page of the game's memory, which hands back the larger of the game's own value and
/// the right one: from a picture as wide as high up to 21:9 the game's value is the larger one, so nothing changes there, and wherever the game's value is smaller, not only where it is negative, the right one is used (also in a
/// picture higher than wide, where the game's value is a little too small). Every place is checked before anything is written.
pub struct WideView {
    /// The offset of the call of the tangent for the picture's width.
    pub site: u32,
    /// The offset of the game's tangent function (a jump to the runtime's).
    pub tangent: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl WideView {
    pub const KNOWN: Self = Self {
        site: 5644477,
        tangent: 8600512,
        checks: &[
            // half the angle of view, its tangent (noted as the height's reach), half the angle times the shape, the tangent of that (the site), noted as the width's reach
            (
                5644424,
                "F3 0F 10 86 E8 05 00 00 F3 0F 59 05 @10755664 C6 46 04 00 F3 0F 11 44 24 14 E8 19 1B 2D 00 F3 0F 11 86 00 06 00 00 F3 0F 10 44 24 14 F3 0F 59 86 04 06 00 00 E8 FE 1A 2D 00 80 7E 05 00 F3 0F 11 86 FC 05 00 00",
            ),
            // the tangent function
            (8600512, "FF 25 @9807196"),
            // the test of a point reads the width's reach and compares both sides with it
            (
                5644757,
                "F3 0F 10 B0 FC 05 00 00 F3 0F 59 FB F3 0F 58 E7 F3 0F 59 F0 0F 28 FE 0F 57 FD 0F 2F FC 77 50 0F 2F E6 77 4B",
            ),
        ],
    };

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 26;

    /// The routine for an image loaded at `image`, written at `page`: called in place of the tangent, with its argument and its result in xmm0. It changes only xmm1 besides, which the tangent may change too.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        [
            // the game's own value: the tangent of the angle in xmm0
            &h("E8")[..],
            &rel(page, 5, image.wrapping_add(self.tangent)),
            // the right one: the height's reach times the shape; then the larger of the two
            &h("F30F108E"),
            &d(0x600),
            &h("F30F598E"),
            &d(0x604),
            &h("F30F5FC1 C3"),
        ]
        .concat()
    }

    /// Checks every place, then writes the routine and points the call at it; nothing is written unless every check passed.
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
        // after the routine: only the call's target changes
        let site = image.wrapping_add(self.site);
        if game.write(site.wrapping_add(1), &rel(site, 5, page)) {
            Ok(())
        } else {
            Err("the call of the routine could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;

    const KNOWN: WideView = WideView::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 9_000_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    /// The width's reach the routine hands back for a height's angle of view in degrees and a shape: what a small processor for its few instructions does with it.
    fn reach(angle: f32, shape: f32) -> f32 {
        let half = angle.to_radians() * 0.5;
        let field = |at: u32| match at {
            0x600 => half.tan(),
            0x604 => shape,
            other => panic!("the routine reads the camera at {other:#x}"),
        };
        let code = KNOWN.code(IMAGE, PAGE);
        let (mut at, mut xmm0, mut xmm1) = (0, half * shape, f32::NAN);
        loop {
            let u32_at = |at: usize| u32::from_le_bytes(code[at..at + 4].try_into().unwrap());
            match code[at..] {
                [0xE8, ..] => {
                    let to = PAGE
                        .wrapping_add(at as u32 + 5)
                        .wrapping_add(u32_at(at + 1));
                    assert_eq!(IMAGE + KNOWN.tangent, to);
                    (xmm0, xmm1) = (xmm0.tan(), f32::NAN);
                    at += 5;
                }
                [0xF3, 0x0F, 0x10, 0x8E, ..] => {
                    xmm1 = field(u32_at(at + 4));
                    at += 8;
                }
                [0xF3, 0x0F, 0x59, 0x8E, ..] => {
                    xmm1 *= field(u32_at(at + 4));
                    at += 8;
                }
                [0xF3, 0x0F, 0x5F, 0xC1, ..] => {
                    xmm0 = if xmm0 > xmm1 { xmm0 } else { xmm1 };
                    at += 4;
                }
                [0xC3] => return xmm0,
                _ => panic!("unexpected instruction at {at}"),
            }
        }
    }

    /// Today's value of the game.
    fn own(angle: f32, shape: f32) -> f32 {
        (angle.to_radians() * 0.5 * shape).tan()
    }

    #[test]
    fn a_very_wide_picture_reaches_to_its_own_edges() {
        for shape in [32.0 / 9.0, 5120.0 / 1440.0, 48.0 / 9.0] {
            assert!(
                own(65.0, shape) < 0.0,
                "{shape}: the game's own value works"
            );
            let edge = 32.5_f32.to_radians().tan() * shape;
            assert!((reach(65.0, shape) - edge).abs() < 1e-5, "{shape}");
        }
    }

    #[test]
    fn a_picture_so_wide_that_the_games_value_is_positive_again_gets_the_right_value() {
        // three 21:9 screens side by side: 7.17
        let shape = 10320.0 / 1440.0;
        let edge = 32.5_f32.to_radians().tan() * shape;
        assert!(own(65.0, shape) > 0.0 && own(65.0, shape) < edge);
        assert!((reach(65.0, shape) - edge).abs() < 1e-5);
    }

    #[test]
    fn a_picture_the_game_handles_keeps_the_games_own_value() {
        // the walking view, a vehicle's, and scopes, at 4:3 up to 21:9 (3440x1440), and a scope at 32:9
        for (angle, shape) in [
            (65.0, 4.0 / 3.0),
            (65.0, 16.0 / 9.0),
            (65.0, 3440.0 / 1440.0),
            (50.0, 16.0 / 9.0),
            (10.0, 16.0 / 9.0),
            (10.0, 32.0 / 9.0),
        ] {
            assert_eq!(own(angle, shape), reach(angle, shape), "{angle} {shape}");
        }
    }

    #[test]
    fn a_picture_higher_than_wide_gets_the_right_value() {
        let edge = 32.5_f32.to_radians().tan() * 0.8;
        assert!(own(65.0, 0.8) < edge);
        assert!((reach(65.0, 0.8) - edge).abs() < 1e-6);
    }

    #[test]
    fn the_call_points_at_the_routine_with_the_page_above_and_below_the_image() {
        for (image, page) in [(IMAGE, PAGE), (134_217_728, 2_097_152)] {
            let mut game = game(image);
            game.page_at = page;
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(WideView::SIZE, KNOWN.code(image, page).len());
            assert_eq!(WideView::SIZE, game.allocated);
            let site = image + KNOWN.site;
            assert_eq!(
                vec![
                    (page, KNOWN.code(image, page)),
                    (site + 1, rel(site, 5, page).to_vec())
                ],
                game.writes
            );
            assert_eq!(0xE8, game.at(site, 1)[0]);
        }
    }

    #[test]
    fn the_checks_hold_the_call_the_routine_replaces() {
        let mut game = game(IMAGE);
        let site = IMAGE + KNOWN.site;
        let call = [&h("E8")[..], &rel(site, 5, IMAGE + KNOWN.tangent)].concat();
        assert_eq!(call, game.at(site, 5));
    }

    #[test]
    fn any_other_value_writes_nothing() {
        for (i, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for byte in [0, expect(expected, IMAGE).len() - 1] {
                let mut game = game(IMAGE);
                game.memory[*at as usize + byte] ^= 1;
                let why = format!("check {} holds other values", i + 1);
                assert_eq!(Err(why), KNOWN.apply(&mut game));
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn a_failed_allocation_or_write_leaves_the_games_call() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_call = game(IMAGE);
        no_call.writes_allowed = 1;
        for (mut game, why) in [
            (no_page, "no memory could be allocated in the game"),
            (no_routine, "the routine could not be written"),
            (no_call, "the call of the routine could not be written"),
        ] {
            let call = game.at(IMAGE + KNOWN.site, 5);
            assert_eq!(Err(why.to_string()), KNOWN.apply(&mut game));
            assert_eq!(call, game.at(IMAGE + KNOWN.site, 5));
        }
    }
}
