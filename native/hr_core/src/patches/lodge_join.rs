use crate::game::{Game, Outcome, check_all, d, h};

/// In a multiplayer game the handler of the host's answer to a guest's lodge click sets the base position and stops: the step that tells the page's side to load the lodge is missing, so the click does nothing
/// and the host counts one more player in that lodge. The jump that ends the handler's body is pointed at a 33-byte routine that queues the lodge load with the answer's owner, lodge, place and permission
/// through the game's own queue routine, then jumps to where the handler ended; a refusal queues the load with "no", which the game answers with the page's "overcrowded" text.
/// Every value is checked before anything is written; on any other value nothing is written.
/// The host's game never runs this handling, so only the joining player needs the fix.
#[derive(Debug, Clone, Copy)]
pub struct LodgeJoin {
    /// Offset from the image base of the jump that ends the handler's body: only its 4-byte displacement is changed.
    pub site: u32,
    /// Offset where that jump goes (the end of the handler), where the routine jumps back to.
    pub back: u32,
    /// Offset of the game's function that returns its page command queue (no arguments, the queue in `eax`).
    pub instance: u32,
    /// Offset of the game's function that queues a lodge load (the queue in `esi`, the owner, the lodge, the place and the permission on the stack, which it removes).
    pub push: u32,
    /// The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex.
    pub checks: &'static [(u32, &'static str)],
}

impl LodgeJoin {
    pub const KNOWN: Self = Self {
        site: 1345943,
        back: 1347657,
        instance: 375120,
        push: 376848,
        checks: &[
            // the call of the lodge manager's getter, the base position's address into edx, the manager into ecx, the call that sets the base position, and the jump that ends the handler's body (the site)
            (
                1345928,
                "E8 93 52 F3 FF 8D 55 20 8B C8 E8 B9 C1 F0 FF E9 AD 06 00 00",
            ),
            // the function that returns the queue
            (375120, "B8 01 00 00 00 84 05"),
            // the queue routine: its frame start, and (after one address that is relocated) the exception frame setup and 256 bytes of locals
            (376848, "6A FF 68"),
            (376855, "64 A1 00 00 00 00 50 81 EC 00 01 00 00"),
            // the routine reads its fourth argument, the permission, as one byte
            (376917, "80 BC 24 24 01 00 00 00"),
            // and returns removing its four arguments
            (377164, "C2 10 00"),
        ],
    };

    /// The routine's size.
    pub const SIZE: usize = 33;

    /// push esi; push the answer's permission (a byte), place, lodge and owner; call the function that returns the queue; mov esi, eax; call the queue routine; pop esi; jmp the end of the handler.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let to = |target: u32, end: u32| {
            d(image
                .wrapping_add(target)
                .wrapping_sub(page.wrapping_add(end)))
        };
        let mut c = h("56 0FB6451C 50 FF7518 FF7514 FF7510 E8");
        c.extend(to(self.instance, 20));
        c.extend(h("8BF0 E8"));
        c.extend(to(self.push, 27));
        c.extend(h("5E E9"));
        c.extend(to(self.back, 33));
        c
    }

    /// Checks every place, then writes the routine and points the jump at it; nothing is written unless every check passed.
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
        // only the jump's 4-byte displacement changes, after the opcode: until this write lands no code points at the routine
        let site = image.wrapping_add(self.site);
        if game.write(
            site.wrapping_add(1),
            &d(page.wrapping_sub(site.wrapping_add(5))),
        ) {
            Ok(())
        } else {
            Err("the jump could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    fn u32_at(b: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    const JOIN: LodgeJoin = LodgeJoin {
        site: 5600,
        back: 6000,
        instance: 6200,
        push: 6400,
        checks: &[
            (
                5585,
                "E8 93 52 F3 FF 8D 55 20 8B C8 E8 B9 C1 F0 FF E9 8B 01 00 00",
            ),
            (6200, LodgeJoin::KNOWN.checks[1].1),
            (6400, LodgeJoin::KNOWN.checks[2].1),
            (6407, LodgeJoin::KNOWN.checks[3].1),
            (6469, LodgeJoin::KNOWN.checks[4].1),
            (6716, LodgeJoin::KNOWN.checks[5].1),
        ],
    };

    fn place(memory: &mut [u8], checks: &[(u32, &str)]) {
        for (at, e) in checks {
            let b = h(e);
            memory[*at as usize..*at as usize + b.len()].copy_from_slice(&b);
        }
    }

    fn game(image: u32) -> FakeGame {
        let mut g = FakeGame::new(image, vec![0; 8192]);
        place(&mut g.memory, JOIN.checks);
        g
    }

    #[test]
    fn the_routine_is_the_expected_bytes_at_any_base() {
        assert_eq!(
            "560FB6451C50FF7518FF7514FF7510E83CB945FC8BF0E8F5BF45FC5EE9289054FC",
            hex(&LodgeJoin::KNOWN.code(4194304, 67108864))
        );
        assert_eq!(
            "560FB6451C50FF7518FF7514FF7510E83CB905048BF0E8F5BF05045EE928901404",
            hex(&LodgeJoin::KNOWN.code(134217728, 67108864))
        );
        assert_eq!(LodgeJoin::SIZE, LodgeJoin::KNOWN.code(0, 0).len());
        assert_eq!(33, LodgeJoin::SIZE);
        assert_eq!(6, LodgeJoin::KNOWN.checks.len());
    }

    #[test]
    fn the_routine_decodes_whole() {
        for (image, page) in [(IMAGE, PAGE), (134217728, PAGE)] {
            let code = LodgeJoin::KNOWN.code(image, page);
            let mut dec =
                iced_x86::Decoder::with_ip(32, &code, page as u64, iced_x86::DecoderOptions::NONE);
            while dec.can_decode() {
                assert!(!dec.decode().is_invalid());
            }
            assert_eq!(code.len(), dec.position());
        }
    }

    #[test]
    fn the_routine_calls_and_jumps_to_the_checked_functions_and_the_handlers_end() {
        let k = LodgeJoin::KNOWN;
        for (image, page) in [(IMAGE, PAGE), (134217728, PAGE), (IMAGE, 2147483648)] {
            let code = k.code(image, page);
            assert_eq!(232, code[15]);
            assert_eq!(
                image + k.instance,
                (page + 20).wrapping_add(u32_at(&code, 16))
            );
            assert_eq!(232, code[22]);
            assert_eq!(image + k.push, (page + 27).wrapping_add(u32_at(&code, 23)));
            assert_eq!(233, code[28]);
            assert_eq!(image + k.back, (page + 33).wrapping_add(u32_at(&code, 29)));
        }
    }

    #[test]
    fn the_real_checks_end_where_the_jump_is() {
        let k = LodgeJoin::KNOWN;
        let (at, e) = k.checks[0];
        let b = h(e);
        assert_eq!(k.site, at + 15);
        assert_eq!(233, b[15]);
        assert_eq!(k.back, k.site.wrapping_add(5).wrapping_add(u32_at(&b, 16)));
        assert_eq!(k.instance, k.checks[1].0);
        assert_eq!(k.push, k.checks[2].0);
        assert_eq!(k.push + 7, k.checks[3].0);
        assert_eq!(k.push + 69, k.checks[4].0);
        assert_eq!(k.push + 316, k.checks[5].0);
        assert_eq!(h("80 BC 24 24 01 00 00 00"), h(k.checks[4].1));
        assert_eq!(16, h(k.checks[5].1)[1]);
    }

    #[test]
    fn the_real_patch_runs_on_an_image_built_from_its_own_checks() {
        let k = LodgeJoin::KNOWN;
        let mut memory = vec![0; 1_500_000];
        place(&mut memory, k.checks);
        let mut g = FakeGame::new(IMAGE, memory);
        assert_eq!(Ok(()), k.apply(&mut g));
        assert_eq!(
            vec![PAGE, IMAGE + k.site + 1],
            g.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
        assert_eq!(k.code(IMAGE, PAGE), g.writes[0].1);
        assert_eq!(
            PAGE.wrapping_sub(IMAGE + k.site + 5),
            u32_at(&g.writes[1].1, 0)
        );
    }

    #[test]
    fn on_the_expected_bytes_the_jump_points_at_the_routine() {
        for image in [IMAGE, 134217728] {
            let mut g = game(image);
            let before = g.memory.clone();
            assert_eq!(Ok(()), JOIN.apply(&mut g));
            assert_eq!(
                vec![PAGE, image + 5601],
                g.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(JOIN.code(image, PAGE), g.writes[0].1);
            assert_eq!(4, g.writes[1].1.len());
            assert_eq!(LodgeJoin::SIZE, g.allocated);
            assert!(!g.last_writable);
            let jump = g.at(image + 5600, 5);
            assert_eq!(233, jump[0]);
            assert_eq!(PAGE, (image + 5605).wrapping_add(u32_at(&jump, 1)));
            for i in 0..before.len() {
                if !(5601..=5604).contains(&i) {
                    assert_eq!(before[i], g.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_checked_place_writes_nothing() {
        for n in 1..=6 {
            for last in [false, true] {
                let mut g = game(IMAGE);
                let (at, e) = JOIN.checks[n - 1];
                let i = at as usize + if last { h(e).len() - 1 } else { 0 };
                g.memory[i] = g.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    JOIN.apply(&mut g)
                );
                assert!(g.writes.is_empty());
                assert_eq!(0, g.allocated);
            }
        }
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        for n in 1..=6 {
            let mut checks = JOIN.checks.to_vec();
            checks[n - 1] = (8190, "00 00 00 00");
            let patch = LodgeJoin {
                checks: checks.leak(),
                ..JOIN
            };
            let mut g = game(IMAGE);
            assert_eq!(
                Err(format!("check {n} could not be read")),
                patch.apply(&mut g)
            );
            assert!(g.writes.is_empty());
            assert_eq!(0, g.allocated);
        }
        let mut unknown = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            JOIN.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());
    }

    #[test]
    fn a_second_application_changes_nothing() {
        let mut g = game(IMAGE);
        assert_eq!(Ok(()), JOIN.apply(&mut g));
        let memory = g.memory.clone();
        assert_eq!(Err("check 1 holds other values".into()), JOIN.apply(&mut g));
        assert_eq!(2, g.writes.len());
        assert_eq!(LodgeJoin::SIZE, g.allocated);
        assert_eq!(memory, g.memory);
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_jump_keeps_its_bytes() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_jump = game(IMAGE);
        no_jump.writes_allowed = 1;
        for (g, why) in [
            (&mut no_page, "no memory could be allocated in the game"),
            (&mut no_routine, "the routine could not be written"),
            (&mut no_jump, "the jump could not be written"),
        ] {
            let jump = g.at(IMAGE + 5600, 5);
            assert_eq!(Err(why.to_string()), JOIN.apply(g));
            assert_eq!(jump, g.at(IMAGE + 5600, 5));
        }
        assert!(no_page.writes.is_empty());
        assert!(no_routine.writes.is_empty());
        assert_eq!(
            vec![PAGE],
            no_jump.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
    }
}
