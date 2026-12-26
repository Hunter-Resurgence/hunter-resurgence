use crate::game::{Game, Outcome, check_all, d, h, rel};

/// A placed blind is a closed box for a dog, and the game can set a dog inside it without giving it a place there (at the hunt start, 2 m ahead of the hunter); sent for a bird, only a dog with a place is taken out, so this one ran against the wall.
/// The call in the retrieve's first step that asks "does the dog have a place in a blind?" is pointed at a routine. It asks the same question first and returns a yes unchanged.
/// On a no, when the player's own dog is inside the walls of a ground or waterfowl blind, it takes the dog out with the game's own exit: to the spot where the hunter stood before he sat down in this blind, or where he stands when he sits in none, which is where the game itself puts a dog it brings to the hunter.
/// A hunter seated in another blind, a stand or on a shooting mat gives no spot, and neither does one in a hunting tower (of the reserve or deployable), in a vehicle, or more than 3 m above or below the dog: nothing is done.
/// The height limit is for what no mark shows, a rock or a roof. A blind stands on the ground and the fetch is ordered within 20 m, so 3 m leaves a slope of 15 % between dog and hunter; on a steeper one the dog stays as today, and a deployable tower's floor (5.2 m up) is well above it.
/// Inside the walls is less than 3 m from the blind's middle and, along both of its axes, less than the first dog place plus 0.45 m. That reaches past the outer wall of some blinds, so a dog standing close outside can be moved too.
/// The routine returns "no place", so the retrieve goes on as for a dog outside. It keeps `ebx`, `esi`, `edi`, `ebp` and the stack; the game loads the other registers again before it reads them.
/// Every place is checked before anything is written; on any other value nothing is written.
/// It acts only when the dog is sent for a bird (one set inside at the hunt start stands there until then), and each player needs it for his own dog.
/// Another placed blind in the way can still keep a dog from coming back with the bird.
#[derive(Debug, Clone, Copy)]
pub struct DogInBlind {
    /// Offset from the image base of the call that asks whether the dog has a place: only its 4-byte target is changed.
    pub site: u32,
    /// Offset of the function that answers it (the dog in `eax`), which the routine calls first.
    pub has_place: u32,
    /// Offset of the global that holds the list of enterables (8-byte entries from +8 to +12: object, reference block).
    pub enterables: u32,
    /// Offset of the method table of a ground or waterfowl blind.
    pub blind: u32,
    /// Offset of the function that finds a placed item by owner (`edi`) and item id (pushed, the caller cleans up).
    pub item: u32,
    /// Offset of the global that leads to the local player.
    pub players: u32,
    /// Offset of the blind's own "the dog leaves" method (`ecx` = the blind), which moves the local player's active dog.
    pub leave: u32,
    /// The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex (`@N` = the 4 bytes of image base + N).
    pub checks: &'static [(u32, &'static str)],
}

/// The routine with its six fields, which move with the image or the page, as zeros.
const ROUTINE: &str = "\
    E80000000085C00F851B0200005556578B0D0000000085C90F84050200008B71088B690C39EE0F83F70100008B46\
    048B3E83C60885C074EC8378040074E6813F0000000075DE8B87400100003B874401000074D0F30F108310010000\
    F30F5C87A8000000F30F108B14010000F30F5C8FAC000000F30F109318010000F30F5C97B00000000F28D8F30F59\
    D80F28E1F30F59E1F30F58DC0F28E2F30F59E2F30F58DCB900001041660F6EE90F2FDD0F8371FFFFFFB96666E63E\
    660F6EE90F28D8F30F595F780F28E1F30F59677CF30F58DC0F28E2F30F59A780000000F30F58DCF30F59DB8B0881\
    E1FFFFFF7F660F6EE1F30F58E5F30F59E40F2FDC0F8324FFFFFFF30F598798000000F30F598F9C000000F30F5997\
    A0000000F30F58C1F30F58C2F30F59C08B480881E1FFFFFF7F660F6EE1F30F58E5F30F59E40F2FC40F83E2FEFFFF\
    57FF77488BBFC4000000E80000000083C4045F85C00F84C7FEFFFF83B8B4010000020F84BAFEFFFF8B1500000000\
    8B52588B128B82C01A00003B83740400000F859C0000008DB7F40000008B82881A00003B4748750E8B8A8C1A0000\
    3B8FC4000000744583F8FF75788BB2F4150000F682D812000002756983BE60030000007560F30F108614010000F3\
    0F5C8314010000F30F59C0B900001041660F6EE90F2FC5773E81C61001000057568DB3E000000081C700010000B9\
    10000000F3A55E5F8B068987300100008B46048987340100008B460889873801000089F9E80000000031C05F5E5D\
    C3";

impl DogInBlind {
    pub const KNOWN: Self = Self {
        site: 3761675,
        has_place: 2477040,
        enterables: 16311896,
        blind: 10833208,
        item: 1169776,
        players: 16311816,
        leave: 681776,
        checks: &[
            // the retrieve's first step: the dog from its character, the replaced call, and the test of its answer
            (3761669, "8B 83 74 04 00 00 E8 E0 65 EC FF 84 C0 74 62"),
            // the question: the dog's blind item and owner, the item lookup, a yes or no
            (
                2477040,
                "8B 88 A4 14 00 00 57 8B B8 A8 14 00 00 51 E8 6D 0D EC FF 83 C4 04 F7 D8 1B C0 F7 D8 5F C3",
            ),
            // the item lookup: the local player's global
            (1169776, "8B 15 @16311816 85 D2 75 0D"),
            // the exit: its cookie and the local player's global
            (
                681776,
                "83 EC 60 A1 @12825424 33 C4 89 44 24 5C A1 @16311816",
            ),
            // the exit reads the place it moves the dog to
            (681948, "F3 0F 10 96 38 01 00 00"),
            // entering stores where the hunter stood
            (680547, "66 0F D6 86 F4 00 00 00"),
            // packing up sets the item's state to 2
            (691032, "C7 86 B4 01 00 00 02 00 00 00"),
            // the blind's destructor writes its method tables
            (679688, "C7 06 @10833208 C7 46 04 @10833260"),
            // a read of the list of enterables
            (681165, "8B 0D @16311896"),
            // the tower mark: bit 2 of the player's place word
            (
                1874875,
                "8B 91 D8 12 00 00 D1 EA C7 44 24 20 FF FF FF FF F6 C2 01",
            ),
            // the hunter's vehicle
            (1863668, "8B 85 F4 15 00 00 8B B8 60 03 00 00"),
        ],
    };

    /// The routine's size.
    pub const SIZE: usize = 553;

    /// The routine, for this image base and at this page address.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = h(ROUTINE);
        let call = |to: u32, at: u32| rel(page.wrapping_add(at - 1), 5, image.wrapping_add(to));
        for (at, field) in [
            (1, call(self.has_place, 1)),
            (18, d(image.wrapping_add(self.enterables))),
            (64, d(image.wrapping_add(self.blind))),
            (333, call(self.item, 333)),
            (364, d(image.wrapping_add(self.players))),
            (543, call(self.leave, 543)),
        ] {
            c[at as usize..at as usize + 4].copy_from_slice(&field);
        }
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
        if game.write(site.wrapping_add(1), &rel(site, 5, page)) {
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
    use crate::game::expect;
    use crate::patches::dog_answer::DogAnswer;
    use crate::patches::empty_fetch::EmptyFetch;
    use iced_x86::{Decoder, DecoderOptions, Instruction, Mnemonic, OpKind, Register};
    use std::cmp::Ordering;
    use std::collections::HashMap;

    const K: DogInBlind = DogInBlind::KNOWN;

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 3_800_000];
        for (at, expected) in K.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    /// The routine as literal bytes around the six fields that move.
    fn routine([has_place, list, blind, item, players, leave]: [&str; 6]) -> String {
        format!(
            "E8{has_place}85C00F851B0200005556578B0D{list}85C90F84050200008B71088B690C39EE0F83F70100008B46\
             048B3E83C60885C074EC8378040074E6813F{blind}75DE8B87400100003B874401000074D0F30F108310010000\
             F30F5C87A8000000F30F108B14010000F30F5C8FAC000000F30F109318010000F30F5C97B00000000F28D8F30F59\
             D80F28E1F30F59E1F30F58DC0F28E2F30F59E2F30F58DCB900001041660F6EE90F2FDD0F8371FFFFFFB96666E63E\
             660F6EE90F28D8F30F595F780F28E1F30F59677CF30F58DC0F28E2F30F59A780000000F30F58DCF30F59DB8B0881\
             E1FFFFFF7F660F6EE1F30F58E5F30F59E40F2FDC0F8324FFFFFFF30F598798000000F30F598F9C000000F30F5997\
             A0000000F30F58C1F30F58C2F30F59C08B480881E1FFFFFF7F660F6EE1F30F58E5F30F59E40F2FC40F83E2FEFFFF\
             57FF77488BBFC4000000E8{item}83C4045F85C00F84C7FEFFFF83B8B4010000020F84BAFEFFFF8B15{players}\
             8B52588B128B82C01A00003B83740400000F859C0000008DB7F40000008B82881A00003B4748750E8B8A8C1A0000\
             3B8FC4000000744583F8FF75788BB2F4150000F682D812000002756983BE60030000007560F30F108614010000F3\
             0F5C8314010000F30F59C0B900001041660F6EE90F2FC5773E81C61001000057568DB3E000000081C700010000B9\
             10000000F3A55E5F8B068987300100008B46048987340100008B460889873801000089F9E8{leave}31C05F5E5D\
             C3"
        )
    }

    #[test]
    fn the_routine_is_the_expected_bytes_with_the_page_above_and_below_the_image() {
        for (image, fields) in [
            (
                4194304,
                [
                    "EBCB65FC", "58E63801", "384DE500", "1FD851FC", "08E63801", "0D654AFC",
                ],
            ),
            (
                134217728,
                [
                    "EBCB2504", "58E6F808", "384DA508", "1FD81104", "08E6F808", "0D650A04",
                ],
            ),
        ] {
            let code = K.code(image, 67108864);
            assert_eq!(routine(fields), hex(&code));
            assert_eq!(553, code.len());
            assert_eq!(DogInBlind::SIZE, code.len());
        }
    }

    #[test]
    fn the_routine_decodes_whole_and_its_jumps_land_on_instructions() {
        let code = K.code(IMAGE, PAGE);
        let mut dec = Decoder::with_ip(32, &code, PAGE as u64, DecoderOptions::NONE);
        let (mut starts, mut jumps, mut calls) = (Vec::new(), Vec::new(), Vec::new());
        while dec.can_decode() {
            let i = dec.decode();
            assert!(!i.is_invalid());
            starts.push(i.ip32());
            match i.mnemonic() {
                Mnemonic::Call => calls.push(i.near_branch32()),
                Mnemonic::Je | Mnemonic::Jne | Mnemonic::Jae | Mnemonic::Ja => {
                    jumps.push(i.near_branch32());
                }
                _ => {}
            }
        }
        assert_eq!(
            vec![IMAGE + K.has_place, IMAGE + K.item, IMAGE + K.leave],
            calls
        );
        assert!(jumps.iter().all(|j| starts.contains(j)));
        // the loop's head, the test for "on foot", the exit's preparation, the end with "no place" and the return of a yes
        for j in &jumps {
            assert!([PAGE + 36, PAGE + 422, PAGE + 491, PAGE + 547, PAGE + 552].contains(j));
        }
    }

    #[test]
    fn the_real_call_is_inside_the_first_check_and_points_at_the_checked_question() {
        let (at, expected) = K.checks[0];
        let e = h(expected);
        assert_eq!(K.site, at + 6);
        assert_eq!(232, e[6]);
        let target = K
            .site
            .wrapping_add(5)
            .wrapping_add(u32::from_le_bytes(e[7..11].try_into().unwrap()));
        assert_eq!(K.has_place, target);
        assert_eq!(K.has_place, K.checks[1].0);
        assert_eq!(K.item, K.checks[2].0);
        assert_eq!(K.leave, K.checks[3].0);
    }

    #[test]
    fn on_the_expected_bytes_the_routine_is_written_first_and_then_only_the_calls_target() {
        for image in [IMAGE, 134217728] {
            let mut g = game(image);
            let before = g.memory.clone();
            assert_eq!(Ok(()), K.apply(&mut g));
            let site = image + 3761675;
            assert_eq!(
                vec![PAGE, site + 1],
                g.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(K.code(image, PAGE), g.writes[0].1);
            assert_eq!(DogInBlind::SIZE, g.allocated);
            assert!(!g.last_writable);
            let call = g.at(site, 5);
            assert_eq!(232, call[0]);
            assert_eq!(
                PAGE,
                (site + 5).wrapping_add(u32::from_le_bytes(call[1..5].try_into().unwrap()))
            );
            for i in 0..before.len() {
                if !(3761676..3761680).contains(&i) {
                    assert_eq!(before[i], g.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing() {
        let mut g = game(IMAGE);
        for (n, (at, expected)) in K.checks.iter().enumerate() {
            for i in 0..expect(expected, IMAGE).len() {
                g.memory[*at as usize + i] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    K.apply(&mut g)
                );
                g.memory[*at as usize + i] ^= 1;
            }
        }
        assert!(g.writes.is_empty());
        assert_eq!(0, g.allocated);
    }

    #[test]
    fn an_unknown_image_a_second_start_and_failures_leave_the_call_as_it_was() {
        let mut unknown = FakeGame::new(0, vec![0; 16]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            K.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());

        let mut applied = game(IMAGE);
        assert_eq!(Ok(()), K.apply(&mut applied));
        assert_eq!(
            Err("check 1 holds other values".into()),
            K.apply(&mut applied)
        );
        assert_eq!(2, applied.writes.len());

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
            let call = g.at(IMAGE + 3761675, 5);
            assert_eq!(Err(why.to_string()), K.apply(g));
            assert_eq!(call, g.at(IMAGE + 3761675, 5));
        }
    }

    #[test]
    fn it_applies_with_or_without_the_other_fixes_of_the_same_function_in_either_order() {
        type Apply = fn(&mut FakeGame) -> Outcome;
        let neighbours: [(&[(u32, &str)], Apply); 3] = [
            (K.checks, |g| K.apply(g)),
            (DogAnswer::KNOWN.checks, |g| DogAnswer::KNOWN.apply(g)),
            (EmptyFetch::KNOWN.checks, |g| EmptyFetch::KNOWN.apply(g)),
        ];
        for order in [
            [0, 1, 2],
            [0, 2, 1],
            [1, 0, 2],
            [1, 2, 0],
            [2, 0, 1],
            [2, 1, 0],
        ] {
            let mut g = game(IMAGE);
            for (at, expected) in neighbours.iter().flat_map(|n| n.0) {
                let e = expect(expected, IMAGE);
                g.memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
            }
            for n in order {
                assert_eq!(Ok(()), (neighbours[n].1)(&mut g), "{order:?}");
            }
        }
    }

    // The routine's decisions: its real bytes run on a made-up world, with stand-ins for the game's three functions.

    const MANAGER: u32 = 1_000_000_000;
    const ENTRIES: u32 = 1_000_001_000;
    const OBJECTS: u32 = 1_000_010_000;
    const PLAYERS: u32 = 1_100_000_000;
    const PLAYER: u32 = 1_100_010_000;
    const HUNTER: u32 = 1_100_020_000;
    const DOG: u32 = 1_200_000_000;
    const CHARACTER: u32 = 1_200_010_000;
    const ITEM: u32 = 1_300_000_000;
    const STACK: u32 = 1_400_000_000;
    const RETURN: u32 = 1;

    #[derive(Clone, Copy, PartialEq)]
    enum Seat {
        OnFoot,
        ThisBlind,
        OtherBlind,
        /// The same item number as the blind that holds the dog, but another owner's.
        SameNumberOtherOwner,
    }

    /// One blind as the routine reads it.
    #[derive(Clone, Copy)]
    struct Blind {
        middle: [f32; 3],
        /// The turn around the vertical axis, in degrees.
        turn: f32,
        /// The first dog place from the middle: its side and front distance; `None` for a blind without places.
        place: Option<[f32; 2]>,
        ground_or_waterfowl: bool,
        /// The entry's reference block: missing, or with this use count.
        uses: Option<u32>,
    }

    const WATERFOWL: Blind = Blind {
        middle: [100., 20., -300.],
        turn: 0.,
        place: Some([-1.2, 1.5]),
        ground_or_waterfowl: true,
        uses: Some(1),
    };

    const GROUND: Blind = Blind {
        place: Some([0.7, -0.7]),
        ..WATERFOWL
    };

    #[derive(Clone)]
    struct Scene {
        blinds: Vec<Blind>,
        /// No list of enterables at all.
        no_list: bool,
        /// The game's own answer: the dog has a place.
        has_place: bool,
        /// The dog's offset from the last blind's middle in its own axes: side, height, front.
        dog: [f32; 3],
        seat: Seat,
        /// The dog is the player's active dog.
        own_dog: bool,
        /// The item's state, or `None` when the lookup finds no item.
        item: Option<u32>,
        /// Where the hunter is now; the dog is at height 20 plus its own.
        hunter: [f32; 3],
        in_tower: bool,
        in_vehicle: bool,
    }

    const CAUGHT: Scene = Scene {
        blinds: Vec::new(),
        no_list: false,
        has_place: false,
        dog: [-0.5, 0., 1.3],
        seat: Seat::ThisBlind,
        own_dog: true,
        item: Some(1),
        hunter: STANDS,
        in_tower: false,
        in_vehicle: false,
    };

    fn caught(blind: Blind) -> Scene {
        Scene {
            blinds: vec![blind],
            ..CAUGHT
        }
    }

    const STOOD: [f32; 3] = [110., 21., -290.];
    const STANDS: [f32; 3] = [95., 22., -310.];

    struct World {
        memory: HashMap<u32, u8>,
        /// The general registers, in the processor's order: eax, ecx, edx, ebx, esp, ebp, esi, edi.
        registers: [u32; 8],
        xmm: [u32; 8],
        zero: bool,
        carry: bool,
    }

    impl World {
        fn set(&mut self, at: u32, value: u32) {
            for (i, b) in value.to_le_bytes().iter().enumerate() {
                self.memory.insert(at + i as u32, *b);
            }
        }

        /// A read of memory nothing has written is a wrong pointer: the test fails.
        fn get(&self, at: u32) -> u32 {
            u32::from_le_bytes(std::array::from_fn(|i| {
                *self
                    .memory
                    .get(&(at + i as u32))
                    .unwrap_or_else(|| panic!("read of {} + {i}", at))
            }))
        }

        fn floats(&mut self, at: u32, values: &[f32]) {
            for (i, v) in values.iter().enumerate() {
                self.set(at + 4 * i as u32, v.to_bits());
            }
        }

        /// The routine uses the 32-bit and the xmm registers only.
        fn index(register: Register) -> usize {
            register as usize - Register::EAX as usize
        }

        fn xmm_index(register: Register) -> Option<usize> {
            (register as usize)
                .checked_sub(Register::XMM0 as usize)
                .filter(|n| *n < 8)
        }

        fn address(&self, i: &Instruction) -> u32 {
            let mut at = i.memory_displacement32();
            if i.memory_base() != Register::None {
                at = at.wrapping_add(self.registers[Self::index(i.memory_base())]);
            }
            assert_eq!(Register::None, i.memory_index());
            at
        }

        fn read(&self, i: &Instruction, operand: u32) -> u32 {
            match i.op_kind(operand) {
                OpKind::Register => {
                    let r = i.op_register(operand);
                    match Self::xmm_index(r) {
                        Some(n) => self.xmm[n],
                        None => self.registers[Self::index(r)],
                    }
                }
                OpKind::Memory => self.get(self.address(i)),
                _ => i.immediate(operand) as u32,
            }
        }

        fn write(&mut self, i: &Instruction, value: u32) {
            match i.op0_kind() {
                OpKind::Register => {
                    let r = i.op0_register();
                    match Self::xmm_index(r) {
                        Some(n) => self.xmm[n] = value,
                        None => self.registers[Self::index(r)] = value,
                    }
                }
                _ => {
                    let at = self.address(i);
                    self.set(at, value);
                }
            }
        }

        fn push(&mut self, value: u32) {
            self.registers[4] -= 4;
            self.set(self.registers[4], value);
        }

        fn pop(&mut self) -> u32 {
            let value = self.get(self.registers[4]);
            self.registers[4] += 4;
            value
        }

        /// What a called function of the game may change.
        fn clobber(&mut self) {
            self.registers[1] = 3_735_928_559;
            self.registers[2] = 3_735_928_559;
            self.xmm = [f32::NAN.to_bits(); 8];
        }
    }

    /// What the routine did.
    #[derive(Debug, PartialEq)]
    struct Run {
        answer: u32,
        /// For each call of the game's exit: the blind, and the place the dog is moved to.
        exits: Vec<(u32, [f32; 3])>,
    }

    fn run(scene: &Scene) -> Run {
        let mut w = World {
            memory: HashMap::new(),
            registers: [DOG, 0, 0, CHARACTER, STACK, 5, 6, 7],
            xmm: [0; 8],
            zero: false,
            carry: false,
        };
        // memory below the stack's top, so that pushes are reads of written memory
        w.set(STACK, RETURN);
        w.set(
            IMAGE + K.enterables,
            if scene.no_list { 0 } else { MANAGER },
        );
        w.set(IMAGE + K.players, PLAYERS);
        w.set(MANAGER + 8, ENTRIES);
        w.set(MANAGER + 12, ENTRIES + 8 * scene.blinds.len() as u32);
        let mut position = [0.; 3];
        for (n, blind) in scene.blinds.iter().enumerate() {
            let n = n as u32;
            let object = OBJECTS + 4096 * n;
            let block = object + 2048;
            w.set(ENTRIES + 8 * n, object);
            w.set(ENTRIES + 8 * n + 4, blind.uses.map_or(0, |_| block));
            w.set(block + 4, blind.uses.unwrap_or(0));
            w.set(
                object,
                IMAGE + K.blind + if blind.ground_or_waterfowl { 0 } else { 8 },
            );
            w.set(object + 72, 40 + n);
            w.set(object + 196, 500);
            let (sin, cos) = blind.turn.to_radians().sin_cos();
            let (side, front) = ([cos, 0., -sin], [sin, 0., cos]);
            w.floats(object + 120, &side);
            w.floats(object + 152, &front);
            w.floats(object + 168, &blind.middle);
            w.floats(object + 244, &STOOD);
            let places = object + 3072;
            w.set(object + 320, places);
            w.set(
                object + 324,
                places + if blind.place.is_some() { 48 } else { 0 },
            );
            let [x, z] = blind.place.unwrap_or([0., 0.]);
            w.floats(places, &[x, 0., z]);
            position = std::array::from_fn(|k| {
                blind.middle[k]
                    + side[k] * scene.dog[0]
                    + front[k] * scene.dog[2]
                    + if k == 1 { scene.dog[1] } else { 0. }
            });
        }
        w.set(PLAYERS + 88, PLAYERS + 256);
        w.set(PLAYERS + 256, PLAYER);
        w.set(PLAYER + 6848, if scene.own_dog { DOG } else { DOG + 1 });
        let this = 40 + scene.blinds.len().saturating_sub(1) as u32;
        let (seated, owner) = match scene.seat {
            Seat::OnFoot => (u32::MAX, u32::MAX),
            Seat::ThisBlind => (this, 500),
            Seat::OtherBlind => (99, 500),
            Seat::SameNumberOtherOwner => (this, 501),
        };
        w.set(PLAYER + 6792, seated);
        w.set(PLAYER + 6796, owner);
        // the other bits of the place word are set in both cases: only bit 2 is the tower
        w.set(PLAYER + 4824, if scene.in_tower { 0x3FF } else { 0x3FD });
        w.set(PLAYER + 5620, HUNTER);
        w.floats(HUNTER + 272, &scene.hunter);
        w.set(HUNTER + 864, if scene.in_vehicle { ITEM } else { 0 });
        w.set(CHARACTER + 1140, DOG);
        for k in 0..16 {
            w.set(CHARACTER + 224 + 4 * k, (k as f32).to_bits());
        }
        w.floats(CHARACTER + 272, &position);
        if let Some(state) = scene.item {
            w.set(ITEM + 436, state);
        }

        let code = K.code(IMAGE, PAGE);
        let mut exits = Vec::new();
        let mut ip = PAGE;
        for _ in 0..10_000 {
            let at = (ip - PAGE) as usize;
            let i = Decoder::with_ip(32, &code[at..], ip as u64, DecoderOptions::NONE).decode();
            ip = i.next_ip32();
            match i.mnemonic() {
                Mnemonic::Call if i.near_branch32() == IMAGE + K.has_place => {
                    assert_eq!(DOG, w.registers[0]);
                    w.clobber();
                    w.registers[0] = u32::from(scene.has_place);
                }
                Mnemonic::Call if i.near_branch32() == IMAGE + K.item => {
                    // the owner in edi, the item pushed; the caller cleans up
                    assert_eq!(500, w.registers[7]);
                    assert!(w.get(w.registers[4]) >= 40);
                    w.clobber();
                    w.registers[0] = scene.item.map_or(0, |_| ITEM);
                }
                Mnemonic::Call => {
                    assert_eq!(IMAGE + K.leave, i.near_branch32());
                    let blind = w.registers[1];
                    // the dog's matrix is the "place before it entered", with the exit place as its last row
                    for k in 0..12 {
                        assert_eq!((k as f32).to_bits(), w.get(blind + 256 + 4 * k));
                    }
                    assert_eq!(15f32.to_bits(), w.get(blind + 316));
                    exits.push((
                        blind,
                        std::array::from_fn(|k| f32::from_bits(w.get(blind + 304 + 4 * k as u32))),
                    ));
                    w.clobber();
                    w.registers[0] = 3_735_928_559;
                }
                Mnemonic::Ret => {
                    assert_eq!(RETURN, w.pop());
                    assert_eq!(
                        [CHARACTER, STACK + 4, 5, 6, 7],
                        w.registers[3..],
                        "ebx, esp, ebp, esi, edi"
                    );
                    return Run {
                        answer: w.registers[0],
                        exits,
                    };
                }
                Mnemonic::Je if w.zero => ip = i.near_branch32(),
                Mnemonic::Jne if !w.zero => ip = i.near_branch32(),
                Mnemonic::Jae if !w.carry => ip = i.near_branch32(),
                Mnemonic::Ja if !w.zero && !w.carry => ip = i.near_branch32(),
                Mnemonic::Je | Mnemonic::Jne | Mnemonic::Jae | Mnemonic::Ja => {}
                Mnemonic::Push => {
                    let v = w.read(&i, 0);
                    w.push(v);
                }
                Mnemonic::Pop => {
                    let v = w.pop();
                    w.write(&i, v);
                }
                Mnemonic::Mov | Mnemonic::Movss | Mnemonic::Movaps | Mnemonic::Movd => {
                    let v = w.read(&i, 1);
                    w.write(&i, v);
                }
                Mnemonic::Lea => {
                    let v = w.address(&i);
                    w.write(&i, v);
                }
                Mnemonic::Add => {
                    let v = w.read(&i, 0).wrapping_add(w.read(&i, 1));
                    w.write(&i, v);
                }
                Mnemonic::And | Mnemonic::Xor => {
                    let (a, b) = (w.read(&i, 0), w.read(&i, 1));
                    let v = if i.mnemonic() == Mnemonic::And {
                        a & b
                    } else {
                        a ^ b
                    };
                    (w.zero, w.carry) = (v == 0, false);
                    w.write(&i, v);
                }
                Mnemonic::Test => {
                    (w.zero, w.carry) = (w.read(&i, 0) & w.read(&i, 1) == 0, false);
                }
                Mnemonic::Cmp => {
                    let (a, b) = (w.read(&i, 0), w.read(&i, 1));
                    (w.zero, w.carry) = (a == b, a < b);
                }
                Mnemonic::Subss | Mnemonic::Mulss | Mnemonic::Addss => {
                    let (a, b) = (f32::from_bits(w.read(&i, 0)), f32::from_bits(w.read(&i, 1)));
                    let v = match i.mnemonic() {
                        Mnemonic::Subss => a - b,
                        Mnemonic::Mulss => a * b,
                        _ => a + b,
                    };
                    w.write(&i, v.to_bits());
                }
                Mnemonic::Comiss => {
                    let (a, b) = (f32::from_bits(w.read(&i, 0)), f32::from_bits(w.read(&i, 1)));
                    (w.zero, w.carry) = match a.partial_cmp(&b) {
                        Some(Ordering::Greater) => (false, false),
                        Some(Ordering::Less) => (false, true),
                        Some(Ordering::Equal) => (true, false),
                        None => (true, true),
                    };
                }
                Mnemonic::Movsd if i.has_rep_prefix() => {
                    while w.registers[1] > 0 {
                        let v = w.get(w.registers[6]);
                        w.set(w.registers[7], v);
                        w.registers[6] += 4;
                        w.registers[7] += 4;
                        w.registers[1] -= 1;
                    }
                }
                other => panic!("the model does not know {other:?}"),
            }
        }
        panic!("the routine did not return");
    }

    /// The dog is taken out once, to this place, and the game is told it has no place.
    fn taken_out(scene: &Scene, place: [f32; 3]) {
        let blind = OBJECTS + 4096 * (scene.blinds.len() as u32 - 1);
        assert_eq!(
            Run {
                answer: 0,
                exits: vec![(blind, place)]
            },
            run(scene)
        );
    }

    /// Nothing is moved, and the game gets "no place" as it does without the fix.
    fn left_alone(scene: &Scene) {
        assert_eq!(
            Run {
                answer: 0,
                exits: Vec::new()
            },
            run(scene)
        );
    }

    #[test]
    fn a_dog_inside_the_walls_is_taken_out_to_where_the_hunter_stood_before_he_sat_down() {
        for blind in [WATERFOWL, GROUND] {
            for turn in [0., 37., 90., 215.] {
                let mut s = caught(Blind { turn, ..blind });
                s.dog = [0.4, 0., -0.9];
                taken_out(&s, STOOD);
            }
        }
    }

    #[test]
    fn a_dog_inside_the_walls_is_taken_out_to_the_hunter_who_stands() {
        let mut s = caught(WATERFOWL);
        s.seat = Seat::OnFoot;
        taken_out(&s, STANDS);
    }

    #[test]
    fn a_hunter_in_another_blind_leaves_the_dog_where_it_is() {
        for seat in [Seat::OtherBlind, Seat::SameNumberOtherOwner] {
            let mut s = caught(WATERFOWL);
            s.seat = seat;
            left_alone(&s);
        }
    }

    #[test]
    fn a_hunter_in_a_tower_or_a_vehicle_leaves_the_dog_where_it_is() {
        let mut tower = caught(WATERFOWL);
        tower.seat = Seat::OnFoot;
        tower.in_tower = true;
        left_alone(&tower);
        let mut vehicle = caught(WATERFOWL);
        vehicle.seat = Seat::OnFoot;
        vehicle.in_vehicle = true;
        left_alone(&vehicle);
    }

    #[test]
    fn a_hunter_far_above_or_below_the_dog_does_not_get_it() {
        // the dog is at height 20; 25.2 is the floor of a deployable tower above it
        for (height, near) in [
            (23., true),
            (17., true),
            (23.1, false),
            (16.9, false),
            (25.2, false),
        ] {
            let mut s = caught(WATERFOWL);
            s.seat = Seat::OnFoot;
            s.hunter = [95., height, -310.];
            if near {
                taken_out(&s, s.hunter);
            } else {
                left_alone(&s);
            }
        }
    }

    #[test]
    fn the_walls_end_the_case_on_each_side() {
        // the waterfowl places are 1.2 and 1.5 m out: inside up to 1.65 m to the side and 1.95 m to front and rear
        for turn in [0., 140.] {
            for (dog, inside) in [
                ([1.6, 0., 0.], true),
                ([-1.6, 0., 0.], true),
                ([1.7, 0., 0.], false),
                ([-1.8, 0., 0.], false),
                ([0., 0., 1.9], true),
                ([0., 0., -1.9], true),
                ([0., 0., 2.0], false),
                ([0., 0., -2.3], false),
            ] {
                let mut s = caught(Blind { turn, ..WATERFOWL });
                s.dog = dog;
                if inside {
                    taken_out(&s, STOOD);
                } else {
                    left_alone(&s);
                }
            }
        }
        for (dog, inside) in [([1.1, 0., -1.1], true), ([1.2, 0., 0.], false)] {
            let mut s = caught(GROUND);
            s.dog = dog;
            if inside {
                taken_out(&s, STOOD);
            } else {
                left_alone(&s);
            }
        }
    }

    #[test]
    fn a_dog_with_a_place_is_answered_as_before_and_nothing_else_is_read() {
        let mut s = caught(WATERFOWL);
        s.has_place = true;
        s.item = None;
        assert_eq!(
            Run {
                answer: 1,
                exits: Vec::new()
            },
            run(&s)
        );
    }

    #[test]
    fn a_dog_waiting_outside_a_full_blind_is_left_alone() {
        // two hunters in a ground blind leave no place: the dog waits outside
        let mut s = caught(GROUND);
        s.dog = [1.6, 0., 0.];
        left_alone(&s);
    }

    #[test]
    fn without_a_blind_that_holds_the_dog_nothing_is_done() {
        left_alone(&Scene {
            blinds: Vec::new(),
            ..CAUGHT
        });
        let mut no_list = caught(WATERFOWL);
        no_list.no_list = true;
        left_alone(&no_list);
        for blind in [
            // a tree stand, a tripod or a shooting mat
            Blind {
                ground_or_waterfowl: false,
                ..WATERFOWL
            },
            Blind {
                place: None,
                ..WATERFOWL
            },
            Blind {
                uses: Some(0),
                ..WATERFOWL
            },
            Blind {
                uses: None,
                ..WATERFOWL
            },
        ] {
            left_alone(&caught(blind));
        }
        // packed up, or no item found
        for item in [Some(2), None] {
            let mut s = caught(WATERFOWL);
            s.item = item;
            left_alone(&s);
        }
        // far above or below the blind
        for height in [4., -4.] {
            let mut s = caught(WATERFOWL);
            s.dog = [0., height, 0.];
            left_alone(&s);
        }
    }

    #[test]
    fn a_dog_that_is_not_the_players_active_dog_is_left_alone() {
        let mut s = caught(WATERFOWL);
        s.own_dog = false;
        left_alone(&s);
    }

    #[test]
    fn the_search_goes_on_past_other_things_to_the_blind_that_holds_the_dog() {
        let other = Blind {
            ground_or_waterfowl: false,
            ..WATERFOWL
        };
        let gone = Blind {
            uses: None,
            ..WATERFOWL
        };
        let far = Blind {
            middle: [500., 20., 500.],
            ..WATERFOWL
        };
        let mut s = caught(WATERFOWL);
        s.blinds = vec![other, gone, far, WATERFOWL];
        taken_out(&s, STOOD);
    }
}
