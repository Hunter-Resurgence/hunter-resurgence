use crate::game::{Game, Outcome, check_all, d, h, rel};
use crate::patches::wide_view::WideView;

/// At its start the game does not use the picture's size: it takes 16:9 when the picture is wider than 3:2 and 4:3 otherwise, and it uses the real width / height only after its graphics device was reset, which
/// a Borderless start no longer causes. So a 21:9, 32:9, 16:10 or 5:4 picture was stretched for the whole session (#2220). The one instruction that stores the start's shape is replaced by a call of a routine in
/// a page of the game's memory, which divides the picture's width by its height and stores that instead. Where the game's shape is within 1 % of the real one (16:9 and 4:3 pictures, 1366x768 and the like) the
/// game's own value is stored, bit for bit, and so it is for a size of 0. Applied only when `wide_view` is in the game: with the real shape and without it, a 32:9 picture loses every point in it. The fix asks the
/// game's memory for that, so it holds whatever kept `wide_view` out (its own checks, or the player's skipped patches). Every place is checked before anything is written.
pub struct ScreenRatio {
    /// The offset of the instruction that stores the start's shape.
    pub site: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl ScreenRatio {
    pub const KNOWN: ScreenRatio = ScreenRatio {
        site: 5654271,
        checks: &[
            // the whole function the site is in: the copy of the screen's width, height and widescreen flag on the stack, the choice between the two shapes, the store (the site) and the camera's copy of it
            (
                5654176,
                "83 EC 24 F3 0F 7E 05 @14143608 A1 @14143640 66 0F D6 04 24 F3 0F 7E 05 @14143616 66 0F D6 44 24 08 F3 0F 7E 05 @14143624 66 0F D6 44 24 10 F3 0F 7E 05 @14143632 89 44 24 20 80 7C 24 21 00 66 0F D6 44 24 18 74 0A F3 0F 10 05 @10675996 EB 08 F3 0F 10 05 @10675992 8B 41 0C F3 0F 11 81 48 06 00 00 D9 81 48 06 00 00 D9 98 04 06 00 00 C6 40 04 01 B0 01 83 C4 24 C2 04 00",
            ),
        ],
    };

    /// The size of the page: the routine and its two limits.
    pub const SIZE: usize = 75;

    /// Where the routine's two limits lie in the page.
    const LIMITS: u32 = 67;

    /// The routine for a page at `page`, called in place of the store: `ecx` is the camera manager, `xmm0` the game's shape, and the screen's width and height are on the stack above the return address. It
    /// changes only `xmm0` to `xmm2` and the flags, none of which the game reads afterwards.
    pub fn code(&self, page: u32) -> Vec<u8> {
        let limit = |n: u32| d(page.wrapping_add(Self::LIMITS + 4 * n));
        [
            // no width or no height: keep the game's shape
            &h("837C240400 7433 837C240800 742C")[..],
            // the real shape: width / height
            &h("F30F2A4C2404 F30F2A542408 F30F5ECA"),
            // how far off the game's shape is: the real one over the game's
            &h("0F28D1 F30F5ED0"),
            // not above 0.99: take the real one; below 1.01: keep the game's
            &h("0F2F15"),
            &limit(0),
            &h("7609 0F2F15"),
            &limit(1),
            &h("7203 0F28C1"),
            // the instruction the call replaced
            &h("F30F118148060000 C3"),
            &d(0.99_f32.to_bits()),
            &d(1.01_f32.to_bits()),
        ]
        .concat()
    }

    /// Checks every place, then writes the routine and the call over the store; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        // `wide_view` has pointed the game's call away from its own tangent function
        let wide = image.wrapping_add(WideView::KNOWN.site);
        let own = [
            &h("E8")[..],
            &rel(wide, 5, image.wrapping_add(WideView::KNOWN.tangent)),
        ]
        .concat();
        if game
            .read(wide, own.len())
            .is_none_or(|now| now[0] != own[0] || now == own)
        {
            return Err("the wide view patch is not applied".into());
        }
        let page = game.allocate(Self::SIZE, false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(page, &self.code(page)) {
            return Err("the routine could not be written".into());
        }
        // after the routine, in one write: a call and three bytes that do nothing
        let site = image.wrapping_add(self.site);
        let call = [&h("E8")[..], &rel(site, 5, page), &h("909090")].concat();
        if game.write(site, &call) {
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

    const KNOWN: ScreenRatio = ScreenRatio::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 9_000_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        for (at, expected) in WideView::KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    /// The image after `wide_view` was applied to it; its page lies away from the one this fix gets.
    fn with_wide_view(image: u32) -> FakeGame {
        let mut game = game(image);
        game.page_at = PAGE + 0x1_0000;
        assert_eq!(Ok(()), WideView::KNOWN.apply(&mut game));
        game.page_at = PAGE;
        game.writes.clear();
        game.allocated = 0;
        game
    }

    #[test]
    fn the_routine_is_these_bytes() {
        // the two limits follow the 67 bytes of code, at the page's own addresses
        let mut expected = h(concat!(
            "83 7C 24 04 00 74 33 83 7C 24 08 00 74 2C ",
            "F3 0F 2A 4C 24 04 F3 0F 2A 54 24 08 F3 0F 5E CA 0F 28 D1 F3 0F 5E D0 ",
            "0F 2F 15 43 00 00 04 76 09 0F 2F 15 47 00 00 04 72 03 0F 28 C1 ",
            "F3 0F 11 81 48 06 00 00 C3 A4 70 7D 3F AE 47 81 3F"
        ));
        assert_eq!(expected, KNOWN.code(PAGE));
        expected[40..44].copy_from_slice(&d(2_097_219));
        expected[49..53].copy_from_slice(&d(2_097_223));
        assert_eq!(expected, KNOWN.code(2_097_152));
        assert_eq!(ScreenRatio::SIZE, expected.len());
    }

    #[test]
    fn the_call_replaces_the_store_with_the_page_above_and_below_the_image() {
        for (image, page) in [(IMAGE, PAGE), (134_217_728, 2_097_152)] {
            let mut game = with_wide_view(image);
            game.page_at = page;
            let site = image + KNOWN.site;
            assert_eq!(h("F30F118148060000"), game.at(site, 8));
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(ScreenRatio::SIZE, game.allocated);
            let call = [&h("E8")[..], &rel(site, 5, page), &h("909090")].concat();
            assert_eq!(vec![(page, KNOWN.code(page)), (site, call)], game.writes);
        }
    }

    #[test]
    fn any_other_value_writes_nothing() {
        for (at, expected) in KNOWN.checks {
            for byte in 0..expect(expected, IMAGE).len() {
                let mut game = with_wide_view(IMAGE);
                game.memory[*at as usize + byte] ^= 1;
                assert_eq!(
                    Err("check 1 holds other values".into()),
                    KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn without_the_wide_view_fix_nothing_is_written() {
        // skipped by the player, or never applied: the game's own call is still there
        let mut game = game(IMAGE);
        assert_eq!(
            Err("the wide view patch is not applied".into()),
            KNOWN.apply(&mut game)
        );
        assert!(game.writes.is_empty());
        assert_eq!(0, game.allocated);
        assert_eq!(Ok(()), WideView::KNOWN.apply(&mut game));
        game.writes.clear();
        assert_eq!(Ok(()), KNOWN.apply(&mut game));
        assert_eq!(2, game.writes.len());
    }

    #[test]
    fn a_failed_allocation_or_write_leaves_the_games_store() {
        let mut no_page = with_wide_view(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = with_wide_view(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_call = with_wide_view(IMAGE);
        no_call.writes_allowed = 1;
        for (mut game, why) in [
            (no_page, "no memory could be allocated in the game"),
            (no_routine, "the routine could not be written"),
            (no_call, "the call of the routine could not be written"),
        ] {
            assert_eq!(Err(why.to_string()), KNOWN.apply(&mut game));
            assert_eq!(h("F30F118148060000"), game.at(IMAGE + KNOWN.site, 8));
        }
    }
}
