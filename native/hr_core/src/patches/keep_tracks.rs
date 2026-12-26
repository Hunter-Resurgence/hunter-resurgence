use crate::game::{Game, Outcome, check_all, d, h, rel};

/// The game keeps a fixed number of tracks and blood drops for all animals of a reserve together. When all places are taken, each new one replaces the oldest of any animal but those a player follows at that moment, so the trail of an
/// animal the player followed or wounded before went long before its hour (#2486). This takes such tracks last: a track of an animal the hunters work on is replaced only when no other one is free, the oldest first among them. They work on
/// one of the last [`ANIMALS`] animals any player has taken a track of or confirmed a call of, and on every animal that has left blood, until the hunt ends and also after the game has put it back as a new animal. Nothing is excluded that is not excluded without the patch, and the number of tracks stays the same.
/// Three jumps to three routines in one writable page. The search: in the game's loop over all tracks, the compare of two ages becomes a compare of ranks, a rank being the age in seconds, less [`KEPT`] for an animal they work on; the best
/// rank so far lives in a local of the game's function that nothing reads after the player loop before this search. The setter of the followed animal (the player's own and, on a host, each guest's) puts the animal in front of the list
/// (of [`ANIMALS`], no animal twice). Making the index of the tracks, which the game does when a hunt loads and when a scenario resets the tracks, empties the list. The reset of the animals' populations at the end of a game day does not make it: the list and the blood marks stay, which only changes which track goes first.
/// Only the PC that keeps the tracks for everybody (a hunter alone, a host) searches; on a guest the list fills and is never read. The routines only compare the animals' addresses, never follow one.
/// Every value is checked before anything is written. Each jump is one write and harmless without the others: with an empty list and no search the game is unchanged, and a list that is never emptied only changes which track goes first.
#[derive(Debug, Clone, Copy)]
pub struct KeepTracks {
    /// Offset of the 15 bytes that compare a candidate's age with the best one; they become a jump to the routine and filler.
    pub search: u32,
    /// Offset of the 6 bytes that store the followed animal in the player; they become a jump to the routine and filler.
    pub setter: u32,
    /// Offset of the 7 bytes near the start of making the tracks' index; they become a jump to the routine and filler.
    pub new_store: u32,
    pub checks: &'static [(u32, &'static str)],
}

/// The animals taken up that the list holds.
const ANIMALS: u32 = 16;
/// Seconds taken off the age of a track of an animal the hunters work on, more than any track can be old (an hour), so that every other track goes first.
const KEPT: f32 = 131_072.0;
/// The page: the list of animals, [`KEPT`] at this offset, the routines from [`CODE`].
const KEPT_AT: u32 = 64;
const CODE: u32 = 128;
const SEARCH_LEN: u32 = 68;
const SETTER_LEN: u32 = 40;
const NEW_STORE_LEN: u32 = 30;
/// The lengths of the replaced instructions.
const SEARCH_WAS: u32 = 15;
const SETTER_WAS: u32 = 6;
const NEW_STORE_WAS: u32 = 7;
/// The search's two ways back, after the replaced bytes: the game takes this track as the best one (its next instruction), or goes on with the next.
const SKIP_AFTER_TAKE: u32 = 6;

impl KeepTracks {
    pub const KNOWN: Self = Self {
        search: 2682720,
        setter: 1886620,
        new_store: 2681672,
        checks: &[
            // the whole search: the game's loop over its tracks, which skips a drawn one, one of an animal at a player and one of a followed animal, keeps the oldest of the rest, and ends
            (
                2682582,
                "8B 44 24 4C 33 D2 33 DB C7 44 24 14 FF FF FF FF 89 54 24 1C 89 54 24 18 39 90 30 01 00 00 0F 8E 98 00 00 00 8B 88 30 01 00 00 89 4C 24 4C 8B 88 18 01 00 00 8D 9B 00 00 00 00 F6 41 08 04 75 5F 8B 69 38 F7 85 18 12 00 00 00 01 00 00 75 50 8B 85 0C 14 00 00 3B 85 10 14 00 00 75 42 FF 44 24 1C 8B C6 3B F7 74 1F 8D 49 00 39 28 74 14 83 C0 04 3B C7 75 F5 EB 0F 68 @10788880 FF 15 @9806452 3B C7 75 19 FF 44 24 18 85 DB 74 0B F3 0F 10 41 20 0F 2F 43 20 76 06 89 54 24 14 8B D9 42 81 C1 A4 00 00 00 3B 54 24 4C 7C 8E",
            ),
            // the one other use of the local the search routine keeps the best rank in: the player loop before the search notes each player there
            (
                2682217,
                "8B 50 58 8B 44 24 18 8B 0C C2 8D 04 C2 8B 40 04 89 4C 24 20 89 44 24 24",
            ),
            // the setter of the followed animal (offset 6628): the animal in eax, the player in edx
            (
                1886608,
                "8B 0D @16310268 83 EC 14 53 33 DB 89 82 E4 19 00 00 3B CB",
            ),
            // a new blood track is noted in its animal (offset 5304), which the animal's constructor clears
            (2668849, "39 9A 4C 01 00 00 75 06 89 B1 B8 14 00 00"),
            (
                2428208,
                "89 B5 A4 14 00 00 89 B5 A8 14 00 00 88 9D AC 14 00 00 89 9D B0 14 00 00 88 9D B4 14 00 00 89 9D B8 14 00 00",
            ),
            // making the tracks' index, and its two callers: a scenario's reset of the tracks and the loading of a hunt
            (
                2681648,
                "83 EC 20 F3 0F 10 2D @10666076 F3 0F 10 25 @11103136 A1 @16311872 57 F3 0F 11 6C 24 08",
            ),
            (
                2680920,
                "8B F7 89 9F 20 01 00 00 89 9F 28 01 00 00 89 9F 2C 01 00 00 89 9F 24 01 00 00 E8 B9 02 00 00",
            ),
            (2742229, "8B 77 2C E8 53 13 FF FF"),
        ],
    };

    /// The size of the page: the list, the number and the routines.
    pub const SIZE: usize = (CODE + SEARCH_LEN + SETTER_LEN + NEW_STORE_LEN) as usize;

    /// The page at `page` for an image loaded at `image`: the empty list, the number, then the three routines.
    pub fn page(&self, image: u32, page: u32) -> Vec<u8> {
        let mut bytes = vec![0; CODE as usize];
        bytes[KEPT_AT as usize..KEPT_AT as usize + 4].copy_from_slice(&KEPT.to_le_bytes());
        bytes.extend(self.search_code(image, page));
        bytes.extend(self.setter_code(image, page));
        bytes.extend(self.new_store_code(image, page));
        bytes
    }

    /// In the game's loop: ecx the candidate track, edx its index, ebx the best one so far (0: none), ebp the candidate's animal; eax is free, xmm0 is the candidate's age in the game's own compare.
    fn search_code(&self, image: u32, page: u32) -> Vec<u8> {
        let take = image.wrapping_add(self.search).wrapping_add(SEARCH_WAS);
        let at = page.wrapping_add(CODE);
        [
            // xmm0 = the age; blood: an animal they work on
            &h("F3 0F 10 41 20 83 BD B8 14 00 00 00 75 13")[..],
            // or one of the list
            &h("B8"),
            &d(ANIMALS - 1),
            &h("3B 2C 85"),
            &d(page),
            &h("74 05 48 79 F4 EB 08 F3 0F 5C 05"),
            &d(page.wrapping_add(KEPT_AT)),
            // the first candidate, or a higher rank than the best one's: it is the best
            &h("85 DB 74 07 0F 2F 44 24 20 76 0B F3 0F 11 44 24 20 E9"),
            &rel(at.wrapping_add(58), 5, take),
            &h("E9"),
            &rel(at.wrapping_add(63), 5, take.wrapping_add(SKIP_AFTER_TAKE)),
        ]
        .concat()
    }

    /// The replaced store, then the animal (not for 0, the end of a trail) goes to the front of the list, each entry before it one place back, up to its own old place.
    fn setter_code(&self, image: u32, page: u32) -> Vec<u8> {
        let at = page.wrapping_add(CODE + SEARCH_LEN);
        let back = image.wrapping_add(self.setter).wrapping_add(SETTER_WAS);
        [
            &h("89 82 E4 19 00 00 85 C0 74 19 51 56 89 C1 31 F6 87 0C B5")[..],
            &d(page),
            &h("39 C1 74 06 46 83 FE"),
            &[ANIMALS as u8],
            &h("72 EF 5E 59 E9"),
            &rel(at.wrapping_add(35), 5, back),
        ]
        .concat()
    }

    /// Empties the list, then the replaced instructions.
    fn new_store_code(&self, image: u32, page: u32) -> Vec<u8> {
        let at = page.wrapping_add(CODE + SEARCH_LEN + SETTER_LEN);
        let back = image
            .wrapping_add(self.new_store)
            .wrapping_add(NEW_STORE_WAS);
        [
            &h("51 B9")[..],
            &d(ANIMALS - 1),
            &h("83 24 8D"),
            &d(page),
            &h("00 49 79 F5 59 57 F3 0F 11 6C 24 08 E9"),
            &rel(at.wrapping_add(25), 5, back),
        ]
        .concat()
    }

    /// The three jumps: the offset of each replaced place, the length of it and the page offset of its routine.
    fn jumps(&self) -> [(u32, u32, u32); 3] {
        [
            (
                self.new_store,
                NEW_STORE_WAS,
                CODE + SEARCH_LEN + SETTER_LEN,
            ),
            (self.setter, SETTER_WAS, CODE + SEARCH_LEN),
            (self.search, SEARCH_WAS, CODE),
        ]
    }

    /// Checks every place, then writes the page and the three jumps, the one that reads the list last; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let page = game.allocate(Self::SIZE, true);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(page, &self.page(image, page)) {
            return Err("the routines could not be written".into());
        }
        for (place, was, code) in self.jumps() {
            let site = image.wrapping_add(place);
            let mut jump = [&h("E9")[..], &rel(site, 5, page.wrapping_add(code))].concat();
            jump.resize(was as usize, 0x90);
            if !game.write(site, &jump) {
                return Err(
                    "a jump to a routine could not be written; the writes before it are harmless"
                        .into(),
                );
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
    use iced_x86::{Code, Decoder, DecoderOptions, Instruction, Mnemonic, OpKind, Register};
    use std::collections::HashMap;

    const KNOWN: KeepTracks = KeepTracks::KNOWN;
    const IMAGE_SIZE: usize = 2_750_000;

    // an image built from the real checks (the last one lies below IMAGE_SIZE)
    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0u8; IMAGE_SIZE];
        for (at, expected) in KNOWN.checks {
            let bytes = expect(expected, image);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(image, memory)
    }

    /// An image base, a page, the three routines and the three jumps, all written out by hand.
    struct Literal {
        image: u32,
        page: u32,
        routines: [&'static str; 3],
        jumps: [&'static str; 3],
    }

    // a page below the image, one above it, and another image base
    const LITERALS: [Literal; 3] = [
        Literal {
            image: 0x40_0000,
            page: 0x20_0000,
            routines: [
                "F3 0F 10 41 20 83 BD B8 14 00 00 00 75 13 B8 0F 00 00 00 3B 2C 85 00 00 20 00 74 05 48 79 F4 EB 08 F3 0F 5C 05 40 00 20 00 85 DB 74 07 0F 2F 44 24 20 76 0B F3 0F 11 44 24 20 E9 B0 EE 48 00 E9 B1 EE 48 00",
                "89 82 E4 19 00 00 85 C0 74 19 51 56 89 C1 31 F6 87 0C B5 00 00 20 00 39 C1 74 06 46 83 FE 10 72 EF 5E 59 E9 B6 C8 3C 00",
                "51 B9 0F 00 00 00 83 24 8D 00 00 20 00 00 49 79 F5 59 57 F3 0F 11 6C 24 08 E9 45 EA 48 00",
            ],
            jumps: [
                "E9 9F 15 B7 FF 90 90",
                "E9 23 37 C3 FF 90",
                "E9 1B 11 B7 FF 90 90 90 90 90 90 90 90 90 90",
            ],
        },
        Literal {
            image: 0x40_0000,
            page: 0x400_0000,
            routines: [
                "F3 0F 10 41 20 83 BD B8 14 00 00 00 75 13 B8 0F 00 00 00 3B 2C 85 00 00 00 04 74 05 48 79 F4 EB 08 F3 0F 5C 05 40 00 00 04 85 DB 74 07 0F 2F 44 24 20 76 0B F3 0F 11 44 24 20 E9 B0 EE 68 FC E9 B1 EE 68 FC",
                "89 82 E4 19 00 00 85 C0 74 19 51 56 89 C1 31 F6 87 0C B5 00 00 00 04 39 C1 74 06 46 83 FE 10 72 EF 5E 59 E9 B6 C8 5C FC",
                "51 B9 0F 00 00 00 83 24 8D 00 00 00 04 00 49 79 F5 59 57 F3 0F 11 6C 24 08 E9 45 EA 68 FC",
            ],
            jumps: [
                "E9 9F 15 97 03 90 90",
                "E9 23 37 A3 03 90",
                "E9 1B 11 97 03 90 90 90 90 90 90 90 90 90 90",
            ],
        },
        Literal {
            image: 0x7A_0000,
            page: 0x20_0000,
            routines: [
                "F3 0F 10 41 20 83 BD B8 14 00 00 00 75 13 B8 0F 00 00 00 3B 2C 85 00 00 20 00 74 05 48 79 F4 EB 08 F3 0F 5C 05 40 00 20 00 85 DB 74 07 0F 2F 44 24 20 76 0B F3 0F 11 44 24 20 E9 B0 EE 82 00 E9 B1 EE 82 00",
                "89 82 E4 19 00 00 85 C0 74 19 51 56 89 C1 31 F6 87 0C B5 00 00 20 00 39 C1 74 06 46 83 FE 10 72 EF 5E 59 E9 B6 C8 76 00",
                "51 B9 0F 00 00 00 83 24 8D 00 00 20 00 00 49 79 F5 59 57 F3 0F 11 6C 24 08 E9 45 EA 82 00",
            ],
            jumps: [
                "E9 9F 15 7D FF 90 90",
                "E9 23 37 89 FF 90",
                "E9 1B 11 7D FF 90 90 90 90 90 90 90 90 90 90",
            ],
        },
    ];

    #[test]
    fn the_page_and_the_jumps_are_the_expected_bytes_at_any_base_and_page() {
        for Literal {
            image,
            page,
            routines,
            jumps,
        } in LITERALS
        {
            let mut game = game(image);
            game.page_at = page;
            assert_eq!(KNOWN.apply(&mut game), Ok(()));
            let mut expected = vec![0u8; 128];
            expected[64..68].copy_from_slice(&h("00 00 00 48")); // 131072.0
            expected.extend(routines.iter().flat_map(|r| h(r)));
            assert_eq!(expected.len(), KeepTracks::SIZE);
            assert_eq!(game.writes[0], (page, expected));
            // the new store's jump, the setter's, then the search's
            let written: Vec<(u32, Vec<u8>)> = [2_681_672u32, 1_886_620, 2_682_720]
                .into_iter()
                .zip(jumps)
                .map(|(at, jump)| (image + at, h(jump)))
                .collect();
            assert_eq!(game.writes[1..], written[..]);
            assert!(game.last_writable);
            assert_eq!(game.allocated, KeepTracks::SIZE);
        }
    }

    #[test]
    fn each_routine_decodes_whole_and_stays_inside_itself_or_leaves_for_the_game() {
        let page = KNOWN.page(IMAGE, PAGE);
        let code = PAGE + CODE;
        let exits = [
            IMAGE + 2_682_735,
            IMAGE + 2_682_741,
            IMAGE + 1_886_626,
            IMAGE + 2_681_679,
        ];
        let lengths = [SEARCH_LEN, SETTER_LEN, NEW_STORE_LEN];
        let mut from = CODE as usize;
        for length in lengths {
            let part = &page[from..from + length as usize];
            let at = PAGE + from as u32;
            let mut starts = Vec::new();
            let mut targets = Vec::new();
            let mut decoder = Decoder::with_ip(32, part, u64::from(at), DecoderOptions::NONE);
            while decoder.can_decode() {
                let instruction = decoder.decode();
                assert!(!instruction.is_invalid());
                starts.push(instruction.ip32());
                if instruction.op0_kind() == OpKind::NearBranch32 {
                    targets.push(instruction.near_branch32());
                }
            }
            for target in targets {
                assert!(
                    exits.contains(&target) || (target >= code && starts.contains(&target)),
                    "a jump to {target:#x}"
                );
            }
            from += length as usize;
        }
        assert_eq!(from, page.len());
    }

    #[test]
    fn a_checked_byte_that_differs_is_refused_with_nothing_written() {
        for (i, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for offset in 0..expect(expected, IMAGE).len() {
                let mut game = game(IMAGE);
                game.memory[*at as usize + offset] ^= 1;
                assert_eq!(
                    KNOWN.apply(&mut game),
                    Err(format!("check {} holds other values", i + 1))
                );
                assert!(game.writes.is_empty());
                assert_eq!(game.allocated, 0);
            }
        }
    }

    #[test]
    fn a_failed_start_says_why_and_writes_no_jump_after_the_failure() {
        let mut none = game(IMAGE);
        none.can_allocate = false;
        assert_eq!(
            KNOWN.apply(&mut none),
            Err("no memory could be allocated in the game".into())
        );
        assert!(none.writes.is_empty());
        for allowed in 0..4 {
            let mut game = game(IMAGE);
            game.writes_allowed = allowed;
            assert!(KNOWN.apply(&mut game).is_err());
            assert_eq!(game.writes.len(), allowed);
        }
        assert_eq!(
            KNOWN.apply(&mut FakeGame::new(0, Vec::new())),
            Err("the game's memory could not be read".into())
        );
    }

    /// The instructions of the three routines, run on made-up memory: the only forms they use.
    struct Cpu {
        image_exits: [u32; 4],
        code: Vec<u8>,
        /// Dwords by address; a read of one that was never set fails the test.
        memory: HashMap<u32, u32>,
        regs: HashMap<Register, u32>,
        xmm0: f32,
        xmm5: f32,
        zf: bool,
        sf: bool,
        cf: bool,
    }

    impl Cpu {
        fn address(&self, i: &Instruction) -> u32 {
            let base = match i.memory_base() {
                Register::None => 0,
                r => self.regs[&r],
            };
            let index = match i.memory_index() {
                Register::None => 0,
                r => self.regs[&r] * i.memory_index_scale(),
            };
            base.wrapping_add(index)
                .wrapping_add(i.memory_displacement32())
        }

        fn read(&self, at: u32) -> u32 {
            *self
                .memory
                .get(&at)
                .unwrap_or_else(|| panic!("a read of {at:#x}"))
        }

        fn value(&self, i: &Instruction, operand: u32) -> u32 {
            match i.op_kind(operand) {
                OpKind::Register => self.regs[&i.op_register(operand)],
                OpKind::Memory => self.read(self.address(i)),
                _ => i.immediate(operand) as u32,
            }
        }

        fn set(&mut self, i: &Instruction, value: u32) {
            match i.op0_kind() {
                OpKind::Register => {
                    self.regs.insert(i.op0_register(), value);
                }
                _ => {
                    let at = self.address(i);
                    self.memory.insert(at, value);
                }
            }
        }

        fn flags(&mut self, result: u32, borrow: bool) {
            (self.zf, self.sf, self.cf) = (result == 0, result >> 31 == 1, borrow);
        }

        /// Runs from the page offset `from` until a jump into the game; returns its target.
        fn run(&mut self, from: u32) -> u32 {
            let mut at = PAGE + from;
            for _ in 0..1000 {
                if self.image_exits.contains(&at) {
                    return at;
                }
                let offset = (at - PAGE) as usize;
                let mut decoder = Decoder::with_ip(32, &self.code[offset..], u64::from(at), 0);
                let i = decoder.decode();
                let mut next = at + i.len() as u32;
                match i.mnemonic() {
                    Mnemonic::Mov => {
                        let v = self.value(&i, 1);
                        self.set(&i, v);
                    }
                    Mnemonic::Movss if i.code() == Code::Movss_xmm_xmmm32 => {
                        self.xmm0 = f32::from_bits(self.value(&i, 1));
                    }
                    Mnemonic::Movss => {
                        let v = if i.op1_register() == Register::XMM0 {
                            self.xmm0
                        } else {
                            assert_eq!(i.op1_register(), Register::XMM5);
                            self.xmm5
                        };
                        self.set(&i, v.to_bits());
                    }
                    Mnemonic::Subss => self.xmm0 -= f32::from_bits(self.value(&i, 1)),
                    Mnemonic::Comiss => {
                        let other = f32::from_bits(self.value(&i, 1));
                        (self.zf, self.sf, self.cf) =
                            (self.xmm0 == other, false, self.xmm0 < other);
                    }
                    Mnemonic::Cmp => {
                        let (a, b) = (self.value(&i, 0), self.value(&i, 1));
                        self.flags(a.wrapping_sub(b), a < b);
                    }
                    Mnemonic::Test => {
                        let v = self.value(&i, 0) & self.value(&i, 1);
                        self.flags(v, false);
                    }
                    Mnemonic::And | Mnemonic::Xor => {
                        let (a, b) = (self.value(&i, 0), self.value(&i, 1));
                        let v = if i.mnemonic() == Mnemonic::And {
                            a & b
                        } else {
                            a ^ b
                        };
                        self.set(&i, v);
                        self.flags(v, false);
                    }
                    Mnemonic::Inc => {
                        let v = self.value(&i, 0).wrapping_add(1);
                        self.set(&i, v);
                        self.flags(v, self.cf);
                    }
                    Mnemonic::Dec => {
                        let v = self.value(&i, 0).wrapping_sub(1);
                        self.set(&i, v);
                        self.flags(v, self.cf);
                    }
                    Mnemonic::Xchg => {
                        let (a, b) = (self.value(&i, 0), self.value(&i, 1));
                        self.set(&i, b);
                        self.regs.insert(i.op1_register(), a);
                    }
                    Mnemonic::Push => {
                        let esp = self.regs[&Register::ESP] - 4;
                        let v = self.value(&i, 0);
                        self.regs.insert(Register::ESP, esp);
                        self.memory.insert(esp, v);
                    }
                    Mnemonic::Pop => {
                        let esp = self.regs[&Register::ESP];
                        let v = self.read(esp);
                        self.regs.insert(Register::ESP, esp + 4);
                        self.set(&i, v);
                    }
                    Mnemonic::Jmp => next = i.near_branch32(),
                    mnemonic @ (Mnemonic::Je
                    | Mnemonic::Jne
                    | Mnemonic::Jns
                    | Mnemonic::Jb
                    | Mnemonic::Jbe) => {
                        let taken = match mnemonic {
                            Mnemonic::Je => self.zf,
                            Mnemonic::Jne => !self.zf,
                            Mnemonic::Jns => !self.sf,
                            Mnemonic::Jb => self.cf,
                            _ => self.cf || self.zf,
                        };
                        if taken {
                            next = i.near_branch32();
                        }
                    }
                    other => panic!("an instruction the routines were not to use: {other:?}"),
                }
                at = next;
            }
            panic!("the routine does not leave")
        }
    }

    const STACK: u32 = 0x1000_0000;
    const PLAYER: u32 = 0x1100_0000;
    const RECORDS: u32 = 0x1200_0000;
    const ANIMAL: u32 = 0x1300_0000;

    fn cpu() -> Cpu {
        let code = KNOWN.page(IMAGE, PAGE);
        let memory = (0..CODE / 4)
            .map(|i| {
                let at = i as usize * 4;
                let v = u32::from_le_bytes(code[at..at + 4].try_into().unwrap());
                (PAGE + i * 4, v)
            })
            .collect();
        Cpu {
            image_exits: [
                IMAGE + 2_682_735,
                IMAGE + 2_682_741,
                IMAGE + 1_886_626,
                IMAGE + 2_681_679,
            ],
            code,
            memory,
            regs: HashMap::new(),
            xmm0: 0.0,
            xmm5: 0.0,
            zf: false,
            sf: false,
            cf: false,
        }
    }

    struct Random(u64);

    impl Random {
        fn below(&mut self, n: u64) -> u64 {
            self.0 ^= self.0 << 13;
            self.0 ^= self.0 >> 7;
            self.0 ^= self.0 << 17;
            self.0 % n
        }
    }

    const REGISTERS: [Register; 7] = [
        Register::EAX,
        Register::ECX,
        Register::EDX,
        Register::EBX,
        Register::EBP,
        Register::ESI,
        Register::EDI,
    ];

    fn scramble(cpu: &mut Cpu, random: &mut Random) {
        for r in REGISTERS {
            cpu.regs.insert(r, random.below(1 << 31) as u32);
        }
        cpu.regs.insert(Register::ESP, STACK);
    }

    // the registers after a run are those before it, but for the ones named
    fn kept(cpu: &Cpu, before: &HashMap<Register, u32>, but: &[Register]) {
        for (r, v) in before {
            if !but.contains(r) {
                assert_eq!(cpu.regs[r], *v, "{r:?}");
            }
        }
    }

    fn list(cpu: &Cpu) -> Vec<u32> {
        (0..16).map(|i| cpu.read(PAGE + i * 4)).collect()
    }

    // the game's setter call with `animal` (0: a trail ends)
    fn take_up(cpu: &mut Cpu, random: &mut Random, model: &mut Vec<u32>, animal: u32) {
        scramble(cpu, random);
        cpu.regs.insert(Register::EAX, animal);
        cpu.regs.insert(Register::EDX, PLAYER);
        let before = cpu.regs.clone();
        assert_eq!(cpu.run(CODE + SEARCH_LEN), IMAGE + 1_886_626);
        kept(cpu, &before, &[]);
        assert_eq!(cpu.read(PLAYER + 6628), animal);
        if animal != 0 {
            model.retain(|a| *a != animal);
            model.insert(0, animal);
            model.truncate(16);
        }
        let mut expected = model.clone();
        expected.resize(16, 0);
        assert_eq!(list(cpu), expected);
    }

    fn new_store(cpu: &mut Cpu, random: &mut Random) {
        scramble(cpu, random);
        cpu.xmm5 = random.below(1000) as f32;
        let before = cpu.regs.clone();
        assert_eq!(cpu.run(CODE + SEARCH_LEN + SETTER_LEN), IMAGE + 2_681_679);
        // the replaced push and store stay done
        assert_eq!(cpu.regs[&Register::ESP], STACK - 4);
        assert_eq!(cpu.read(STACK - 4), before[&Register::EDI]);
        assert_eq!(cpu.read(STACK + 4), cpu.xmm5.to_bits());
        kept(cpu, &before, &[Register::ESP]);
        assert_eq!(list(cpu), vec![0; 16]);
    }

    #[test]
    fn the_search_takes_what_the_model_takes_in_random_stores() {
        let mut random = Random(0x2486);
        let mut cpu = cpu();
        let mut model: Vec<u32> = Vec::new();
        let (mut protected_taken, mut forgotten) = (0, 0);
        for case in 0..3000 {
            if random.below(8) == 0 {
                new_store(&mut cpu, &mut random);
                model.clear();
                forgotten += 1;
            }
            // half the stores have few animals, so that all of them end up worked on
            let animals = 1 + random.below(if case % 2 == 0 { 40 } else { 6 }) as u32;
            let animal = |n: u32| ANIMAL + n * 0x1600;
            for _ in 0..random.below(30) {
                let picked = match random.below(6) {
                    0 => 0,
                    _ => animal(random.below(u64::from(animals)) as u32),
                };
                take_up(&mut cpu, &mut random, &mut model, picked);
            }
            let bled: Vec<bool> = (0..animals).map(|_| random.below(8) == 0).collect();
            for (n, bled) in bled.iter().enumerate() {
                let blood = if *bled { RECORDS } else { 0 };
                cpu.memory.insert(animal(n as u32) + 5304, blood);
            }
            // the candidates the game hands to the compare: index, animal, age (few different ages, so that ties occur)
            let spread = if case % 3 == 0 { 8 } else { 3600 };
            let candidates: Vec<(u32, u32, f32)> = (0..random.below(120) as u32)
                .filter_map(|index| {
                    let a = random.below(u64::from(animals)) as u32;
                    let age = random.below(spread) as f32 + 0.25;
                    (random.below(4) != 0).then_some((index, a, age))
                })
                .collect();

            scramble(&mut cpu, &mut random);
            cpu.memory.insert(STACK + 32, random.below(1 << 32) as u32);
            let mut best = None;
            let mut ebx = 0;
            for &(index, a, age) in &candidates {
                let record = RECORDS + index * 164;
                cpu.memory.insert(record + 32, age.to_bits());
                cpu.regs.insert(Register::ECX, record);
                cpu.regs.insert(Register::EDX, index);
                cpu.regs.insert(Register::EBX, ebx);
                cpu.regs.insert(Register::EBP, animal(a));
                let before = cpu.regs.clone();
                let exit = cpu.run(CODE);
                kept(&cpu, &before, &[Register::EAX]);
                if exit == IMAGE + 2_682_735 {
                    // the game's own two instructions there
                    ebx = record;
                    best = Some(index);
                }
            }

            let works_on = |a: u32| bled[a as usize] || model.contains(&animal(a));
            // the oldest of the others, else the oldest of those worked on; the first of equals
            let expected = candidates.iter().copied().reduce(|b, c| {
                let better = (!works_on(c.1), c.2) > (!works_on(b.1), b.2);
                if better { c } else { b }
            });
            assert_eq!(best, expected.map(|c| c.0), "case {case}: {candidates:?}");
            if expected.is_some_and(|c| works_on(c.1)) {
                protected_taken += 1;
            }
        }
        // the cases the test is about did occur
        assert!(
            protected_taken > 100 && forgotten > 100,
            "{protected_taken} {forgotten}"
        );
    }

    #[test]
    fn the_list_holds_the_last_sixteen_animals_and_a_new_index_empties_it() {
        let mut random = Random(16);
        let mut cpu = cpu();
        let mut model = Vec::new();
        for n in 1..=16 {
            take_up(&mut cpu, &mut random, &mut model, ANIMAL + n);
        }
        // the first one taken up again goes to the front, so the next new one drops the second
        take_up(&mut cpu, &mut random, &mut model, ANIMAL + 1);
        take_up(&mut cpu, &mut random, &mut model, ANIMAL + 17);
        assert_eq!(list(&cpu)[..3], [ANIMAL + 17, ANIMAL + 1, ANIMAL + 16]);
        assert!(!list(&cpu).contains(&(ANIMAL + 2)));
        new_store(&mut cpu, &mut random);
    }
}
