use crate::game::{Game, Outcome, check_all, d, h, rel};

/// On Hemmeldal reindeer walk across the map in herds. The game keeps a list of the reindeer that can join a herd; those that wait have a state of their own, "waiting for a herd", and it starts herds until it counts five on their way.
/// At the end of the day the game resets every animal. The waiting reindeer lose that state and the ones on their way their herd, but the game still counts the herds as on their way, so no herd ever started again in that hunt.
/// The call that resets the ducks and geese, right after every animal was reset, is pointed at a routine in a page of the game's memory. It gives every reindeer of the list the state "waiting for a herd", sets the number of herds to 0 and lets the game start with three herds at once, all as the game does when a hunt starts; then it goes on to the function the game called. A reindeer's state does not matter: most are at 0 after the reset, those a player was close to are nervous.
/// The reset also leaves every reindeer its old goal. The routine takes it away, or a reindeer whose body a guest puts away a moment later could walk on to it in a herd that is not counted. The goal's place is set far outside every map: a reindeer within 10 m of it counts as arrived, which lowers the number of herds, and one that arrived earlier has the map's middle as its goal, where the reset may put it. A new herd gives its reindeer a new goal.
/// The game has put away the bodies of all animals before that call. Only the list is touched: a reindeer that the host or a single player shot has left it; one that only a guest shot is still in it and, healthy again after the reset, can join a herd. On a map without herds the list is empty.
/// Only the host or a single player runs the herds and this call; guests get the reindeer from the host.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
pub struct ReindeerHerds {
    /// The call that resets the ducks and geese, in the host's end of day.
    pub site: u32,
    /// The function it calls.
    pub birds: u32,
    /// The game's object that runs the herds.
    pub herds: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl ReindeerHerds {
    pub const KNOWN: Self = Self {
        site: 2_576_400,
        birds: 2_780_256,
        herds: 14_224_096,
        checks: &[
            // the call in the host's end of day; the game sets ecx and edi itself after it
            (
                2_576_396,
                "83 C4 04 50 E8 4B 1C 03 00 8B 8E A8 00 00 00 8B BE A4 00 00 00 8B 2D @9806748 3B F9",
            ),
            // the function it calls takes one argument from the stack
            (2_780_256, "83 EC 08 53 55 8B 6C 24 14 8B 85 FC 11 00 00"),
            // where the herds' object is made: three herds at once, and its address
            (2_733_783, "C7 05 @14226744 03 00 00 00 B8 @14224096 5E C3"),
            // where a herd starts: the number of herds, the most at once, and the herds to start at once
            (
                2_735_760,
                "8B 46 68 3B 46 64 7D 65 8B 86 58 0A 00 00 85 C0 7E 12",
            ),
            // where the list is filled when a hunt starts: the state "waiting for a herd", and the list
            (2_553_273, "8D 6B 10"),
            (
                2_553_317,
                "8B 88 88 12 00 00 89 69 08 8B 56 2C 8B 04 9A 89 44 24 0C E8 C3 BE F7 FF 8D 78 50",
            ),
            // where the list is read: from its first to its last reindeer
            (2_736_976, "8B 47 54 2B 47 50"),
            // where a reindeer arrives: the distance to its goal's place, and that it has no goal any more
            (2_737_066, "F3 0F 5C 8E 7C 14 00 00"),
            (2_737_173, "C6 86 78 14 00 00 00"),
        ],
    };

    /// The routine's size, the whole page.
    pub const SIZE: usize = 69;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = Vec::with_capacity(Self::SIZE);
        // eax = the herds' object; no herd is on its way
        c.extend(h("B8"));
        c.extend(d(image.wrapping_add(self.herds)));
        c.extend(h("83606800"));
        // for each reindeer of the list (ecx): it has no goal, the goal's place is at x = 1,000,000,000 m, and its AI's state becomes 16 (waiting for a herd)
        c.extend(h(
            "8B4850 3B4854 7325 8B11 C6827814000000 C7827C140000286B6E4E 8B9288120000 C7420810000000 83C104 EBD6",
        ));
        // three herds at once, then the function the game called, with its argument and its return address
        c.extend(h("C780580A000003000000 E9"));
        c.extend(rel(
            page.wrapping_add(c.len() as u32 - 1),
            5,
            image.wrapping_add(self.birds),
        ));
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
        // after the routine, in one write
        let site = image.wrapping_add(self.site);
        let mut call = h("E8");
        call.extend(rel(site, 5, page));
        if !game.write(site, &call) {
            return Err("the call to the routine could not be written".into());
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;
    use iced_x86::{Decoder, DecoderOptions, Instruction, Mnemonic, OpKind};

    const KNOWN: ReindeerHerds = ReindeerHerds::KNOWN;
    const SIZE: usize = 2_781_000;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; SIZE];
        for (at, expected) in KNOWN.checks {
            let b = expect(expected, image);
            memory[*at as usize..][..b.len()].copy_from_slice(&b);
        }
        FakeGame::new(image, memory)
    }

    fn decode(code: &[u8], at: u32) -> Vec<Instruction> {
        Decoder::with_ip(32, code, at as u64, DecoderOptions::NONE)
            .into_iter()
            .collect()
    }

    #[test]
    fn the_routine_ends_in_the_game_s_function_and_its_jumps_stay_on_whole_instructions_at_any_base()
     {
        // the page below and above the image
        for (image, page) in [
            (IMAGE, PAGE),
            (134_217_728, PAGE),
            (IMAGE, 268_435_456),
            (268_435_456, 1_048_576),
        ] {
            let code = KNOWN.code(image, page);
            assert_eq!(ReindeerHerds::SIZE, code.len());
            let list = decode(&code, page);
            assert!(list.iter().all(|i| !i.is_invalid()));
            assert_eq!(image + KNOWN.herds, list[0].immediate32());
            let last = list.last().unwrap();
            assert_eq!(Mnemonic::Jmp, last.mnemonic());
            assert_eq!(image + KNOWN.birds, last.near_branch32());
            for i in &list[..list.len() - 1] {
                if i.op0_kind() == OpKind::NearBranch32 {
                    assert!(list.iter().any(|t| t.ip32() == i.near_branch32()));
                }
                // nothing uses the stack: the argument and the return address stay for the game's function
                assert!(![Mnemonic::Push, Mnemonic::Pop, Mnemonic::Call].contains(&i.mnemonic()));
            }
        }
    }

    /// Runs the routine's few instructions on a small memory of 32-bit words: the herds' object, its list and the reindeer.
    #[test]
    fn every_reindeer_of_the_list_waits_for_a_herd_without_a_goal_and_no_herd_is_counted() {
        use std::collections::HashMap;
        const OBJECT: u32 = 10_000;
        const LIST: u32 = 20_000;
        let reindeer = |n: usize| 100_000 * (n as u32 + 1);
        let ai = |n: usize| reindeer(n) + 50_000;
        let image = OBJECT.wrapping_sub(KNOWN.herds);
        let list = decode(&KNOWN.code(image, PAGE), PAGE);
        for states in [vec![0, 0, 9, 16], vec![6], vec![]] {
            let mut m = HashMap::from([
                (OBJECT + 100, 5),
                (OBJECT + 104, 5),
                (OBJECT + 2648, 0),
                (OBJECT + 80, LIST),
                (OBJECT + 84, LIST + 4 * states.len() as u32),
            ]);
            for (n, state) in states.iter().enumerate() {
                m.insert(LIST + 4 * n as u32, reindeer(n));
                m.insert(reindeer(n) + 4744, ai(n));
                m.insert(reindeer(n) + 5240, 1);
                m.insert(reindeer(n) + 5244, 0);
                m.insert(ai(n) + 8, *state);
            }
            let mut want = m.clone();
            want.insert(OBJECT + 104, 0);
            want.insert(OBJECT + 2648, 3);
            for n in 0..states.len() {
                want.insert(ai(n) + 8, 16);
                want.insert(reindeer(n) + 5240, 0);
                want.insert(reindeer(n) + 5244, 1e9f32.to_bits());
            }
            let mut r = HashMap::new();
            let (mut at, mut left, mut right) = (0, 0u32, 0u32);
            for _ in 0..200 {
                let i = &list[at];
                at += 1;
                let address = || {
                    i.memory_displacement32()
                        .wrapping_add(r.get(&i.memory_base()).copied().unwrap_or(0))
                };
                let jump = |to: u32| {
                    list.iter()
                        .position(|t| t.ip32() == to)
                        .unwrap_or(list.len())
                };
                match i.mnemonic() {
                    Mnemonic::Mov if i.op0_kind() == OpKind::Memory => {
                        m.insert(address(), i.immediate(1) as u32);
                    }
                    Mnemonic::Mov => {
                        let v = if i.op1_kind() == OpKind::Memory {
                            m[&address()]
                        } else {
                            i.immediate32()
                        };
                        r.insert(i.op0_register(), v);
                    }
                    Mnemonic::And => {
                        let a = address();
                        m.insert(a, m[&a] & i.immediate(1) as u32);
                    }
                    Mnemonic::Add => {
                        let v = r[&i.op0_register()] + i.immediate(1) as u32;
                        r.insert(i.op0_register(), v);
                    }
                    Mnemonic::Cmp => (left, right) = (r[&i.op0_register()], m[&address()]),
                    Mnemonic::Jae if left >= right => at = jump(i.near_branch32()),
                    Mnemonic::Jae => {}
                    Mnemonic::Jmp => at = jump(i.near_branch32()),
                    other => panic!("{other:?}"),
                }
                if at == list.len() {
                    break;
                }
            }
            assert_eq!(list.len(), at);
            assert_eq!(want, m);
        }
    }

    #[test]
    fn the_page_is_written_first_and_then_only_the_call() {
        for image in [IMAGE, 134_217_728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + KNOWN.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(ReindeerHerds::SIZE, game.allocated);
            assert!(!game.last_writable);
            let call = decode(&game.writes[1].1, image + KNOWN.site);
            assert_eq!(1, call.len());
            assert_eq!(Mnemonic::Call, call[0].mnemonic());
            assert_eq!(PAGE, call[0].near_branch32());
            // the call the game had there goes to the function the routine ends in
            let old = decode(
                &before[KNOWN.site as usize..KNOWN.site as usize + 5],
                image + KNOWN.site,
            );
            assert_eq!(image + KNOWN.birds, old[0].near_branch32());
            let site = KNOWN.site as usize;
            assert!(
                (0..SIZE).all(|i| (site..site + 5).contains(&i) || before[i] == game.memory[i])
            );
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing() {
        for (n, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for i in 0..expect(expected, IMAGE).len() {
                let mut game = game(IMAGE);
                game.memory[*at as usize + i] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn an_unreadable_game_a_second_application_and_refused_writes_leave_the_game_s_code() {
        let mut unknown = FakeGame::new(0, Vec::new());
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            KNOWN.apply(&mut unknown)
        );

        let mut twice = game(IMAGE);
        assert_eq!(Ok(()), KNOWN.apply(&mut twice));
        assert_eq!(
            Err("check 1 holds other values".to_string()),
            KNOWN.apply(&mut twice)
        );
        assert_eq!(2, twice.writes.len());

        let mut none = game(IMAGE);
        none.can_allocate = false;
        assert_eq!(
            Err("no memory could be allocated in the game".to_string()),
            KNOWN.apply(&mut none)
        );
        assert!(none.writes.is_empty());

        for (allowed, why) in [
            (0, "the routine could not be written"),
            (1, "the call to the routine could not be written"),
        ] {
            let mut refused = game(IMAGE);
            let before = refused.memory.clone();
            refused.writes_allowed = allowed;
            assert_eq!(Err(why.to_string()), KNOWN.apply(&mut refused));
            assert_eq!(before, refused.memory);
        }
    }
}
