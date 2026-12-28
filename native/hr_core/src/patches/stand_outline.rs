use crate::game::{Game, Outcome, check_all, h, rel};

/// The outline of a tree stand stays on after the inventory was opened from a tent's wheel (#2686).
///
/// While the use key is held the nearest tree stand within 50 m has a white outline, and letting the key go takes it away. "Inventory" on a tent's wheel opens the inventory page with the key still held.
/// The game does not see the key let go behind the page, so the outline stays until the key is pressed and let go once more.
///
/// The step that opens the page is pointed at a routine that first takes the outline away, with the game's own step for letting the key go, and then opens the page. The key still held afterwards brings no
/// outline back: only a new press does. The electronic caller and the scent dispenser have an outline of their own, but their wheels offer no inventory.
#[derive(Debug, Clone, Copy)]
pub struct StandOutline {
    /// Offset from the image base of the call that opens the inventory page: its 4-byte distance (from the second byte on) is pointed at the routine.
    pub site: u32,
    /// Offset of the function that opens the inventory page.
    pub open_inventory: u32,
    /// Offset of the function that takes the outline away; it wants the hunter's controls in esi.
    pub remove_outline: u32,
    /// The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex.
    pub checks: &'static [(u32, &'static str)],
}

impl StandOutline {
    pub const KNOWN: Self = Self {
        site: 1500780,
        open_inventory: 921072,
        remove_outline: 3177872,
        checks: &[
            // "Inventory" was chosen: the page is opened (the site), then the end of the function
            (
                1500766,
                "8D 43 34 8B D7 E8 68 0F 53 00 84 C0 74 0A E8 7F 27 F7 FF E9 CC 03 00 00",
            ),
            // the end of the function takes esi back from the stack, so the routine may change it
            (
                1501762,
                "8B 8C 24 88 00 00 00 64 89 0D 00 00 00 00 59 5F 5E 5B",
            ),
            // the hunter's controls are at esp+16 for the whole of the function: put there at its start, and used by the wheel's own closing, which also switches them on again (+174)
            (1499806, "8B 10 8B 44 24 18 89 54 24 10"),
            (
                1500652,
                "8B 4C 24 10 C6 81 AE 00 00 00 01 C7 43 14 00 00 00 00 E9 3F 04 00 00",
            ),
            // where the game takes the outline away itself: the same controls in esi
            (
                1502826,
                "C7 47 14 00 00 00 00 8B F3 C6 83 AE 00 00 00 01 E8 11 8F 19 00",
            ),
            // taking the outline away: nothing without an outlined stand (the controls' +212), else its mark (4) is taken from the stand's model and the stand is forgotten
            (3177872, "8B 86 D4 00 00 00 85 C0 74 6C 6A 00 68"),
            (
                3177894,
                "6A 00 50 E8 FA BD 52 00 8B 88 D0 01 00 00 83 C4 14 85 C9 74 41 BA FB FF 00 00 66 21 51 20",
            ),
            (3177980, "C7 86 D4 00 00 00 00 00 00 00 C3"),
            // where the outlined stand is remembered
            (3157813, "8B 84 24 C4 00 00 00 89 88 D4 00 00 00"),
        ],
    };

    /// The whole of the routine.
    pub const SIZE: usize = 14;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        // mov esi, [esp+20]: the controls at esp+16, one further down as the site called
        let mut c = h("8B742414");
        c.extend(h("E8"));
        c.extend(rel(page + 4, 5, image.wrapping_add(self.remove_outline)));
        // jmp, not call: the page's function returns to the site
        c.extend(h("E9"));
        c.extend(rel(page + 9, 5, image.wrapping_add(self.open_inventory)));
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
        // the site in one write, after the routine: until it lands no code points at the routine
        let site = image.wrapping_add(self.site);
        if game.write(site + 1, &rel(site, 5, page)) {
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
    use iced_x86::{Decoder, DecoderOptions, Instruction};

    const K: StandOutline = StandOutline::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 3_200_000];
        for (at, expected) in K.checks {
            let e = h(expected);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    fn decode(code: &[u8], at: u32) -> Vec<Instruction> {
        Decoder::with_ip(32, code, at as u64, DecoderOptions::NONE)
            .into_iter()
            .collect()
    }

    #[test]
    fn inventory_on_the_wheel_takes_the_outline_away_and_then_opens_the_page() {
        for image in [IMAGE, 134217728] {
            let mut g = game(image);
            // before: the page alone
            let site = decode(&g.at(image + K.site, 5), image + K.site);
            assert_eq!(image + K.open_inventory, site[0].near_branch32());
            assert_eq!(Ok(()), K.apply(&mut g));
            assert_eq!(vec![0xE8], g.at(image + K.site, 1)); // a call
            let site = decode(&g.at(image + K.site, 5), image + K.site);
            assert_eq!(PAGE, site[0].near_branch32());
            let code = decode(&g.writes[0].1, PAGE);
            assert_eq!(3, code.len());
            assert_eq!("mov esi,[esp+14h]", code[0].to_string());
            assert_eq!((0xE8, 0xE9), (g.writes[0].1[4], g.writes[0].1[9])); // a call, then a jump
            assert_eq!(image + K.remove_outline, code[1].near_branch32());
            assert_eq!(image + K.open_inventory, code[2].near_branch32());
        }
    }

    #[test]
    fn the_outline_is_taken_away_by_the_function_the_game_calls_with_the_controls_the_game_uses() {
        // the game's own call, five bytes at the end of its check
        let (at, own) = K.checks[4];
        let own = h(own);
        let call = decode(&own[16..], at + 16);
        assert_eq!(K.remove_outline, call[0].near_branch32());
        // the controls' place on the stack: the routine is one return address deeper
        let (_, kept) = K.checks[2];
        let (_, used) = K.checks[3];
        assert_eq!(h(kept)[9], h(used)[3]);
        assert_eq!(h(used)[3] + 4, K.code(0, 0)[3]);
    }

    #[test]
    fn only_the_calls_distance_changes_and_after_the_routine() {
        let mut g = game(IMAGE);
        let mut expected = g.memory.clone();
        assert_eq!(Ok(()), K.apply(&mut g));
        assert_eq!(2, g.writes.len());
        assert_eq!((PAGE, K.code(IMAGE, PAGE)), g.writes[0]);
        assert_eq!(StandOutline::SIZE, g.writes[0].1.len());
        assert_eq!(StandOutline::SIZE, g.allocated);
        assert_eq!(
            (IMAGE + K.site + 1, 4),
            (g.writes[1].0, g.writes[1].1.len())
        );
        expected[K.site as usize + 1..K.site as usize + 5].copy_from_slice(&g.writes[1].1);
        assert!(expected == g.memory);
        // a second application finds the routine's call and changes nothing
        assert_eq!(Err("check 1 holds other values".into()), K.apply(&mut g));
        assert_eq!(2, g.writes.len());
    }

    #[test]
    fn any_other_value_in_a_checked_place_writes_nothing() {
        for (n, (at, e)) in K.checks.iter().enumerate() {
            for i in 0..h(e).len() {
                let mut g = game(IMAGE);
                g.memory[*at as usize + i] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    K.apply(&mut g)
                );
                assert!(g.writes.is_empty());
                assert_eq!(0, g.allocated);
            }
        }
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_site_keeps_its_bytes() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_call = game(IMAGE);
        no_call.writes_allowed = 1;
        for (mut g, why) in [
            (no_page, "no memory could be allocated in the game"),
            (no_routine, "the routine could not be written"),
            (no_call, "the call of the routine could not be written"),
        ] {
            let site = g.at(IMAGE + K.site, 5);
            assert_eq!(Err(why.to_string()), K.apply(&mut g));
            assert_eq!(site, g.at(IMAGE + K.site, 5));
        }
    }
}
