use crate::game::{Game, Outcome, check_all, d, h};

/// In the trophy camera an animal is dragged by a spring that follows the mouse. The spring is made only when the drag starts on a loose animal: press the button on an animal held in a pose and let the pose end before letting go, and the next mouse move moves a spring that is not there, and the game closed with an access violation.
/// The call that moves the spring is pointed at a routine that returns at once when there is no spring (and drops the call's one argument), else goes on to the game's own function. The release of the button already handles a missing spring and ends the drag.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct TrophyDrag {
    pub site: u32,
    pub target: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl TrophyDrag {
    pub const KNOWN: Self = Self {
        site: 3240079,
        target: 7938656,
        checks: &[
            // the spring is taken from the camera into ecx, the mouse's point is pushed
            (
                3240060,
                "8B 48 6C E8 4C B1 40 00 8D 4C 24 20 51 8B 8E C0 01 00 00",
            ),
            // the replaced call
            (3240079, "E8 CC B1 47 00"),
            // what follows it reads nothing the call returns
            (3240084, "8B 15 @16311772 8B 4A 6C"),
            // the release reads the same spring and goes to its end when there is none
            (
                3240487,
                "8B 5D 08 8B 83 C0 01 00 00 33 F6 3B C6 0F 84 37 01 00 00",
            ),
            // the function that moves the spring: its start and its end, which drops one argument
            (
                7938656,
                "55 8B EC 83 E4 F0 83 EC 08 56 57 8B 7D 08 0F 28 0F 8B F1 0F 28 46 30",
            ),
            (7938740, "0F 29 46 30 5E 8B E5 5D C2 04 00"),
        ],
    };

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 12;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        // no spring: return, dropping the argument; else jump on to the game's function
        let mut c = h("85C9 7503 C20400 E9");
        c.extend(d(image
            .wrapping_add(self.target)
            .wrapping_sub(page.wrapping_add(Self::SIZE as u32))));
        c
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
        let site = image.wrapping_add(self.site);
        let mut call = h("E8");
        call.extend(d(page.wrapping_sub(site.wrapping_add(5))));
        if game.write(site, &call) {
            Ok(())
        } else {
            Err("the call to the routine could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;

    fn u32_at(b: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 8_000_000];
        for (at, expected) in TrophyDrag::KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..][..e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_call_goes_to_the_routine_and_the_routine_to_the_spring_function() {
        for image in [IMAGE, 134217728] {
            let known = TrophyDrag::KNOWN;
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), known.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + known.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            let code = &game.writes[0].1;
            assert_eq!(TrophyDrag::SIZE, code.len());
            assert_eq!(h("85C97503C20400E9"), code[..8]);
            assert_eq!(
                image + known.target,
                (PAGE + 12).wrapping_add(u32_at(code, 8))
            );
            let call = &game.writes[1].1;
            assert_eq!(5, call.len());
            assert_eq!(232, call[0]);
            assert_eq!(PAGE, (image + known.site + 5).wrapping_add(u32_at(call, 1)));
            let site = known.site as usize;
            for (i, b) in before.iter().enumerate() {
                if !(site..site + 5).contains(&i) {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn without_a_spring_the_routine_returns_and_drops_the_argument_else_it_jumps_on() {
        let code = TrophyDrag::KNOWN.code(IMAGE, PAGE);
        let mut decoder =
            iced_x86::Decoder::with_ip(32, &code, PAGE as u64, iced_x86::DecoderOptions::NONE);
        assert_eq!(iced_x86::Mnemonic::Test, decoder.decode().mnemonic());
        let with_spring = decoder.decode();
        assert_eq!(iced_x86::Mnemonic::Jne, with_spring.mnemonic());
        let ret = decoder.decode();
        assert_eq!(iced_x86::Mnemonic::Ret, ret.mnemonic());
        assert_eq!(4, ret.immediate16());
        assert_eq!(decoder.ip(), with_spring.near_branch_target());
        let on = decoder.decode();
        assert_eq!(
            (IMAGE + TrophyDrag::KNOWN.target) as u64,
            on.near_branch_target()
        );
        assert_eq!(TrophyDrag::SIZE, decoder.position());
    }

    #[test]
    fn the_replaced_call_s_target_is_the_spring_function() {
        let call = h(TrophyDrag::KNOWN.checks[1].1);
        assert_eq!(
            TrophyDrag::KNOWN.target,
            (TrophyDrag::KNOWN.site + 5).wrapping_add(u32_at(&call, 1))
        );
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing() {
        for (n, (at, expected)) in TrophyDrag::KNOWN.checks.iter().enumerate() {
            for k in 0..expect(expected, IMAGE).len() {
                let mut game = game(IMAGE);
                game.memory[*at as usize + k] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    TrophyDrag::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn another_exe_no_memory_and_failed_writes_are_reported_and_the_site_keeps_its_bytes() {
        let mut other = FakeGame::new(IMAGE, vec![0; 8_000_000]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            TrophyDrag::KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        let at = IMAGE + TrophyDrag::KNOWN.site;
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_call = game(IMAGE);
        no_call.writes_allowed = 1;
        for (game, why) in [
            (&mut no_page, "no memory could be allocated in the game"),
            (&mut no_routine, "the routine could not be written"),
            (&mut no_call, "the call to the routine could not be written"),
        ] {
            let site = game.at(at, 5);
            assert_eq!(Err(why.to_string()), TrophyDrag::KNOWN.apply(game));
            assert_eq!(site, game.at(at, 5));
        }
    }
}
