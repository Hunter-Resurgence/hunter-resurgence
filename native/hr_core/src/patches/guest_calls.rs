use crate::game::{Game, Outcome, check_all, d, h, rel};

/// In a multiplayer game an animal is run by one player's game, and that game takes the calling pose only when its own player is within hearing range; the other games then lose the pose, and with it the sound, before the call is heard.
/// The jump that game takes when its own player is too far is pointed at a routine that still gives the animal the calling pose (through the game's own function), when the call is an ordinary one, more than one player is in the hunt and this game runs the animal;
/// it then goes on where the game went, so this player still hears nothing and gets no clue.
/// Every value is checked before anything is written; on any other value nothing is written.
/// The fix belongs in the game that runs the animal, not in the listener's: a patched host helps an unpatched guest and the other way round.
/// Not covered: a call on its own, or an answering greeting call, of an animal over the hearing range (220 m) from the player whose game runs it (the game picks another).
/// Calls on their own while a guest's game runs the animal go the same way, except a wolf pack's howl (read from the game's code).
#[derive(Debug, Clone, Copy)]
pub struct GuestCalls {
    /// Offset from the image base of the jump taken when the own player is too far: only its 4-byte target is changed.
    pub site: u32,
    /// Offset of the end that jump goes to.
    pub refuse: u32,
    /// Offset of the game's function that gives an animal the calling pose.
    pub pose: u32,
    /// Offset of the game's function that says whether this game runs an animal.
    pub owned: u32,
    /// Offset of the pointer to the characters, which hold the list of the hunt's players.
    pub characters: u32,
    /// The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex (`@N`: the address of offset N).
    pub checks: &'static [(u32, &'static str)],
}

impl GuestCalls {
    pub const KNOWN: Self = Self {
        site: 2510294,
        refuse: 2510602,
        pose: 2511904,
        owned: 2439312,
        characters: 16311816,
        checks: &[
            // a call's arrival: the animal to ebx, the calls' manager to ebp, the hearing test, the jump, and the clue set after it
            (
                2510256,
                "53 8B 5C 24 0C 8B 83 18 12 00 00 55 8B 6C 24 0C C1 E8 08 56 57 A8 01 0F 84 F4 00 00 00 8B C3 E8 4C 07 00 00 84 C0 0F 84 2E 01 00 00 8B 4D 14 89 59 38",
            ),
            // the call's kind, read from the stack, and the table its handling is picked from
            (
                2510354,
                "8A 4C 24 1C 0F B6 C1 83 F8 04 0F 87 8E 00 00 00 FF 24 85 @2510612",
            ),
            // that table's first entry: an ordinary call is kind 0
            (2510612, "@2510504"),
            // an ordinary call's handling: the pose function with the animal in edi and the manager on the stack
            (2510504, "55 8B FB E8 70 05 00 00"),
            // the end the jump goes to
            (2510602, "5F 5E 5D 32 C0 5B C2 0C 00"),
            // the pose function: its arguments, then the pose, the two marks at +24 the routine puts back, and its return
            (
                2511938,
                "8B 6C 24 1C 8B 87 18 12 00 00 C1 E8 08 A8 01 0F 84 A6 00 00 00",
            ),
            (
                2512094,
                "68 @14222392 33 C9 EB 0A 68 @14223888 B9 01 00 00 00 56 E8 29 06 0E 00 66 C7 45 18 00 01 8B 4C 24 0C 64 89 0D 00 00 00 00 59 5E 5D 83 C4 0C C2 04 00",
            ),
            // whether this game runs the animal in ecx
            (
                2439312,
                "A1 @16310268 85 C0 75 0D 68 @10762532 E8 FD C2 23 00 83 C4 04 8B 40 20 8B 91 D0 13 00 00 3B 90 A0 01 00 00 0F 94 C0 C3",
            ),
            // the hearing test: the list of players, whose first is the own player
            (
                2512160,
                "83 EC 18 56 8B F0 A1 @16311816 8B 48 58 3B 48 5C 74 04 8B C1 EB 36",
            ),
        ],
    };

    /// The routine's size.
    pub const SIZE: usize = 53;

    /// The routine for an image loaded at `image`, written at `page`: the animal in ebx, the calls' manager in ebp, the call's kind at [esp+28]; edi, eax, ecx and edx are free there.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let to = |at: u32, target: u32| rel(page.wrapping_add(at), 5, image.wrapping_add(target));
        [
            // cmp byte ptr [esp+28], 0; jne to the end
            &h("807C241C00 7529")[..],
            // mov eax, [characters]; mov ecx, [eax+92]; sub ecx, [eax+88]; cmp ecx, 8 (one player); jbe to the end
            &h("A1"),
            &d(image.wrapping_add(self.characters)),
            &h("8B485C 2B4858 83F908 7619"),
            // mov ecx, ebx; call owned; test al, al; je to the end
            &h("8BCB E8"),
            &to(25, self.owned),
            &h("84C0 740E"),
            // push [ebp+24] (the marks of the call this player may be hearing now); push ebp; mov edi, ebx; call pose; pop [ebp+24]
            &h("FF7518 55 8BFB E8"),
            &to(40, self.pose),
            &h("8F4518"),
            // the end: jmp refuse
            &h("E9"),
            &to(48, self.refuse),
        ]
        .concat()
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
        // only the jump's 4-byte target changes, after its 2-byte opcode: until this write lands no code points at the routine
        let site = image.wrapping_add(self.site);
        if game.write(site.wrapping_add(2), &rel(site, 6, page)) {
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
    use crate::game::expect;
    use crate::patches::log_lock::tests::decodes;

    const K: GuestCalls = GuestCalls::KNOWN;

    /// An image of the fix's own checks.
    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 2_520_000];
        for (at, e) in K.checks {
            let b = expect(e, image);
            memory[*at as usize..][..b.len()].copy_from_slice(&b);
        }
        FakeGame::new(image, memory)
    }

    /// Where the 4-byte distance at `at` leads, from the address `next` after it.
    fn target(b: &[u8], at: usize, next: u32) -> u32 {
        next.wrapping_add(u32::from_le_bytes(b[at..at + 4].try_into().unwrap()))
    }

    #[test]
    fn the_routine_is_the_expected_bytes() {
        assert_eq!(
            K.code(4194304, 67108864),
            h(
                "807C241C00 7529 A108E63801 8B485C 2B4858 83F908 7619 8BCB E8723865FC 84C0 740E FF7518 55 8BFB E8F35366FC 8F4518 E9D54E66FC"
            )
        );
    }

    #[test]
    fn the_routine_decodes_whole_and_leads_to_the_games_own_code() {
        // the page above the image, then below it
        for (image, page) in [(IMAGE, PAGE), (134217728, 2097152)] {
            let c = K.code(image, page);
            assert_eq!(c.len(), GuestCalls::SIZE);
            decodes(&c, page);
            assert_eq!(target(&c, 26, page + 30), image + K.owned);
            assert_eq!(target(&c, 41, page + 45), image + K.pose);
            assert_eq!(target(&c, 49, page + 53), image + K.refuse);
            // the three short jumps go to the last jump
            for at in [6, 22, 33] {
                assert_eq!(at + 1 + usize::from(c[at]), 48);
            }
        }
    }

    #[test]
    fn the_checks_hold_the_jump_and_the_pose_call_the_routine_repeats() {
        let arrival = h(K.checks[0].1);
        let at = (K.site - K.checks[0].0) as usize;
        assert_eq!(arrival[at..at + 2], [0x0F, 0x84]);
        assert_eq!(target(&arrival, at + 2, K.site + 6), K.refuse);
        let ordinary = h(K.checks[3].1);
        assert_eq!(target(&ordinary, 4, K.checks[3].0 + 8), K.pose);
    }

    #[test]
    fn the_places_the_routine_uses_are_checked() {
        assert_eq!(9, K.checks.len());
        // the test of who runs an animal is checked from its first byte
        assert_eq!(K.owned, K.checks[7].0);
        // the characters' pointer is the one the hearing test loads (mov eax, [characters] after its first 6 bytes), and that test is the function the arrival calls
        for image in [IMAGE, 134217728] {
            let hearing = expect(K.checks[8].1, image);
            assert_eq!(hearing[6], 0xA1);
            assert_eq!(hearing[7..11], d(image + K.characters));
        }
        let arrival = h(K.checks[0].1);
        assert_eq!(arrival[31], 0xE8);
        assert_eq!(target(&arrival, 32, K.checks[0].0 + 36), K.checks[8].0);
    }

    #[test]
    fn on_the_expected_bytes_only_the_jumps_target_changes() {
        for image in [IMAGE, 134217728] {
            let mut g = game(image);
            let before = g.memory.clone();
            assert_eq!(Ok(()), K.apply(&mut g));
            assert_eq!(
                g.writes.iter().map(|w| w.0).collect::<Vec<_>>(),
                [PAGE, image + K.site + 2]
            );
            assert_eq!(g.writes[0].1, K.code(image, PAGE));
            assert_eq!((g.allocated, g.last_writable), (GuestCalls::SIZE, false));
            let jump = g.at(image + K.site, 6);
            assert_eq!(jump[..2], [0x0F, 0x84]);
            assert_eq!(target(&jump, 2, image + K.site + 6), PAGE);
            let s = K.site as usize;
            assert_eq!(before[..s + 2], g.memory[..s + 2]);
            assert_eq!(before[s + 6..], g.memory[s + 6..]);
        }
    }

    #[test]
    fn any_other_value_in_any_checked_place_writes_nothing() {
        for (n, (at, e)) in K.checks.iter().enumerate() {
            for i in [0, expect(e, IMAGE).len() - 1] {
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
    fn an_unknown_image_no_memory_and_a_failed_write_are_reported_and_the_jump_keeps_its_bytes() {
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
            let before = g.memory.clone();
            assert_eq!(Err(why.to_string()), K.apply(g));
            assert_eq!(before, g.memory);
        }
        assert_eq!(
            Err("the game's memory could not be read".into()),
            K.apply(&mut FakeGame::new(0, vec![0; 64]))
        );
    }
}
