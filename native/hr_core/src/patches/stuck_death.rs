use crate::game::{Game, Outcome, check_all, d, h, rel};

/// Five species could stay standing or lying at health 0: while an animal with no health is not yet dead, the game asks its body on every tick to start the death it was killed with, and some poses have no
/// move for that death, so the body refused for ever. The call in the death function that sends the death is pointed at a routine in a page of the game's memory. It sends the same death; only when that is
/// refused and it is a fall to the left, to the right or out of the lying pose does it ask for the running death, and when that is refused too, for the animal to stand up, after which the next tick's death
/// is taken. An accepted death goes as before. Every value is checked before anything is written.
/// The five: a feral goat going down or resting, a bighorn sheep, Dall sheep or ibex resting (they take the running death), a wolf lying or sitting (it stands up first and falls a few seconds later).
/// Each game runs the fix for its own copy and sends nothing: an animal the host kills stays stuck when only a guest has the fix, and that guest's copy keeps falling.
/// Another player's copy can be in another pose than the shooter saw, so a copy of any species that refuses those deaths takes the substitute. A wolf that is asked for the running death itself stays as it is.
#[derive(Debug, Clone, Copy)]
pub struct StuckDeath {
    /// Offset from the image base of the call of `do_act` in the death function, replaced by a call of the routine.
    pub site: u32,
    /// Offset of the game's sending of an act to a body layer (the character in `edi`, the layer in `ecx`, the address of the act's id on the stack, which it removes; the answer in `al`).
    pub do_act: u32,
    /// Offsets of the game's ids of the death to the left, to the right and out of the lying pose: only these have a substitute. The game fills them as it starts.
    pub die_left: u32,
    pub die_right: u32,
    pub die_lying: u32,
    /// Offset of the id of the running death, asked for first.
    pub die_running: u32,
    /// Offset of the id of standing up, asked for when the running death is refused too.
    pub stand: u32,
    /// The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex, where `@N` stands for the 4 bytes of the image base plus `N`.
    pub checks: &'static [(u32, &'static str)],
}

impl StuckDeath {
    pub const KNOWN: Self = Self {
        site: 2235153,
        do_act: 3430960,
        die_left: 14229844,
        die_right: 14237516,
        die_lying: 14222328,
        die_running: 14229704,
        stand: 14223896,
        checks: &[
            // the death function from its entry through the site: the character in edi, 0 in ecx, the act's address pushed
            (
                2235072,
                "6A FF 68 @8879792 64 A1 00 00 00 00 50 51 57 A1 @12825424 33 C4 50 8D 44 24 0C 64 A3 00 00 00 00 8B F9 C7 44 24 14 00 00 00 00 8B 07 8B 90 80 00 00 00 FF D2 84 C0 75 69 38 87 58 05 00 00 75 61 8B 4C 24 1C 8D 87 5C 05 00 00 89 08 50 33 C9 E8 1A 3F 12 00 8B 87 74 04 00 00 F3 0F 10 80 C4 12 00 00",
            ),
            // the death update: only at health 0 or less
            (2235327, "0F 2F 86 A8 00 00 00 0F 82 F8 00 00 00"),
            // the stored act goes to the death function again every tick
            (
                2235431,
                "83 BE 5C 05 00 00 00 8D 86 5C 05 00 00 74 2B 51 8B D4 89 64 24 10 50 52 E8 3C F9 F0 FF 8B 06 8B 90 0C 01 00 00 8B CE FF D2",
            ),
            // the sending of an act, whole
            (
                3430960,
                "8B 87 C0 03 00 00 53 32 DB 55 8B 6C 24 0C 3B C8 74 1A 8B 87 CC 03 00 00 8B 0C C8 85 C9 74 3C 8B 11 8B 42 04 55 FF D0 5D 5B C2 04 00 56 33 F6 85 C0 7E 20 8B 8F CC 03 00 00 8B 0C F1 85 C9 74 0A 8B 11 8B 42 04 55 FF D0 0A D8 46 3B B7 C0 03 00 00 7C E0 5E 5D 8A C3 5B C2 04 00 5D 8A C3 5B C2 04 00",
            ),
            // the animation rules answer true only when the state changed
            (
                4872992,
                "8B 44 24 04 56 8B F1 8B 4E 3C 57 8B 79 0C E8 ED 81 02 00 8B 46 3C 3B 78 0C 74 23 8B 4E 28 85 C9 74 11 8B 40 0C 8B 50 0C 8B 47 0C 52 50 56 FF D1 83 C4 0C 5F C6 46 19 00 B0 01 5E C2 04 00 5F 32 C0 5E C2 04 00",
            ),
            // which global is which act: each initialiser makes one from a name
            (9109504, "68 @14229844 B9 @10890372 E8 F1 13 88 FF"),
            (9109536, "68 @14237516 B9 @10890388 E8 D1 13 88 FF"),
            (9109696, "68 @14222328 B9 @10890480 E8 31 13 88 FF"),
            (9109632, "68 @14229704 B9 @10890448 E8 71 13 88 FF"),
            (9111072, "68 @14223896 B9 @10891192 E8 D1 0D 88 FF"),
            // the five names
            (10890372, "41 43 54 5F 44 49 45 5F 4C 45 46 54 00"),
            (10890388, "41 43 54 5F 44 49 45 5F 52 49 47 48 54 00"),
            (
                10890480,
                "41 43 54 5F 44 49 45 5F 4C 59 49 4E 47 5F 44 4F 57 4E 00",
            ),
            (10890448, "41 43 54 5F 44 49 45 5F 52 55 4E 4E 49 4E 47 00"),
            (10891192, "41 43 54 5F 53 54 41 4E 44 00"),
        ],
    };

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 74;

    /// The routine for an image loaded at `image`, written at `page`. It is called in place of `do_act` and, like it, removes its one argument.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = Vec::with_capacity(Self::SIZE);
        let at = |offset: u32| d(image.wrapping_add(offset));
        // call do_act from here; ecx holds the layer
        let call = |c: &mut Vec<u8>| {
            let from = page.wrapping_add(c.len() as u32);
            c.push(0xE8);
            c.extend(rel(from, 5, image.wrapping_add(self.do_act)));
        };
        // push dword [esp+4] (the stored act, the game's own argument); ecx is still 0, as the game set it
        c.extend(h("FF742404"));
        call(&mut c);
        // test al, al; jne to the end (taken); mov eax, [esp+4]; mov eax, [eax] (the stored act's id)
        c.extend(h("84C0 753A 8B442404 8B00"));
        // cmp eax, [left]; je to the substitutes; cmp eax, [right]; je; cmp eax, [lying]; jne to the end (any other act: as before)
        c.extend(h("3B05"));
        c.extend(at(self.die_left));
        c.extend(h("7410 3B05"));
        c.extend(at(self.die_right));
        c.extend(h("7408 3B05"));
        c.extend(at(self.die_lying));
        c.extend(h("751C"));
        // push &running; xor ecx, ecx; call; test al, al; jne to the end
        c.extend(h("68"));
        c.extend(at(self.die_running));
        c.extend(h("33C9"));
        call(&mut c);
        c.extend(h("84C0 750C"));
        // push &stand; xor ecx, ecx; call
        c.extend(h("68"));
        c.extend(at(self.stand));
        c.extend(h("33C9"));
        call(&mut c);
        // ret 4
        c.extend(h("C20400"));
        c
    }

    /// Checks every place, then writes the routine and points the site's call at it; nothing is written unless every check passed.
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
        // after the routine, in one write: a call replaces a call, so the game returns where it did
        let site = image.wrapping_add(self.site);
        let mut call = vec![0xE8];
        call.extend(rel(site, 5, page));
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
    use crate::fake::{FakeGame, IMAGE};
    use crate::game::expect;
    use iced_x86::{Decoder, DecoderOptions, Instruction, Mnemonic, OpKind, Register};

    /// The two load bases, the second with the page above the image.
    const BASES: [(u32, u32); 2] = [(IMAGE, 65536), (0x0123_0000, 0x7F00_0000)];

    fn game(image: u32) -> FakeGame {
        let known = StuckDeath::KNOWN;
        let mut memory = vec![0; 14_300_000];
        for (at, expected) in known.checks {
            let bytes = expect(expected, image);
            memory[*at as usize..][..bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(image, memory)
    }

    fn decode(code: &[u8], at: u32) -> Vec<Instruction> {
        Decoder::with_ip(32, code, at as u64, DecoderOptions::NONE)
            .into_iter()
            .collect()
    }

    #[test]
    fn the_routine_and_the_site_are_the_expected_bytes() {
        let known = StuckDeath::KNOWN;
        for ((image, page), routine, site) in [
            (
                BASES[0],
                "FF 74 24 04 E8 27 5A 73 00 84 C0 75 3A 8B 44 24 04 8B 00 3B 05 54 21 19 01 74 10 3B 05 4C 3F 19 01 74 08 3B 05 F8 03 19 01 75 1C 68 C8 20 19 01 33 C9 E8 F9 59 73 00 84 C0 75 0C 68 18 0A 19 01 33 C9 E8 E9 59 73 00 C2 04 00",
                "E8 EA E4 9E FF",
            ),
            (
                BASES[1],
                "FF 74 24 04 E8 27 5A 57 82 84 C0 75 3A 8B 44 24 04 8B 00 3B 05 54 21 FC 01 74 10 3B 05 4C 3F FC 01 74 08 3B 05 F8 03 FC 01 75 1C 68 C8 20 FC 01 33 C9 E8 F9 59 57 82 84 C0 75 0C 68 18 0A FC 01 33 C9 E8 E9 59 57 82 C2 04 00",
                "E8 EA E4 BA 7D",
            ),
        ] {
            let mut game = game(image);
            game.page_at = page;
            let before = game.memory.clone();
            assert_eq!(Ok(()), known.apply(&mut game));
            assert_eq!(
                vec![(page, h(routine)), (image + known.site, h(site))],
                game.writes
            );
            assert_eq!(StuckDeath::SIZE, game.allocated);
            assert!(!game.last_writable);
            let changed = known.site as usize..known.site as usize + 5;
            for (i, b) in before.iter().enumerate() {
                assert!(changed.contains(&i) || *b == game.memory[i]);
            }
        }
    }

    #[test]
    fn the_calls_and_jumps_decode_to_their_targets() {
        let known = StuckDeath::KNOWN;
        for (image, page) in BASES {
            let code = known.code(image, page);
            let decoded = decode(&code, page);
            assert!(decoded.iter().all(|i| !i.is_invalid()));
            let targets: Vec<(u64, Mnemonic, u64)> = decoded
                .iter()
                .filter(|i| i.op0_kind() == OpKind::NearBranch32)
                .map(|i| (i.ip() - page as u64, i.mnemonic(), i.near_branch_target()))
                .collect();
            let do_act = (image + known.do_act) as u64;
            let [end, substitutes] = [0x47, 0x2B].map(|o| page as u64 + o);
            assert_eq!(
                vec![
                    (0x04, Mnemonic::Call, do_act),
                    (0x0B, Mnemonic::Jne, end),
                    (0x19, Mnemonic::Je, substitutes),
                    (0x21, Mnemonic::Je, substitutes),
                    (0x29, Mnemonic::Jne, end),
                    (0x32, Mnemonic::Call, do_act),
                    (0x39, Mnemonic::Jne, end),
                    (0x42, Mnemonic::Call, do_act),
                ],
                targets
            );
        }
        // the replaced call went to the same function, and the site lies in the first check
        let entry = expect(known.checks[0].1, IMAGE);
        let from = (known.site - known.checks[0].0) as usize;
        assert_eq!(0xE8, entry[from]);
        assert_eq!(rel(known.site, 5, known.do_act), entry[from + 1..from + 5]);
        assert_eq!(known.do_act, known.checks[3].0);
    }

    /// Runs the routine with `stored` as the dying animal's act (an offset of the act's global) on a body that takes only the acts in `takes`: the acts asked for, in order. Each id is the offset of its global.
    fn asked(stored: u32, takes: &[u32]) -> Vec<u32> {
        const ARGUMENT: u32 = 0x1000;
        let known = StuckDeath::KNOWN;
        let (image, page) = BASES[0];
        let code = decode(&known.code(image, page), page);
        // the stack as the routine finds it: the argument under the return address
        let mut stack = vec![ARGUMENT, 0];
        let (mut eax, mut ecx, mut zero) = (0u32, 0u32, false);
        let mut asked = Vec::new();
        let mut next = 0;
        loop {
            let i = &code[next];
            next += 1;
            let jump = |to: u64| code.iter().position(|i| i.ip() == to).expect("jump target");
            match i.mnemonic() {
                Mnemonic::Push if i.op0_kind() == OpKind::Memory => {
                    assert_eq!(
                        (Register::ESP, 4),
                        (i.memory_base(), i.memory_displacement32())
                    );
                    stack.push(stack[stack.len() - 2]);
                }
                Mnemonic::Push => stack.push(i.immediate32()),
                Mnemonic::Call => {
                    assert_eq!(0, ecx, "the layer");
                    let argument = stack.pop().unwrap();
                    let act = if argument == ARGUMENT {
                        stored
                    } else {
                        argument - image
                    };
                    asked.push(act);
                    // do_act leaves its answer in al and may change ecx
                    eax = takes.contains(&act) as u32;
                    ecx = 0xDEAD;
                }
                Mnemonic::Test => zero = eax & 0xFF == 0,
                Mnemonic::Mov if i.memory_base() == Register::ESP => {
                    eax = stack[stack.len() - 2];
                }
                Mnemonic::Mov => {
                    assert_eq!((Register::EAX, ARGUMENT), (i.memory_base(), eax));
                    eax = stored;
                }
                Mnemonic::Cmp => zero = eax == i.memory_displacement32() - image,
                Mnemonic::Xor => ecx = 0,
                Mnemonic::Je if zero => next = jump(i.near_branch_target()),
                Mnemonic::Jne if !zero => next = jump(i.near_branch_target()),
                Mnemonic::Je | Mnemonic::Jne => {}
                Mnemonic::Ret => {
                    assert_eq!(4, i.immediate16());
                    assert_eq!(vec![ARGUMENT, 0], stack);
                    return asked;
                }
                other => panic!("unexpected {other:?}"),
            }
        }
    }

    #[test]
    fn a_refused_death_of_a_living_pose_gets_a_substitute_and_nothing_else_changes() {
        let k = StuckDeath::KNOWN;
        let (running, stand) = (k.die_running, k.stand);
        let swimming = 0x100;
        for act in [k.die_left, k.die_right, k.die_lying] {
            // accepted: one request
            assert_eq!(vec![act], asked(act, &[act, running, stand]));
            // refused at health 0 in a pose the running death leaves from
            assert_eq!(vec![act, running], asked(act, &[running, stand]));
            // a wolf lying or sitting: only standing up is taken
            assert_eq!(vec![act, running, stand], asked(act, &[stand]));
            // already dying: nothing is taken, so nothing starts again
            assert_eq!(vec![act, running, stand], asked(act, &[]));
        }
        // any other act has no substitute
        assert_eq!(vec![swimming], asked(swimming, &[running, stand]));
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for n in 1..=StuckDeath::KNOWN.checks.len() {
            let (at, expected) = StuckDeath::KNOWN.checks[n - 1];
            for i in [0, expect(expected, IMAGE).len() - 1] {
                let mut game = game(IMAGE);
                let i = at as usize + i;
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    StuckDeath::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_site_keeps_its_bytes() {
        let at = IMAGE + StuckDeath::KNOWN.site;
        for (can_allocate, writes_allowed, why) in [
            (false, 2, "no memory could be allocated in the game"),
            (true, 0, "the routine could not be written"),
            (true, 1, "the call of the routine could not be written"),
        ] {
            let mut game = game(IMAGE);
            game.can_allocate = can_allocate;
            game.writes_allowed = writes_allowed;
            let site = game.at(at, 5);
            assert_eq!(Err(why.to_string()), StuckDeath::KNOWN.apply(&mut game));
            assert_eq!(site, game.at(at, 5));
        }
        let mut unknown = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            StuckDeath::KNOWN.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());
    }
}
