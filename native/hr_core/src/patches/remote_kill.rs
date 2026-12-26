use crate::game::{Game, Outcome, check_all, d, expect, find, h};

/// In a multiplayer game only the host decides that an animal dies, but a guest's game ignored the host's death message for an animal it owned: the animal stayed alive on the guest's screen and the guest's updates
/// turned the host's dead copy back to alive. Two calls of the game are pointed at two routines in one page. The guest's routine, at the handling of the death message, first hands an animal the guest owns
/// to the game that sent the death (through the game's own change of owner), then jumps to the game's handling unchanged. The host's routine, at the state change in the handling of another game's state of an animal,
/// keeps a dead animal dead on the host (only "harvested" passes). Every value is checked, and each of the two calls must be in the game's code exactly once, before anything is written.
/// A guest owns an animal he shot, or one the host hands to him because the host is far away.
#[derive(Debug, Clone, Copy)]
pub struct RemoteKill {
    /// Offset from the image base of the game's code section, where each of the first two checks must be found once.
    pub code: u32,
    /// Its size in bytes.
    pub code_size: u32,
    /// Offset of the call of `kill` in the game's handling of the death message: only its 4-byte target is changed, to the guest's routine.
    pub guest_site: u32,
    /// Offset of the call of `set_state` in the game's handling of another game's state of an animal: only its 4-byte target is changed, to the host's routine.
    pub host_site: u32,
    /// Offset of the game's byte that is not zero on the host.
    pub host_flag: u32,
    /// Offset of the game's test whether another game owns the animal (the animal in `ecx`, the answer in `al`).
    pub is_remote: u32,
    /// Offset of the game's change of owner, which tells the other games (the animal in `ecx`, the owner and a flag on the stack, which it removes).
    pub set_owner: u32,
    /// Offset of the game's handling of a kill (the animal in `eax`, four arguments on the stack), which the guest's routine jumps to.
    pub kill: u32,
    /// Offset of the game's state change (the animal in `eax`, the state in `edx`), which the host's routine jumps to.
    pub set_state: u32,
    /// The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex, where `@N` stands for the 4 bytes of the image base plus `N`.
    /// The first ends with the guest's call, the second with the host's.
    pub checks: &'static [(u32, &'static str)],
}

/// The 4-byte target of a call or jump ending at `end` that reaches `target`.
fn rel_to(target: u32, end: u32) -> [u8; 4] {
    d(target.wrapping_sub(end))
}

impl RemoteKill {
    pub const KNOWN: Self = Self {
        code: 4096,
        code_size: 9798756,
        guest_site: 1339868,
        host_site: 2596239,
        host_flag: 12833191,
        is_remote: 2439360,
        set_owner: 2440352,
        kill: 2470800,
        set_state: 2466160,
        checks: &[
            // the guest's call: the death message's arguments pushed (the sender from the message's header second), the animal to eax, the call of the game's handling of the kill
            (
                1339852,
                "0F B6 55 18 8D 4D 1C 51 8B 4B 04 52 51 50 8B C6 E8 AF 41 11 00",
            ),
            // the host's call: the incoming state to edx, the animal to eax, the call of the game's state change
            (
                2596210,
                "8B 0E 8B 91 88 12 00 00 83 7A 08 0B 74 14 C0 E0 04 0F B6 D0 0F B6 44 24 0C 0B D0 8B C1 E8 DC 03 FE FF",
            ),
            // the game's handling of the kill: its first instructions take the animal from eax
            (2470800, "51 0F 57 C0 56 57 8B F8 F3 0F 11 87 00 12 00 00"),
            // the whole owner test: the animal in ecx, the answer in al
            (
                2439360,
                "A1 @16310268 85 C0 75 0D 68 @10762532 E8 CD C2 23 00 83 C4 04 8B 40 20 8B 91 D0 13 00 00 3B 90 A0 01 00 00 0F 95 C0 C3",
            ),
            // the change of owner: its start (the animal in ecx) and its end (it removes its two arguments)
            (
                2440352,
                "83 EC 4C A1 @12825424 33 C4 89 44 24 44 53 55 56 57 8B F9",
            ),
            (
                2440888,
                "54 5F 5E 5D 5B 33 CC E8 95 5F 5B 00 83 C4 4C C2 08 00",
            ),
            // a test of the host's byte in the game's own code, which shows its place
            (2443475, "80 3D @12833191 00 74 24 F3 0F 10 8E A8 00 00 00"),
            // the state change's first instructions: the animal in eax, the state in edx
            (2466160, "8B 88 88 12 00 00 3B 51 08 74 64"),
        ],
    };

    /// The host's routine starts this many bytes into the page, after the guest's (41 bytes) and a filler.
    pub const HOST_AT: usize = 48;
    /// The whole of both routines.
    pub const SIZE: usize = 80;

    /// The two routines for an image loaded at `image`, written at `page`: the guest's, then the host's at `HOST_AT`.
    pub fn routines(&self, image: u32, page: u32) -> Vec<u8> {
        let flag = d(image.wrapping_add(self.host_flag));
        let mut c = Vec::with_capacity(Self::SIZE);
        // the guest's: cmp byte [the host's byte], 0; jne to the last jump (the host: as before); push eax (the animal); mov ecx, eax; call the owner test
        c.extend(h("803D"));
        c.extend(flag);
        c.extend(h("00 751B 50 8BC8 E8"));
        c.extend(rel_to(
            image.wrapping_add(self.is_remote),
            page.wrapping_add(17),
        ));
        // test al, al; jne to the pop (another game owns it: as before); mov ecx, [esp] (the animal); push 0; push [esp+16] (the death's sender); call the change of owner
        c.extend(h("84C0 750E 8B0C24 6A00 FF742410 E8"));
        c.extend(rel_to(
            image.wrapping_add(self.set_owner),
            page.wrapping_add(35),
        ));
        // pop eax (the animal); jmp the game's handling of the kill: it sees eax and the stack exactly as the direct call leaves them; on the owner's path ecx and edx were changed by the two calls before, and it does not read them
        c.extend(h("58 E9"));
        c.extend(rel_to(image.wrapping_add(self.kill), page.wrapping_add(41)));
        c.extend(h("CCCCCCCCCCCCCC"));
        // the host's: cmp byte [the host's byte], 0; je to the jump (a guest: as before); mov ecx, [eax+4744] (the animal's state); cmp dword [ecx+8], 7 (dead); jne to the jump
        c.extend(h("803D"));
        c.extend(flag);
        c.extend(h("00 7412 8B8888120000 83790807 7506"));
        // cmp edx, 11 (harvested); je to the jump; ret (the animal stays dead); jmp the game's state change
        c.extend(h("83FA0B 7401 C3 E9"));
        c.extend(rel_to(
            image.wrapping_add(self.set_state),
            page.wrapping_add(Self::SIZE as u32),
        ));
        c
    }

    /// Checks every place and that the two calls are each in the game's code once, then writes the routines and points the two calls at them; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let Some(code) = game.read(image.wrapping_add(self.code), self.code_size as usize) else {
            return Err("the game's code could not be read".into());
        };
        for i in 0..2 {
            let places = find(
                &code,
                &expect(self.checks[i].1, image),
                image.wrapping_add(self.code),
            )
            .len();
            if places != 1 {
                return Err(format!(
                    "check {} is found {places} times in the game's code, not once",
                    i + 1
                ));
            }
        }
        let page = game.allocate(Self::SIZE, false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(page, &self.routines(image, page)) {
            return Err("the routines could not be written".into());
        }
        // only each call's 4-byte target changes, after the routines: the host's first, which alone only keeps an animal the host killed dead there, so a failure before the guest's leaves the guest's game as before
        let host = image.wrapping_add(self.host_site);
        if !game.write(
            host.wrapping_add(1),
            &rel_to(
                page.wrapping_add(Self::HOST_AT as u32),
                host.wrapping_add(5),
            ),
        ) {
            return Err("the host's call could not be written".into());
        }
        let guest = image.wrapping_add(self.guest_site);
        if game.write(guest.wrapping_add(1), &rel_to(page, guest.wrapping_add(5))) {
            Ok(())
        } else {
            Err("the guest's call could not be written (the host's is)".into())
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

    fn target(bytes: &[u8], at: usize, address: u32) -> u32 {
        address
            .wrapping_add(at as u32 + 5)
            .wrapping_add(u32_at(bytes, at + 1))
    }

    const REMOTE: RemoteKill = RemoteKill {
        code: 0,
        code_size: 8192,
        guest_site: 4016,
        host_site: 4129,
        host_flag: 6000,
        is_remote: 5100,
        set_owner: 5200,
        kill: 5000,
        set_state: 5300,
        checks: &[
            (
                4000,
                "0F B6 55 18 8D 4D 1C 51 8B 4B 04 52 51 50 8B C6 E8 D3 03 00 00",
            ),
            (
                4100,
                "8B 0E 8B 91 88 12 00 00 83 7A 08 0B 74 14 C0 E0 04 0F B6 D0 0F B6 44 24 0C 0B D0 8B C1 E8 8E 04 00 00",
            ),
            (5000, RemoteKill::KNOWN.checks[2].1),
            (5100, RemoteKill::KNOWN.checks[3].1),
            (5200, RemoteKill::KNOWN.checks[4].1),
            (5250, RemoteKill::KNOWN.checks[5].1),
            (5400, "80 3D @6000 00 74 24 F3 0F 10 8E A8 00 00 00"),
            (5300, RemoteKill::KNOWN.checks[7].1),
        ],
    };

    fn built(patch: &RemoteKill, image: u32, size: usize) -> FakeGame {
        let mut g = FakeGame::new(image, vec![0; size]);
        for (at, e) in patch.checks {
            let b = expect(e, image);
            g.memory[*at as usize..*at as usize + b.len()].copy_from_slice(&b);
        }
        g
    }

    fn game(image: u32) -> FakeGame {
        built(&REMOTE, image, 8192)
    }

    fn addresses(g: &FakeGame) -> Vec<u32> {
        g.writes.iter().map(|w| w.0).collect()
    }

    #[test]
    fn the_routines_are_the_specified_bytes_for_any_image_and_page() {
        assert_eq!(
            "803DA7D1030100751B508BC8E8AF3865F084C0750E8B0C246A00FF742410E87D3C65F058E967B365F0"
                .to_string()
                + "CCCCCCCCCCCCCC"
                + "803DA7D103010074128B888812000083790807750683FA0B7401C3E920A165F0",
            hex(&RemoteKill::KNOWN.routines(4194304, 268435456))
        );
        assert_eq!(
            "803DA7D1C30800751B508BC8E8AF38250484C0750E8B0C246A00FF742410E87D3C250458E967B32504"
                .to_string()
                + "CCCCCCCCCCCCCC"
                + "803DA7D1C3080074128B888812000083790807750683FA0B7401C3E920A12504",
            hex(&RemoteKill::KNOWN.routines(134217728, 67108864))
        );
        assert_eq!(RemoteKill::SIZE, RemoteKill::KNOWN.routines(0, 0).len());
        assert_eq!((48, 80), (RemoteKill::HOST_AT, RemoteKill::SIZE));
        assert_eq!(8, RemoteKill::KNOWN.checks.len());
    }

    #[test]
    fn the_routines_decode_whole() {
        for (image, page) in [(IMAGE, PAGE), (134217728, PAGE)] {
            let code = RemoteKill::KNOWN.routines(image, page);
            let mut dec =
                iced_x86::Decoder::with_ip(32, &code, page as u64, iced_x86::DecoderOptions::NONE);
            while dec.can_decode() {
                assert!(!dec.decode().is_invalid());
            }
            assert_eq!(code.len(), dec.position());
        }
    }

    #[test]
    fn the_real_checks_end_where_the_calls_are_and_their_targets_are_the_checked_functions() {
        let k = RemoteKill::KNOWN;
        let (guest, host) = (h(k.checks[0].1), h(k.checks[1].1));
        assert_eq!(k.guest_site, k.checks[0].0 + 16);
        assert_eq!(k.host_site, k.checks[1].0 + 29);
        assert_eq!((232, 232), (guest[16], host[29]));
        assert_eq!(k.kill, target(&guest, 16, k.checks[0].0));
        assert_eq!(k.set_state, target(&host, 29, k.checks[1].0));
        assert_eq!(
            vec![k.kill, k.is_remote, k.set_owner, k.set_state],
            [2, 3, 4, 7]
                .iter()
                .map(|i| k.checks[*i].0)
                .collect::<Vec<_>>()
        );
        assert!(k.checks[6].1.contains(&format!("@{} ", k.host_flag)));
        for (at, _) in k.checks {
            assert!(*at >= k.code && *at <= k.code + k.code_size - 40);
        }
    }

    #[test]
    fn the_real_patch_runs_on_an_image_built_from_its_own_checks() {
        let k = RemoteKill::KNOWN;
        let mut g = built(&k, IMAGE, (k.code + k.code_size) as usize);
        assert_eq!(Ok(()), k.apply(&mut g));
        assert_eq!(
            vec![PAGE, IMAGE + k.host_site + 1, IMAGE + k.guest_site + 1],
            addresses(&g)
        );
        assert_eq!(k.routines(IMAGE, PAGE), g.writes[0].1);
    }

    #[test]
    fn on_the_expected_bytes_the_two_calls_point_at_the_routines() {
        for image in [IMAGE, 134217728] {
            let mut g = game(image);
            let before = g.memory.clone();
            assert_eq!(Ok(()), REMOTE.apply(&mut g));
            assert_eq!(vec![PAGE, image + 4130, image + 4017], addresses(&g));
            assert_eq!(REMOTE.routines(image, PAGE), g.writes[0].1);
            assert_eq!(RemoteKill::SIZE, g.allocated);
            assert!(!g.last_writable);
            assert_eq!(PAGE, target(&g.at(image + 4016, 5), 0, image + 4016));
            assert_eq!(
                PAGE + RemoteKill::HOST_AT as u32,
                target(&g.at(image + 4129, 5), 0, image + 4129)
            );
            let code = g.writes[0].1.clone();
            assert_eq!(
                vec![image + 5100, image + 5200, image + 5000, image + 5300],
                [12, 30, 36, 75]
                    .iter()
                    .map(|at| target(&code, *at, PAGE))
                    .collect::<Vec<_>>()
            );
            assert_eq!(image + 6000, u32_at(&code, 2));
            assert_eq!(image + 6000, u32_at(&code, 50));
            for i in 0..before.len() {
                if !(4017..=4020).contains(&i) && !(4130..=4133).contains(&i) {
                    assert_eq!(before[i], g.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_checked_place_writes_nothing() {
        for n in 1..=8 {
            for last in [false, true] {
                let mut g = game(IMAGE);
                let (at, e) = REMOTE.checks[n - 1];
                let i = at as usize + if last { expect(e, IMAGE).len() - 1 } else { 0 };
                g.memory[i] = g.memory[i].wrapping_add(1);
                let memory = g.memory.clone();
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    REMOTE.apply(&mut g)
                );
                assert!(g.writes.is_empty());
                assert_eq!(0, g.allocated);
                assert_eq!(memory, g.memory);
            }
        }
    }

    #[test]
    fn a_call_found_a_second_time_in_the_code_writes_nothing() {
        for (n, copy) in [(1usize, 7000usize), (2, 7100)] {
            let mut g = game(IMAGE);
            let b = h(REMOTE.checks[n - 1].1);
            g.memory[copy..copy + b.len()].copy_from_slice(&b);
            let memory = g.memory.clone();
            assert_eq!(
                Err(format!(
                    "check {n} is found 2 times in the game's code, not once"
                )),
                REMOTE.apply(&mut g)
            );
            assert!(g.writes.is_empty());
            assert_eq!(0, g.allocated);
            assert_eq!(memory, g.memory);
        }
    }

    #[test]
    fn a_call_outside_the_code_writes_nothing() {
        let mut g = game(IMAGE);
        let patch = RemoteKill {
            code: 4021,
            code_size: 8192 - 4021,
            ..REMOTE
        };
        assert_eq!(
            Err("check 1 is found 0 times in the game's code, not once".into()),
            patch.apply(&mut g)
        );
        assert!(g.writes.is_empty());
        assert_eq!(0, g.allocated);
    }

    #[test]
    fn an_unreadable_place_or_code_is_reported_and_writes_nothing() {
        let mut checks = REMOTE.checks.to_vec();
        checks[1] = (8190, "00 00 00 00");
        for (patch, mut g, why) in [
            (
                RemoteKill {
                    checks: checks.leak(),
                    ..REMOTE
                },
                game(IMAGE),
                "check 2 could not be read",
            ),
            (
                RemoteKill {
                    code_size: 8193,
                    ..REMOTE
                },
                game(IMAGE),
                "the game's code could not be read",
            ),
            (
                REMOTE,
                FakeGame::new(0, vec![0; 8192]),
                "the game's memory could not be read",
            ),
        ] {
            assert_eq!(Err(why.to_string()), patch.apply(&mut g));
            assert!(g.writes.is_empty());
            assert_eq!(0, g.allocated);
        }
    }

    #[test]
    fn a_second_application_changes_nothing() {
        let mut g = game(IMAGE);
        assert_eq!(Ok(()), REMOTE.apply(&mut g));
        let memory = g.memory.clone();
        assert_eq!(
            Err("check 1 holds other values".into()),
            REMOTE.apply(&mut g)
        );
        assert_eq!(3, g.writes.len());
        assert_eq!(memory, g.memory);
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_guests_call_keeps_its_bytes() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        for (mut g, allowed, why, host_call) in [
            (
                no_page,
                usize::MAX,
                "no memory could be allocated in the game",
                false,
            ),
            (game(IMAGE), 0, "the routines could not be written", false),
            (
                game(IMAGE),
                1,
                "the host's call could not be written",
                false,
            ),
            // the host's call alone only keeps a dead animal dead on the host
            (
                game(IMAGE),
                2,
                "the guest's call could not be written (the host's is)",
                true,
            ),
        ] {
            g.writes_allowed = allowed;
            let (guest, host) = (g.at(IMAGE + 4016, 5), g.at(IMAGE + 4129, 5));
            assert_eq!(Err(why.to_string()), REMOTE.apply(&mut g));
            assert_eq!(guest, g.at(IMAGE + 4016, 5));
            assert_eq!(!host_call, host == g.at(IMAGE + 4129, 5));
        }
    }
}
