use crate::game::{Game, Outcome, check_all, d, h};

/// A mission can make its animal call and then wait for the call to end. While it waits it looks at its animal at every animal call, without testing that the animal still exists: with the animal removed first, the game closed with an access violation.
/// The same code is in the handler for mission animals and in the one for mission waterfowl. The load of the animal's character at each is pointed at a routine that loads it as before and, when the animal is gone, leaves the handler by its own way out, so the call is ignored.
/// Every place of both is checked before anything is written; on any other exe or any other value nothing is written.
/// A mission that waited for a removed animal's call does not go on; the hunt does.
#[derive(Debug, Clone, Copy)]
pub struct MissionCall {
    pub animal: Place,
    pub waterfowl: Place,
    pub checks: &'static [(u32, &'static str)],
}

/// One handler: the six-byte load that is replaced (its own bytes, and the test of the loaded register) and the way out.
#[derive(Debug, Clone, Copy)]
pub struct Place {
    pub site: u32,
    pub load: &'static str,
    pub test: &'static str,
    pub exit: u32,
}

impl MissionCall {
    pub const KNOWN: Self = Self {
        animal: Place {
            site: 99535,
            load: "8B 91 6C 12 00 00",
            test: "85 D2",
            exit: 99570,
        },
        waterfowl: Place {
            site: 145857,
            load: "8B 8A 6C 12 00 00",
            test: "85 C9",
            exit: 145892,
        },
        checks: &[
            // the mission animals' handler: waiting for the call, the call's data, the first of the mission's animals
            (
                99507,
                "80 BD E1 00 00 00 00 74 36 8B 44 24 14 85 C0 74 2E 8B 4D 54 8B 91 B8 11 00 00 8B 0A",
            ),
            // the replaced load
            (99535, "8B 91 6C 12 00 00"),
            // its use, the message and the way out
            (
                99541,
                "8B 4A 0C 3B 48 04 75 15 6A 00 8D 95 7C 01 00 00 52 E8 35 7E 68 00 C6 85 E1 00 00 00 00 5F 5D 5B C2 08 00",
            ),
            // the mission waterfowl's handler, the same three places
            (
                145830,
                "80 BF E1 00 00 00 00 74 35 8B 45 0C 85 C0 74 2E 8B 57 54 8B 8A B8 11 00 00 8B 11",
            ),
            (145857, "8B 8A 6C 12 00 00"),
            (
                145863,
                "8B 51 0C 3B 50 04 75 15 6A 00 8D 87 64 01 00 00 50 E8 43 C9 67 00 C6 87 E1 00 00 00 00 5F 5E 5B 8B E5 5D C2 08 00",
            ),
        ],
    };

    /// The size of one handler's routine; the page holds the animals' and then the waterfowl's.
    pub const ROUTINE: usize = 19;
    pub const SIZE: usize = 2 * Self::ROUTINE;

    /// The routines for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = Vec::with_capacity(Self::SIZE);
        for place in [self.animal, self.waterfowl] {
            // the load (replaced code); with an animal, return to its use
            c.extend(h(place.load));
            c.extend(h(place.test));
            c.extend(h("7401 C3"));
            // the animal is gone: drop the return address and leave the handler
            c.extend(h("83C404 E9"));
            let next = page.wrapping_add(c.len() as u32 + 4);
            c.extend(d(image.wrapping_add(place.exit).wrapping_sub(next)));
        }
        c
    }

    /// Checks every place, then writes the routines and points both sites at them; nothing is written unless every check passed.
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
        for (i, place) in [self.animal, self.waterfowl].into_iter().enumerate() {
            let site = image.wrapping_add(place.site);
            let routine = page.wrapping_add((i * Self::ROUTINE) as u32);
            // a call to the routine, then one filler byte
            let mut call = h("E8");
            call.extend(d(routine.wrapping_sub(site.wrapping_add(5))));
            call.push(0x90);
            if !game.write(site, &call) {
                return Err(if i == 0 {
                    "the call to the routine could not be written".into()
                } else {
                    "the call for mission waterfowl could not be written; the one for mission animals is in place"
                        .into()
                });
            }
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};

    fn u32_at(b: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 150_000];
        for (at, expected) in MissionCall::KNOWN.checks {
            let e = h(expected);
            memory[*at as usize..][..e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn each_site_calls_its_routine_and_nothing_else_changes() {
        for image in [IMAGE, 134217728] {
            let known = MissionCall::KNOWN;
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), known.apply(&mut game));
            let sites = [known.animal.site, known.waterfowl.site];
            assert_eq!(
                vec![PAGE, image + sites[0], image + sites[1]],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(known.code(image, PAGE), game.writes[0].1);
            for (i, site) in sites.into_iter().enumerate() {
                let call = &game.writes[i + 1].1;
                assert_eq!(6, call.len());
                assert_eq!([232, 144], [call[0], call[5]]);
                assert_eq!(
                    PAGE + (i * MissionCall::ROUTINE) as u32,
                    (image + site + 5).wrapping_add(u32_at(call, 1))
                );
            }
            for (i, b) in before.iter().enumerate() {
                if !sites
                    .iter()
                    .any(|&s| (s as usize..s as usize + 6).contains(&i))
                {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn each_routine_loads_as_before_returns_with_an_animal_and_leaves_without_one() {
        use iced_x86::{Mnemonic, Register};
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864)] {
            let known = MissionCall::KNOWN;
            let code = known.code(image, page);
            assert_eq!(MissionCall::SIZE, code.len());
            let expected = [
                h("8B 91 6C 12 00 00 85 D2 74 01 C3 83 C4 04 E9"),
                d((image + 99570).wrapping_sub(page + 19)).to_vec(),
                h("8B 8A 6C 12 00 00 85 C9 74 01 C3 83 C4 04 E9"),
                d((image + 145892).wrapping_sub(page + 38)).to_vec(),
            ];
            assert_eq!(expected.concat(), code);
            let mut decoder =
                iced_x86::Decoder::with_ip(32, &code, page as u64, iced_x86::DecoderOptions::NONE);
            for (place, loaded) in [
                (known.animal, Register::EDX),
                (known.waterfowl, Register::ECX),
            ] {
                let load = decoder.decode();
                assert_eq!(Mnemonic::Mov, load.mnemonic());
                assert_eq!(loaded, load.op0_register());
                let test = decoder.decode();
                assert_eq!(Mnemonic::Test, test.mnemonic());
                assert_eq!([loaded, loaded], [test.op0_register(), test.op1_register()]);
                let gone = decoder.decode();
                assert_eq!(Mnemonic::Je, gone.mnemonic());
                assert_eq!(Mnemonic::Ret, decoder.decode().mnemonic());
                assert_eq!(decoder.ip(), gone.near_branch_target());
                let drop = decoder.decode();
                assert_eq!(Mnemonic::Add, drop.mnemonic());
                assert_eq!(4, drop.immediate8to32());
                assert_eq!(
                    (image + place.exit) as u64,
                    decoder.decode().near_branch_target()
                );
            }
            assert_eq!(MissionCall::SIZE, decoder.position());
        }
    }

    #[test]
    fn the_replaced_bytes_are_the_checked_load_and_the_way_out_is_the_handler_s_own() {
        let known = MissionCall::KNOWN;
        for (place, n) in [(known.animal, 0), (known.waterfowl, 3)] {
            assert_eq!(place.site, known.checks[n + 1].0);
            assert_eq!(h(place.load), h(known.checks[n + 1].1));
            // the use after the load jumps to the way out when the call is another animal's
            let after = h(known.checks[n + 2].1);
            assert_eq!(117, after[6]);
            assert_eq!(place.exit, known.checks[n + 2].0 + 8 + after[7] as u32);
        }
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing() {
        for (n, (at, expected)) in MissionCall::KNOWN.checks.iter().enumerate() {
            for k in 0..h(expected).len() {
                let mut game = game(IMAGE);
                game.memory[*at as usize + k] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    MissionCall::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn another_exe_no_memory_and_failed_writes_are_reported() {
        let mut other = FakeGame::new(IMAGE, vec![0; 150_000]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            MissionCall::KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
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
            assert_eq!(Err(why.to_string()), MissionCall::KNOWN.apply(game));
        }
        let mut second = game(IMAGE);
        second.writes_allowed = 2;
        let known = MissionCall::KNOWN;
        let [animal, fowl] = [known.animal, known.waterfowl].map(|p| IMAGE + p.site);
        let before = second.at(fowl, 6);
        assert_eq!(
            Err("the call for mission waterfowl could not be written; the one for mission animals is in place".into()),
            MissionCall::KNOWN.apply(&mut second)
        );
        assert_eq!(232, second.at(animal, 1)[0]);
        assert_eq!(before, second.at(fowl, 6));
    }
}
