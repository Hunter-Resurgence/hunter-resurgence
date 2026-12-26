use crate::game::{Game, Outcome, check_all, d, h};

/// In a multiplayer game a guest's retrieving dog read the answer of its previous retrieve, as nothing clears the dog's answer field between two retrieves.
/// The one call where the game asks the host that question is pointed at a 15-byte routine that clears the field (the dog in `esi`) and jumps to the game's own function, which sees the registers and the stack a direct call would leave.
/// Every value is checked before anything is written; on any other value nothing is written.
/// Seen as: after a refused pick-up the next retrieve failed right at the bird; after a yes the dog could take a bird the host's dog already held. Only the dog owner's game needs the fix.
#[derive(Debug, Clone, Copy)]
pub struct DogAnswer {
    /// Offset from the image base of the call to the game's function that sends the question: only its 4-byte target is changed.
    pub site: u32,
    /// Offset of that function, which the routine jumps to.
    pub target: u32,
    /// The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex.
    pub checks: &'static [(u32, &'static str)],
}

impl DogAnswer {
    pub const KNOWN: Self = Self {
        site: 3764403,
        target: 2703488,
        checks: &[
            // the dog owner's push of the population id, the dog getter, the bird's index to edx, the dog from the getter to esi, the call (to the function), and the retrieve state 5 set after it
            (
                3764387,
                "50 51 8B CB E8 B4 64 EC FF 8B D6 83 C4 04 8B F0 E8 C8 CF EF FF C7 87 9C 00 00 00 05 00 00 00",
            ),
            // the function: its first instructions take the dog from esi
            (2703488, "83 EC 18 85 F6 74 05 8D 4E 14"),
            // the dog's setup, which writes the query id at +168 and the answer at +172, the field the routine clears
            (2691708, "89 BE A8 00 00 00 89 9E AC 00 00 00"),
        ],
    };

    /// The routine's size.
    pub const SIZE: usize = 15;

    /// mov dword ptr [esi+172], 0; jmp the function.
    /// 0 is the game's "no answer yet", so the dog waits at the bird for the host's answer (one that leaves meanwhile leaves it waiting until its owner's next command).
    /// Cleared before the question goes out, not after: the host's own dog is answered inside that call.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = h("C786AC000000 00000000 E9");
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
        // only the call's 4-byte target changes, after the opcode: until this write lands no code points at the routine
        let site = image.wrapping_add(self.site);
        if game.write(
            site.wrapping_add(1),
            &d(page.wrapping_sub(site.wrapping_add(5))),
        ) {
            Ok(())
        } else {
            Err("the call could not be written".into())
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

    const DOG: DogAnswer = DogAnswer {
        site: 3000,
        target: 3300,
        checks: &[
            (
                2984,
                "50 51 8B CB E8 B4 64 EC FF 8B D6 83 C4 04 8B F0 E8 27 01 00 00 C7 87 9C 00 00 00 05 00 00 00",
            ),
            (3300, DogAnswer::KNOWN.checks[1].1),
            (3400, DogAnswer::KNOWN.checks[2].1),
        ],
    };

    fn game(image: u32) -> FakeGame {
        let mut g = FakeGame::new(image, vec![0; 8192]);
        for (at, e) in DOG.checks {
            let b = h(e);
            g.memory[*at as usize..*at as usize + b.len()].copy_from_slice(&b);
        }
        g
    }

    #[test]
    fn the_routine_is_the_expected_bytes_at_any_base() {
        assert_eq!(
            "C786AC00000000000000E9714069FC",
            hex(&DogAnswer::KNOWN.code(4194304, 67108864))
        );
        assert_eq!(
            "C786AC00000000000000E971402904",
            hex(&DogAnswer::KNOWN.code(134217728, 67108864))
        );
        assert_eq!(DogAnswer::SIZE, DogAnswer::KNOWN.code(0, 0).len());
        assert_eq!(15, DogAnswer::SIZE);
        assert_eq!(3, DogAnswer::KNOWN.checks.len());
    }

    #[test]
    fn the_routine_decodes_whole() {
        for (image, page) in [(IMAGE, PAGE), (134217728, PAGE)] {
            let code = DogAnswer::KNOWN.code(image, page);
            let mut dec =
                iced_x86::Decoder::with_ip(32, &code, page as u64, iced_x86::DecoderOptions::NONE);
            while dec.can_decode() {
                assert!(!dec.decode().is_invalid());
            }
            assert_eq!(code.len(), dec.position());
        }
    }

    #[test]
    fn the_real_checks_end_where_the_call_is() {
        let k = DogAnswer::KNOWN;
        let (at, e) = k.checks[0];
        let b = h(e);
        assert_eq!(k.site, at + 16);
        assert_eq!(232, b[16]);
        assert_eq!(
            k.target,
            k.site.wrapping_add(5).wrapping_add(u32_at(&b, 17))
        );
        assert_eq!(k.target, k.checks[1].0);
    }

    #[test]
    fn the_real_patch_runs_on_an_image_built_from_its_own_checks() {
        let k = DogAnswer::KNOWN;
        let mut memory = vec![0; 4_000_000];
        for (at, e) in k.checks {
            let b = h(e);
            memory[*at as usize..*at as usize + b.len()].copy_from_slice(&b);
        }
        let mut g = FakeGame::new(IMAGE, memory);
        assert_eq!(Ok(()), k.apply(&mut g));
        assert_eq!(
            vec![PAGE, IMAGE + k.site + 1],
            g.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
        assert_eq!(k.code(IMAGE, PAGE), g.writes[0].1);
    }

    #[test]
    fn on_the_expected_bytes_the_call_points_at_the_routine() {
        for image in [IMAGE, 134217728] {
            let mut g = game(image);
            let before = g.memory.clone();
            assert_eq!(Ok(()), DOG.apply(&mut g));
            assert_eq!(
                vec![PAGE, image + 3001],
                g.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(DOG.code(image, PAGE), g.writes[0].1);
            assert_eq!(4, g.writes[1].1.len());
            assert_eq!(DogAnswer::SIZE, g.allocated);
            assert!(!g.last_writable);
            let call = g.at(image + 3000, 5);
            assert_eq!(232, call[0]);
            assert_eq!(PAGE, (image + 3005).wrapping_add(u32_at(&call, 1)));
            let code = g.writes[0].1.clone();
            assert_eq!(image + 3300, (PAGE + 15).wrapping_add(u32_at(&code, 11)));
            for i in 0..before.len() {
                if !(3001..=3004).contains(&i) {
                    assert_eq!(before[i], g.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_checked_place_writes_nothing() {
        for n in 1..=3 {
            for last in [false, true] {
                let mut g = game(IMAGE);
                let (at, e) = DOG.checks[n - 1];
                let i = at as usize + if last { h(e).len() - 1 } else { 0 };
                g.memory[i] = g.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    DOG.apply(&mut g)
                );
                assert!(g.writes.is_empty());
                assert_eq!(0, g.allocated);
            }
        }
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        for n in 1..=3 {
            let mut checks = DOG.checks.to_vec();
            checks[n - 1] = (8190, "00 00 00 00");
            let patch = DogAnswer {
                checks: checks.leak(),
                ..DOG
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
            DOG.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());
    }

    #[test]
    fn a_second_application_changes_nothing() {
        let mut g = game(IMAGE);
        assert_eq!(Ok(()), DOG.apply(&mut g));
        let memory = g.memory.clone();
        assert_eq!(Err("check 1 holds other values".into()), DOG.apply(&mut g));
        assert_eq!(2, g.writes.len());
        assert_eq!(DogAnswer::SIZE, g.allocated);
        assert_eq!(memory, g.memory);
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_call_keeps_its_bytes() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_call = game(IMAGE);
        no_call.writes_allowed = 1;
        for (g, why) in [
            (&mut no_page, "no memory could be allocated in the game"),
            (&mut no_routine, "the routine could not be written"),
            (&mut no_call, "the call could not be written"),
        ] {
            let call = g.at(IMAGE + 3000, 5);
            assert_eq!(Err(why.to_string()), DOG.apply(g));
            assert_eq!(call, g.at(IMAGE + 3000, 5));
        }
        assert!(no_page.writes.is_empty());
        assert!(no_routine.writes.is_empty());
        assert_eq!(
            vec![PAGE],
            no_call.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
    }
}
