use crate::game::{Game, Outcome, check_all, d, h, rel};

/// The game could close at the moment of a shot: a weapon with rounds loaded and nothing in its ammunition slot (the backpack page can move a loaded weapon to another weapon slot without its ammunition) fires, and the game counts the shot on the ammunition item that is not there.
/// The fix asks, for a weapon with rounds and no ammunition item, whether the game counts ammunition here; if so it sets the loaded rounds to 0, and the game takes its own way for an empty weapon (the empty click, which crossbows do not have; the weapon has to be reloaded). It asks in two places. First at the start of the trigger step: with 0 rounds that step answers "not fired", so no animal reacts to a shot and no "fired at" report is made. Then again in the firing function, one update later: the barrel group or the slot can have changed in between.
/// The game does not count ammunition in a practice zone or in a training mission with unlimited ammunition: there the shot goes on as before. After the last round the game moves the ammunition item to the lodge, also in those places; a third routine leaves that move out when there is no item.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
/// Such a weapon was only produced with a rifle: a longbow and a crossbow lose their round when moved. A barrel group switched in the same instant as the trigger pull is not the one that was asked about:
/// the shot can then fire without the "fired at" report, or be reported with nothing fired; the game closes in neither case.
#[derive(Debug, Clone, Copy)]
pub struct EmptyAmmo {
    /// The start of the trigger step, whose first six bytes the first routine takes over (the weapon is in eax).
    pub trigger_site: u32,
    /// The test for an empty magazine at the start of the firing function.
    pub site: u32,
    /// Where the game goes for an empty weapon, and where for a shot.
    pub empty: u32,
    pub fire: u32,
    /// The magazine's ammunition item, -1 for none.
    pub ammo_item: u32,
    /// The running scenario's player settings, null for none.
    pub player_spawn: u32,
    /// The pointers to the game's character manager and scenario manager.
    pub characters: u32,
    pub scenarios: u32,
    /// After the last round: where the item to move is taken, where the move goes on and where it ends.
    pub move_site: u32,
    pub move_on: u32,
    pub move_end: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl EmptyAmmo {
    pub const KNOWN: Self = Self {
        trigger_site: 1082896,
        site: 1090056,
        empty: 1090066,
        fire: 1090119,
        ammo_item: 1107200,
        player_spawn: 81904,
        characters: 16311816,
        scenarios: 16311864,
        move_site: 1091301,
        move_on: 1091306,
        move_end: 1091324,
        checks: &[
            // the whole trigger step, the first site at its start
            (
                1082896,
                "56 8B F0 57 8B FE E8 35 04 00 00 84 C0 74 18 8B C6 E8 FA 1A 00 00 E8 15 FA FF FF 84 C0 74 30 5F B8 01 00 00 00 5E C3 83 BE EC 01 00 00 00 74 1F 8B 86 70 01 00 00 8B 8E 74 01 00 00 8B 14 81 80 7A 14 00 74 0A C7 86 EC 01 00 00 02 00 00 00 5F 33 C0 5E C3",
            ),
            // the start of the firing function, the site in it
            (
                1090021,
                "8B AC 24 9C 00 00 00 8B 85 70 01 00 00 8B F9 8B 8D 74 01 00 00 8B 0C 81 8A 41 16 89 7C 24 24 89 4C 24 14 84 C0 74 3B 80 79 14 00 75 35 8B 95 5C 01 00 00",
            ),
            (1090119, "8B 35 @16312304 33 DB 3B F3"),
            // how the game finds the local player
            (
                1090462,
                "A1 @16311816 33 F6 3B C6 75 0D 68 @10762532 E8 ED 57 38 00 83 C4 04 8B 48 58 3B 48 5C 74 04 8B C1 EB 2E",
            ),
            (1090544, "8B 38"),
            // the game's own test of whether ammunition is counted, and the count
            (
                1090651,
                "8B 87 D8 12 00 00 8B D0 C1 EA 02 F6 C2 01 0F 85 81 00 00 00 8B C8 C1 E9 04 F6 C1 01 75 77 8B D0 C1 EA 03 F6 C2 01 75 6D 8B C8 C1 E9 06 F6 C1 01 75 63 C1 E8 09 A8 01 75 5C 8B 0D @16311864 39 B1 68 01 00 00 74 1D E8 49 9B F0 FF 85 C0 74 14 8B 0D @16311864 E8 3A 9B F0 FF 80 B8 FF 00 00 00 00 75 31",
            ),
            (
                1090751,
                "8B 95 70 01 00 00 8B 85 74 01 00 00 8B 0C 90 8B BD 10 01 00 00 6A 01 E8 25 40 00 00 8B 0D @16311796 51 8B CF 8B D0 E8 65 A6 FC FF",
            ),
            // the two functions the routine calls
            (1107200, "8B 41 54 85 C0 0F 84 B1 00 00 00"),
            (81904, "8B 81 84 00 00 00 83 EC 0C 56 57 85 C0"),
            // the move to the lodge after the last round
            (
                1091256,
                "0F B6 4B 14 2B C1 75 3C 8B CB E8 59 D2 FE FF 8B 0D @16311796 8B 51 54 83 C1 54 50 8B 42 18 FF D0 8B 0D @16311796 8B 51 54 83 C1 54 8B F0 8B 42 38 6A 00 56 FF D0 8B 15 @16311796 8B C6 E8 24 A0 FC FF 8B AD 50 01 00 00",
            ),
        ],
    };

    /// The size of the routines, the whole page.
    pub const SIZE: usize = 210;
    /// Where in the page the routines start: the trigger step's (the firing function's is at the start), the move's, and the test the first two share.
    pub const TRIGGER_ENTRY: u32 = 32;
    pub const MOVE_ENTRY: u32 = 80;
    pub const TEST_ENTRY: u32 = 112;

    /// The routines for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let at = |offset: u32| image.wrapping_add(offset);
        let mut c = Vec::with_capacity(Self::SIZE);
        // a call or a jump (`opcode`) from here to `to`
        let go = |c: &mut Vec<u8>, opcode: u8, to: u32| {
            let from = page.wrapping_add(c.len() as u32);
            c.push(opcode);
            c.extend(rel(from, 5, to));
        };
        let test = page.wrapping_add(Self::TEST_ENTRY);

        // the firing function (al: the magazine's size, ecx: the magazine). A magazine with a size and no round: the click, as the game does.
        // Else the shared test (also for size 0: a crossbow can have no size and still one round when loaded): it emptied the weapon, the click; else the shot
        c.extend(h("84C0 7406 807914 00 740E"));
        go(&mut c, 0xE8, test);
        c.extend(h("85C0 7505"));
        go(&mut c, 0xE9, at(self.fire));
        go(&mut c, 0xE9, at(self.empty));

        // the trigger step (eax: the weapon). With a round loaded, the shared test; then the replaced instructions and on
        c.resize(Self::TRIGGER_ENTRY as usize, 0xCC);
        c.extend(h("60 8B8870010000 8B9074010000 8B0C8A 80791400 7405"));
        go(&mut c, 0xE8, test);
        c.extend(h("61 568BF0 578BFE"));
        go(&mut c, 0xE9, at(self.trigger_site + 6));

        // after the last round (eax: the item to move): none, leave the move out; else the replaced instructions and on
        c.resize(Self::MOVE_ENTRY as usize, 0xCC);
        c.extend(h("83F8FF 740A 8BF0 8B4238"));
        go(&mut c, 0xE9, at(self.move_on));
        go(&mut c, 0xE9, at(self.move_end));

        // the shared test (ecx: the magazine, kept; eax: 1 when it emptied the weapon, else 0). An ammunition item (-1 is none): 0
        c.resize(Self::TEST_ENTRY as usize, 0xCC);
        c.push(0x51);
        go(&mut c, 0xE8, at(self.ammo_item));
        c.extend(h("59 83F8FF 7553"));
        // no item. The local player, as the game finds him; in a practice zone ammunition is not counted
        c.push(0xA1);
        c.extend(d(at(self.characters)));
        c.extend(h(
            "85C0 744A 8B5058 3B505C 7442 8B12 F782D8120000 5C020000 7534",
        ));
        // nor in a training mission with unlimited ammunition
        c.push(0xA1);
        c.extend(d(at(self.scenarios)));
        c.extend(h("85C0 741F 83B86801000000 7416 51 8BC8"));
        go(&mut c, 0xE8, at(self.player_spawn));
        c.extend(h("59 85C0 7409 80B8FF000000 00 750C"));
        // counted: the rounds loaded and last reloaded become 0
        c.extend(h("66C741140000 B801000000 C3 31C0 C3"));
        c
    }

    /// Checks every place, then writes the routines and points the three sites at them; nothing is written unless every check passed.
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
        // after the routines, one write for each site: jmp to the page, the rest of the replaced bytes filled. A write that fails takes the earlier ones back, so "not applied" is true
        let sites = [
            (self.trigger_site, "56 8BF0 57 8BFE", Self::TRIGGER_ENTRY),
            (self.site, "84C0 743B 80791400 7535", 0),
            (self.move_site, "8BF0 8B4238", Self::MOVE_ENTRY),
        ]
        .map(|(site, replaced, entry)| {
            (
                image.wrapping_add(site),
                h(replaced),
                page.wrapping_add(entry),
            )
        });
        for (n, (site, replaced, routine)) in sites.iter().enumerate() {
            let mut jump = vec![0xE9];
            jump.extend(d(routine.wrapping_sub(site.wrapping_add(5))));
            jump.resize(replaced.len(), 0x90);
            if !game.write(*site, &jump) {
                let mut taken_back = true;
                for (site, replaced, _) in sites[..n].iter().rev() {
                    taken_back &= game.write(*site, replaced);
                }
                return Err(if taken_back {
                    "the jump to the routine could not be written".into()
                } else {
                    "the jump to the routine could not be written, and the ones already written could not be taken back".into()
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
    use crate::game::expect;
    use iced_x86::{Instruction, MemorySize, Mnemonic, OpKind, Register};

    const KNOWN: EmptyAmmo = EmptyAmmo::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 1_200_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    fn decode(code: &[u8], at: u32) -> Vec<Instruction> {
        let mut decoder =
            iced_x86::Decoder::with_ip(32, code, at as u64, iced_x86::DecoderOptions::NONE);
        let mut out = Vec::new();
        while decoder.can_decode() {
            let i = decoder.decode();
            assert!(!i.is_invalid());
            out.push(i);
        }
        out
    }

    fn bytes_at(offset: u32, count: usize) -> Vec<u8> {
        let (at, expected) = KNOWN
            .checks
            .iter()
            .find(|(at, expected)| {
                *at <= offset && offset + count as u32 <= *at + expect(expected, 0).len() as u32
            })
            .unwrap();
        expect(expected, 0)[(offset - at) as usize..][..count].to_vec()
    }

    /// `bytes` with the four bytes at each of `fields` set: a jump or call field holds the way from the byte after it to its target.
    fn filled(bytes: &str, page: u32, jumps: &[(usize, u32)]) -> Vec<u8> {
        let mut out = h(bytes);
        for (at, to) in jumps {
            let way = to.wrapping_sub(page.wrapping_add(*at as u32 + 4));
            out[*at..*at + 4].copy_from_slice(&way.to_le_bytes());
        }
        out
    }

    #[test]
    fn the_routines_are_the_expected_bytes_at_any_base() {
        // the image at the usual base and elsewhere, the page above and below it
        for (image, page) in [
            (IMAGE, PAGE),
            (134_217_728, PAGE),
            (IMAGE, 268_435_456),
            (268_435_456, 1_048_576),
        ] {
            let test = page + 112;
            let mut want = filled(
                "84C0 7406 80791400 740E E8 00000000 85C0 7505 E9 00000000 E9 00000000 CCCCCC \
                 60 8B8870010000 8B9074010000 8B0C8A 80791400 7405 E8 00000000 61 568BF0 578BFE E9 00000000 CCCCCCCCCCCCCCCCCC \
                 83F8FF 740A 8BF0 8B4238 E9 00000000 E9 00000000 CCCCCCCCCCCCCCCCCCCCCCCC \
                 51 E8 00000000 59 83F8FF 7553 A1 00000000 85C0 744A 8B5058 3B505C 7442 8B12 F782D8120000 5C020000 7534 \
                 A1 00000000 85C0 741F 83B86801000000 7416 51 8BC8 E8 00000000 59 85C0 7409 80B8FF00000000 750C 66C741140000 B801000000 C3 31C0 C3",
                page,
                &[
                    (11, test),
                    (20, image + 1_090_119),
                    (25, image + 1_090_066),
                    (55, test),
                    (67, image + 1_082_902),
                    (91, image + 1_091_306),
                    (96, image + 1_091_324),
                    (114, image + 1_107_200),
                    (177, image + 81_904),
                ],
            );
            // the two pointers are addresses, not ways
            want[125..129].copy_from_slice(&(image + 16_311_816).to_le_bytes());
            want[156..160].copy_from_slice(&(image + 16_311_864).to_le_bytes());
            assert_eq!(want, KNOWN.code(image, page));
        }
    }

    #[test]
    fn every_jump_and_call_of_the_routines_lands_on_an_instruction_or_in_the_game() {
        for (image, page) in [(IMAGE, PAGE), (268_435_456, 1_048_576)] {
            let all = decode(&KNOWN.code(image, page), page);
            let starts: Vec<u32> = all.iter().map(|i| i.ip32()).collect();
            let inside: Vec<u32> = all
                .iter()
                .filter(|i| {
                    [Mnemonic::Call, Mnemonic::Jmp, Mnemonic::Je, Mnemonic::Jne]
                        .contains(&i.mnemonic())
                })
                .map(|i| i.near_branch32())
                .filter(|to| (page..page + 210).contains(to))
                .collect();
            assert_eq!(15, inside.len());
            assert!(inside.iter().all(|to| starts.contains(to)));
        }
    }

    /// The bytes an instruction reads or writes in memory.
    fn width(i: &Instruction) -> usize {
        match i.memory_size() {
            MemorySize::UInt8 | MemorySize::Int8 => 1,
            MemorySize::UInt16 | MemorySize::Int16 => 2,
            _ => 4,
        }
    }

    /// Runs the routines on a made-up machine that knows just their instructions, until they jump into the game.
    struct Machine {
        code: Vec<Instruction>,
        memory: std::collections::HashMap<u32, u8>,
        registers: std::collections::HashMap<Register, u32>,
        stack: Vec<u32>,
        zero: bool,
        /// What the two functions of the game the routines call return.
        item: u32,
        spawn: u32,
    }

    impl Machine {
        fn get(&self, r: Register) -> u32 {
            let whole = if r == Register::AL { Register::EAX } else { r };
            let v = *self.registers.get(&whole).unwrap_or(&0);
            if r == Register::AL { v & 255 } else { v }
        }

        fn address(&self, i: &Instruction) -> u32 {
            let part = |r: Register| if r == Register::None { 0 } else { self.get(r) };
            part(i.memory_base())
                .wrapping_add(part(i.memory_index()).wrapping_mul(i.memory_index_scale()))
                .wrapping_add(i.memory_displacement32())
        }

        fn load(&self, at: u32, size: usize) -> u32 {
            (0..size as u32).fold(0, |v, n| {
                v | u32::from(*self.memory.get(&(at + n)).unwrap_or(&0)) << (8 * n)
            })
        }

        fn store(&mut self, at: u32, size: usize, value: u32) {
            for n in 0..size as u32 {
                self.memory.insert(at + n, (value >> (8 * n)) as u8);
            }
        }

        fn value(&self, i: &Instruction, n: u32) -> u32 {
            match i.op_kind(n) {
                OpKind::Register => self.get(i.op_register(n)),
                OpKind::Memory => self.load(self.address(i), width(i)),
                _ => i.immediate(n) as u32,
            }
        }

        fn run(&mut self, image: u32, from: u32) -> u32 {
            let mut at = from;
            for _ in 0..200 {
                let Some(i) = self.code.iter().find(|i| i.ip32() == at).copied() else {
                    return at.wrapping_sub(image);
                };
                at = i.next_ip32();
                match i.mnemonic() {
                    Mnemonic::Test => self.zero = self.value(&i, 0) & self.value(&i, 1) == 0,
                    Mnemonic::Cmp => self.zero = self.value(&i, 0) == self.value(&i, 1),
                    Mnemonic::Je if self.zero => at = i.near_branch32(),
                    Mnemonic::Jne if !self.zero => at = i.near_branch32(),
                    Mnemonic::Je | Mnemonic::Jne => {}
                    Mnemonic::Jmp => at = i.near_branch32(),
                    Mnemonic::Call => {
                        let to = i.near_branch32().wrapping_sub(image);
                        if to == KNOWN.ammo_item || to == KNOWN.player_spawn {
                            let v = if to == KNOWN.ammo_item {
                                self.item
                            } else {
                                self.spawn
                            };
                            self.registers.insert(Register::EAX, v);
                            self.registers.insert(Register::ECX, 57005);
                        } else {
                            self.stack.push(at);
                            at = i.near_branch32();
                        }
                    }
                    Mnemonic::Ret => at = self.stack.pop().unwrap(),
                    Mnemonic::Push => self.stack.push(self.value(&i, 0)),
                    Mnemonic::Pop => {
                        let v = self.stack.pop().unwrap();
                        self.registers.insert(i.op_register(0), v);
                    }
                    Mnemonic::Pushad => {
                        for r in ALL {
                            self.stack.push(self.get(r));
                        }
                    }
                    Mnemonic::Popad => {
                        for r in ALL.iter().rev() {
                            let v = self.stack.pop().unwrap();
                            self.registers.insert(*r, v);
                        }
                    }
                    Mnemonic::Mov | Mnemonic::Xor => {
                        let v = if i.mnemonic() == Mnemonic::Xor {
                            self.value(&i, 0) ^ self.value(&i, 1)
                        } else {
                            self.value(&i, 1)
                        };
                        if i.op0_kind() == OpKind::Register {
                            self.registers.insert(i.op0_register(), v);
                        } else {
                            self.store(self.address(&i), width(&i), v);
                        }
                    }
                    other => panic!("an instruction the machine does not know: {other:?}"),
                }
            }
            panic!("the routine does not end");
        }
    }

    const ALL: [Register; 7] = [
        Register::EAX,
        Register::ECX,
        Register::EDX,
        Register::EBX,
        Register::EBP,
        Register::ESI,
        Register::EDI,
    ];

    #[test]
    fn a_weapon_without_its_ammunition_clicks_where_ammunition_is_counted() {
        const WEAPON: u32 = 65_536;
        const LIST: u32 = 66_048;
        const MAGAZINE: u32 = 66_560;
        const CHARACTERS: u32 = 67_072;
        const PLAYERS: u32 = 67_584;
        const PLAYER: u32 = 73_728;
        const SCENARIOS: u32 = 81_920;
        const SPAWN: u32 = 82_944;
        // size 0 is a crossbow; `uncounted`: not at all, a practice zone, unlimited training
        for (size, rounds, item, uncounted) in [0, 2]
            .into_iter()
            .flat_map(|s| [0, 1].map(|r| (s, r)))
            .flat_map(|(s, r)| [7, u32::MAX].map(|i| (s, r, i)))
            .flat_map(|(s, r, i)| [0, 1, 2].map(|u| (s, r, i, u)))
        {
            let mut m = Machine {
                code: decode(&KNOWN.code(IMAGE, PAGE), PAGE),
                memory: Default::default(),
                registers: Default::default(),
                stack: Vec::new(),
                zero: false,
                item,
                spawn: SPAWN,
            };
            m.store(WEAPON + 368, 4, 0);
            m.store(WEAPON + 372, 4, LIST);
            m.store(LIST, 4, MAGAZINE);
            m.store(MAGAZINE + 20, 1, rounds);
            m.store(IMAGE + KNOWN.characters, 4, CHARACTERS);
            m.store(CHARACTERS + 88, 4, PLAYERS);
            m.store(CHARACTERS + 92, 4, PLAYERS + 8);
            m.store(PLAYERS, 4, PLAYER);
            m.store(PLAYER + 4824, 4, if uncounted == 1 { 4 } else { 0 });
            m.store(IMAGE + KNOWN.scenarios, 4, SCENARIOS);
            m.store(SCENARIOS + 360, 4, 1);
            m.store(SPAWN + 255, 1, u32::from(uncounted == 2));
            let empties = item == u32::MAX && uncounted == 0;
            let case = (size, rounds, item, uncounted);

            // the trigger step: the weapon in eax, then the game's own instructions with every register as it was
            m.registers = [
                (Register::EAX, WEAPON),
                (Register::EBX, 3),
                (Register::ECX, 4),
            ]
            .into();
            assert_eq!(1_082_902, m.run(IMAGE, PAGE + 32), "{case:?}");
            let left = if empties { 0 } else { rounds };
            assert_eq!(left, m.load(MAGAZINE + 20, 1), "{case:?}");
            let kept = [
                Register::EAX,
                Register::EBX,
                Register::ECX,
                Register::ESI,
                Register::EDI,
            ]
            .map(|r| m.get(r));
            assert_eq!([WEAPON, 3, 4, WEAPON, WEAPON], kept, "{case:?}");

            // what the replaced instructions themselves save
            assert_eq!(2, m.stack.len(), "{case:?}");
            m.stack.clear();

            // the firing function, with the round back as a switch of barrels would leave it
            m.store(MAGAZINE + 20, 1, rounds);
            m.registers = [(Register::EAX, size), (Register::ECX, MAGAZINE)].into();
            let click = (size > 0 && rounds == 0) || empties;
            let want = if click { 1_090_066 } else { 1_090_119 };
            assert_eq!(want, m.run(IMAGE, PAGE), "{case:?}");
            assert_eq!(MAGAZINE, m.get(Register::ECX), "{case:?}");
            assert_eq!(left, m.load(MAGAZINE + 20, 1), "{case:?}");
            assert!(m.stack.is_empty(), "{case:?}");
        }
    }

    #[test]
    fn the_places_the_routine_returns_to_are_the_ones_the_game_jumps_to() {
        let branch =
            |from: u32, count: usize| decode(&bytes_at(from, count), from)[0].near_branch32();
        // the trigger step goes on with what follows the replaced bytes, and no jump of its own goes into them
        assert_eq!(h("56 8BF0 57 8BFE"), bytes_at(KNOWN.trigger_site, 6));
        // the site's own two jumps go to the shot, and it falls through to the click
        assert_eq!(KNOWN.fire, branch(KNOWN.site + 2, 2));
        assert_eq!(KNOWN.fire, branch(KNOWN.site + 8, 2));
        assert_eq!(KNOWN.empty, KNOWN.site + 10);
        // the game's own jump past the move ends where the routine ends it
        assert_eq!(KNOWN.move_end, branch(1_091_262, 2));
        assert_eq!(KNOWN.move_on, KNOWN.move_site + 5);
        assert_eq!(h("8BF0 8B4238"), bytes_at(KNOWN.move_site, 5));
    }

    #[test]
    fn the_page_is_written_first_and_then_the_three_sites() {
        for image in [IMAGE, 134_217_728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                vec![
                    PAGE,
                    image + KNOWN.trigger_site,
                    image + KNOWN.site,
                    image + KNOWN.move_site
                ],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(EmptyAmmo::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(KNOWN.code(image, PAGE), game.writes[0].1);
            for (write, site, entry, filled_up) in [
                (1, 1_082_896, 32, "90"),
                (2, 1_090_056, 0, "9090909090"),
                (3, 1_091_301, 80, ""),
            ] {
                let want = filled(
                    &format!("E9 00000000 {filled_up}"),
                    image + site,
                    &[(1, PAGE + entry)],
                );
                assert_eq!((image + site, want), game.writes[write]);
            }
            for (i, b) in before.iter().enumerate() {
                let written = [
                    (KNOWN.trigger_site, 6),
                    (KNOWN.site, 10),
                    (KNOWN.move_site, 5),
                ]
                .iter()
                .any(|(s, n)| (*s as usize..*s as usize + n).contains(&i));
                if !written {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for n in 1..=KNOWN.checks.len() {
            let (at, expected) = KNOWN.checks[n - 1];
            for i in 0..expect(expected, IMAGE).len() {
                let mut game = game(IMAGE);
                let i = at as usize + i;
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        assert_eq!(
            Err("no memory could be allocated in the game".into()),
            KNOWN.apply(&mut no_page)
        );
        assert!(no_page.writes.is_empty());
        for (allowed, why) in [
            (0, "the routine could not be written"),
            (1, "the jump to the routine could not be written"),
            (
                2,
                "the jump to the routine could not be written, and the ones already written could not be taken back",
            ),
        ] {
            let mut game = game(IMAGE);
            game.writes_allowed = allowed;
            assert_eq!(Err(why.to_string()), KNOWN.apply(&mut game));
        }
    }

    #[test]
    fn a_site_that_cannot_be_written_takes_the_earlier_ones_back() {
        // the writes are the page, then the three sites
        for failing in 1..=3 {
            let mut game = game(IMAGE);
            let before = game.memory.clone();
            game.fails_once = Some(failing);
            assert_eq!(
                Err("the jump to the routine could not be written".to_string()),
                KNOWN.apply(&mut game)
            );
            assert_eq!(before, game.memory);
        }
    }
}
