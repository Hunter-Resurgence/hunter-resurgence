use crate::game::{Game, Outcome, check_all, d, h, rel};

/// The game opens its sound on the Windows default device at the start and never asks for another one: when a headset goes away during a hunt, the sound library tells the game that the devices changed, the game
/// ignores it, and the sound is gone until the next start. The game gives the library a routine in a page of its memory to tell it so: the routine notes the message and passes every message on to the game's own
/// answer. The game's call of the sound's update goes through a second routine, which does nothing more than that call as long as nothing is noted. Else, half a second after the last message, it asks the library
/// for the current default device before the update, on the thread and under the lock of the update, where the library allows it. The loaded sounds stay. It asks up to four times, a second apart, and
/// the last time takes the first device in the list that opens, which need not be the one it played on (a game started in surround sound can only play on a device with as many channels). Then it waits for the next message, so a PC without a device costs nothing.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
/// Windows' change of the default device sends the library no message, so a new default is followed only when a device comes or goes; a game started without any sound device stays silent until the next start.
/// A surround start can only move to as many channels (not 5.1 to 7.1), a stereo start not to a one-channel device (a Bluetooth headset's call device). Every message reopens the sound, also one about a microphone.
#[derive(Debug, Clone, Copy)]
pub struct SoundDevice {
    /// The offset of the address of the game's answer in the call that gives it to the library: the four bytes replaced.
    pub registration: u32,
    /// The offset of the game's answer to the library's messages, unchanged: the first routine ends there.
    pub answer: u32,
    /// The offset of the call of the sound's update: the six bytes replaced.
    pub site: u32,
    /// The offset of the exe's import of the sound's update.
    pub update: u32,
    /// The offsets of the exe's imports of `GetTickCount`, `GetModuleHandleA` and `GetProcAddress`.
    pub tick: u32,
    pub get_module: u32,
    pub get_proc: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl SoundDevice {
    pub const KNOWN: Self = Self {
        registration: 6692156,
        answer: 6694704,
        site: 6682089,
        update: 9808012,
        tick: 9806168,
        get_module: 9806136,
        get_proc: 9806148,
        checks: &[
            // the library gets the game's answer: the library's system, the answer, the call
            (6692153, "8B 0F 68 @6694704 51 FF 15 @9808164"),
            // the game's answer, whole: it acts on the message 2 (no memory) alone, and returns 0
            (
                6694704,
                "83 7C 24 08 02 75 17 8B 44 24 10 50 68 @11081528 68 00 01 01 00 E8 95 33 00 00 83 C4 0C 33 C0 C2 10 00",
            ),
            // the sound's update between the update lock's taking and its release, then the way out: nothing after the call uses a register it may change
            (
                6682058,
                "8B BE A8 00 00 00 57 89 7C 24 50 FF 15 @9806144 89 9C 24 00 03 00 00 8B 86 A4 00 00 00 50 FF 15 @9808012 57 FF 15 @9806160 E9 45 09 00 00",
            ),
            // the import of `GetTickCount` and its name
            (9806168, "7A 99 B4 00"),
            (11835772, "47 65 74 54 69 63 6B 43 6F 75 6E 74 00"),
            // the import of `GetModuleHandleA` and its name
            (9806136, "2A 9A B4 00"),
            (
                11835948,
                "47 65 74 4D 6F 64 75 6C 65 48 61 6E 64 6C 65 41 00",
            ),
            // the import of `GetProcAddress` and its name
            (9806148, "EA 99 B4 00"),
            (11835884, "47 65 74 50 72 6F 63 41 64 64 72 65 73 73 00"),
        ],
    };

    /// How often the default device is asked for after a message.
    /// With a default that does not fit, the sound is off 3 to 4 s at every device message, also for a player whose own device stayed. The library opens the device inside the game's update, so the whole game stands still
    /// meanwhile: mostly 11 to 40 ms, longer when openings are slow; a driver that never answers hangs the game, as without the fix.
    pub const TRIES: u8 = 4;
    /// Milliseconds from a message to the first try, and between two tries.
    pub const FIRST: u32 = 500;
    pub const AGAIN: u32 = 1000;

    /// Where the second routine and the data start in the page: the library's system, the tries left, the time of the next, the library's name and its function's. [`Self::SIZE`] is the whole.
    pub const UPDATE: u32 = 48;
    pub const SYSTEM: u32 = 176;
    pub const LEFT: u32 = 180;
    pub const DUE: u32 = 184;
    pub const DLL: u32 = 188;
    pub const NAME: u32 = 200;
    pub const SIZE: usize = 222;

    /// The two routines and their data for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let import = |offset: u32| d(image.wrapping_add(offset));
        let data = |offset: u32| d(page.wrapping_add(offset));
        let mut c = Vec::with_capacity(Self::SIZE);

        // the library's message (system, type, two values): only 0 (the devices changed) and 1 (the device is lost) are noted
        c.extend(h("837C240801 7723"));
        // the system, the tries, the time of the first
        c.extend(h("8B442404 A3"));
        c.extend(data(Self::SYSTEM));
        c.extend(h("C705"));
        c.extend(data(Self::LEFT));
        c.extend(d(Self::TRIES.into()));
        c.extend(h("FF15"));
        c.extend(import(self.tick));
        c.extend(h("05"));
        c.extend(d(Self::FIRST));
        c.extend(h("A3"));
        c.extend(data(Self::DUE));
        // the game's own answer, whatever the message
        c.extend(h("E9"));
        c.extend(rel(
            page.wrapping_add(c.len() as u32),
            4,
            image.wrapping_add(self.answer),
        ));
        c.resize(Self::UPDATE as usize, 0xCC);

        // the update: nothing noted, or not time yet: straight on to it
        c.extend(h("833D"));
        c.extend(data(Self::LEFT));
        c.extend(h("00 746E FF15"));
        c.extend(import(self.tick));
        c.extend(h("2B05"));
        c.extend(data(Self::DUE));
        c.extend(h("7860"));
        // one try less, the next a second from now
        c.extend(h("56 57 FF0D"));
        c.extend(data(Self::LEFT));
        c.extend(h("05"));
        c.extend(d(Self::AGAIN));
        c.extend(h("0105"));
        c.extend(data(Self::DUE));
        // the library's function that opens a device; none: the update
        c.extend(h("68"));
        c.extend(data(Self::DLL));
        c.extend(h("FF15"));
        c.extend(import(self.get_module));
        c.extend(h("85C0 743C 68"));
        c.extend(data(Self::NAME));
        c.extend(h("50 FF15"));
        c.extend(import(self.get_proc));
        c.extend(h("85C0 742C"));
        // device 0 is the default; opened: nothing is left to do
        c.extend(h("8BF0 33FF 57 FF35"));
        c.extend(data(Self::SYSTEM));
        c.extend(h("FFD6 85C0 7416"));
        // no device with this number (37): nothing is left to ask for; the last try goes on with the next device, up to the library's limit of 32
        c.extend(h("83F825 7416 47 83FF20 7310 833D"));
        c.extend(data(Self::LEFT));
        c.extend(h("00 74DF EB05"));
        // opened: eax is 0, no try is left
        c.extend(h("A3"));
        c.extend(data(Self::LEFT));
        c.extend(h("5F 5E"));
        // the update, which returns to the game
        c.extend(h("FF25"));
        c.extend(import(self.update));
        c.resize(Self::SYSTEM as usize, 0xCC);

        c.extend([0; 12]);
        c.extend(b"fmodex.dll\0\0");
        c.extend(b"FMOD_System_SetDriver\0");
        c
    }

    /// Checks every place, then writes the page, points the update's call at its second routine and gives the library its first; nothing is written unless every check passed.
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
        if !game.write(page, &self.code(image, page)) {
            return Err("the routines could not be written".into());
        }
        // on its own it changes nothing: no message is noted. In one write over the whole instruction: call the second routine, a nop
        let site = image.wrapping_add(self.site);
        let mut call = h("E8");
        call.extend(rel(site, 5, page.wrapping_add(Self::UPDATE)));
        call.push(0x90);
        if !game.write(site, &call) {
            return Err("the call of the sound's update could not be written".into());
        }
        if game.write(image.wrapping_add(self.registration), &d(page)) {
            Ok(())
        } else {
            Err("the address of the answer could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;
    use core::cell::RefCell;
    use iced_x86::{Decoder, DecoderOptions, Instruction, Mnemonic, OpKind, Register};

    const KNOWN: SoundDevice = SoundDevice::KNOWN;
    const IMAGE_SIZE: usize = 12_000_000;

    fn u32_at(b: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; IMAGE_SIZE];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_routines_are_the_expected_bytes_at_any_base_with_the_page_above_or_below() {
        for (image, page) in [
            (4_194_304u32, 67_108_864u32),
            (268_435_456, 1_048_576),
            (1_879_048_192, 2_130_706_432),
        ] {
            let hex = |v: u32| {
                v.to_le_bytes()
                    .iter()
                    .map(|b| format!("{b:02X}"))
                    .collect::<String>()
            };
            let (tick, module, proc, update) = (
                hex(image + 9806168),
                hex(image + 9806136),
                hex(image + 9806148),
                hex(image + 9808012),
            );
            let (system, left, due, dll, name) = (
                hex(page + 176),
                hex(page + 180),
                hex(page + 184),
                hex(page + 188),
                hex(page + 200),
            );
            // the jump at 42 ends at 47
            let answer = hex((image + 6694704).wrapping_sub(page + 47));
            let expected = format!(
                "837C240801 7723 8B442404 A3{system} C705{left}04000000 FF15{tick} 05F4010000 A3{due} E9{answer} CC \
                 833D{left}00 746E FF15{tick} 2B05{due} 7860 56 57 FF0D{left} 05E8030000 0105{due} \
                 68{dll} FF15{module} 85C0 743C 68{name} 50 FF15{proc} 85C0 742C \
                 8BF0 33FF 57 FF35{system} FFD6 85C0 7416 83F825 7416 47 83FF20 7310 833D{left}00 74DF EB05 \
                 A3{left} 5F 5E FF25{update} CCCCCC 00000000 00000000 00000000 \
                 666D6F6465782E646C6C0000 464D4F445F53797374656D5F53657444726976657200"
            );
            let code = KNOWN.code(image, page);
            assert_eq!(h(&expected), code);
            assert_eq!(SoundDevice::SIZE, code.len());
        }
    }

    #[test]
    fn the_offsets_are_where_the_checked_bytes_show_them() {
        let held = |offset: u32, len: usize| {
            let (at, bytes) = KNOWN
                .checks
                .iter()
                .map(|(at, e)| (*at, expect(e, IMAGE)))
                .find(|(at, b)| (*at..*at + b.len() as u32).contains(&offset))
                .expect("no check holds the offset");
            bytes[(offset - at) as usize..][..len].to_vec()
        };
        // the push of the answer's address
        assert_eq!(0x68, held(KNOWN.registration - 1, 1)[0]);
        assert_eq!(
            IMAGE + KNOWN.answer,
            u32_at(&held(KNOWN.registration, 4), 0)
        );
        // the call through the import of the update
        let call = held(KNOWN.site, 6);
        assert_eq!([0xFF, 0x15], call[..2]);
        assert_eq!(IMAGE + KNOWN.update, u32_at(&call, 2));
        // each import's slot holds the place of its hint and name
        for (slot, name) in [
            (KNOWN.tick, &b"GetTickCount\0"[..]),
            (KNOWN.get_module, b"GetModuleHandleA\0"),
            (KNOWN.get_proc, b"GetProcAddress\0"),
        ] {
            assert_eq!(name, held(u32_at(&held(slot, 4), 0) + 2, name.len()));
        }
    }

    #[test]
    fn on_the_expected_bytes_the_page_is_written_first_and_the_answer_last() {
        for image in [IMAGE, 134_217_728] {
            let before = game(image).memory;
            let mut game = game(image);
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            let at = |offset: u32| image + offset;
            assert_eq!(
                vec![PAGE, at(6682089), at(6692156)],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(SoundDevice::SIZE, game.allocated);
            assert_eq!(KNOWN.code(image, PAGE), game.at(PAGE, SoundDevice::SIZE));
            // call the second routine; nop
            let call = game.at(at(6682089), 6);
            assert_eq!((0xE8, 0x90), (call[0], call[5]));
            assert_eq!(PAGE + 48, at(6682094).wrapping_add(u32_at(&call, 1)));
            // the library gets the first routine
            assert_eq!(PAGE, u32_at(&game.at(at(6692156), 4), 0));
            // nothing else in the image changed
            let changed: Vec<usize> = (0..IMAGE_SIZE)
                .filter(|i| before[*i] != game.memory[*i])
                .collect();
            assert!(
                changed
                    .iter()
                    .all(|i| (6682089..6682095).contains(i) || (6692156..6692160).contains(i))
            );
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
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
    fn an_unreadable_game_no_memory_and_a_failed_write_are_reported() {
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            KNOWN.apply(&mut FakeGame::new(0, vec![]))
        );
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        assert_eq!(
            Err("no memory could be allocated in the game".to_string()),
            KNOWN.apply(&mut no_page)
        );
        assert!(no_page.writes.is_empty());
        for (allowed, why) in [
            (0, "the routines could not be written"),
            (1, "the call of the sound's update could not be written"),
            (2, "the address of the answer could not be written"),
        ] {
            let mut game = game(IMAGE);
            game.writes_allowed = allowed;
            assert_eq!(Err(why.to_string()), KNOWN.apply(&mut game));
            // the library still gets the game's own answer, so nothing is ever noted
            assert_eq!(
                IMAGE + KNOWN.answer,
                u32_at(&game.at(IMAGE + KNOWN.registration, 4), 0)
            );
        }
    }

    /// What the routines call, in place of Windows, the sound library and the game.
    #[derive(Default)]
    struct World {
        now: u32,
        no_library: bool,
        no_function: bool,
        /// The result of opening device n; past the end: 37, no such device.
        devices: Vec<i32>,
        log: Vec<String>,
    }

    /// The routines in their page, and what they keep in it between two calls.
    struct Run {
        page: RefCell<Vec<u8>>,
        world: RefCell<World>,
    }

    /// A small processor for the routines' few instructions.
    struct Cpu {
        eax: u32,
        esi: u32,
        edi: u32,
        stack: Vec<u32>,
        zero: bool,
        carry: bool,
        sign: bool,
    }

    impl Cpu {
        fn register(&mut self, r: Register) -> &mut u32 {
            match r {
                Register::EAX => &mut self.eax,
                Register::ESI => &mut self.esi,
                Register::EDI => &mut self.edi,
                _ => panic!("another register: {r:?}"),
            }
        }

        fn pop(&mut self) -> u32 {
            self.stack.pop().expect("an empty stack")
        }

        fn flags(&mut self, value: u32, carry: bool) {
            (self.zero, self.sign, self.carry) = (value == 0, value >> 31 == 1, carry);
        }
    }

    const LIBRARY: u32 = 7000;
    const FUNCTION: u32 = 7004;

    impl Run {
        fn new(devices: &[i32]) -> Self {
            Self {
                page: RefCell::new(KNOWN.code(IMAGE, PAGE)),
                world: RefCell::new(World {
                    devices: devices.to_vec(),
                    ..World::default()
                }),
            }
        }

        /// The operand `n`: a register, a number, a value in the page, or one on the stack.
        fn value(&self, cpu: &mut Cpu, i: &Instruction, n: u32) -> u32 {
            match i.op_kind(n) {
                OpKind::Register => *cpu.register(i.op_register(n)),
                OpKind::Memory if i.memory_base() == Register::ESP => {
                    cpu.stack[cpu.stack.len() - 1 - i.memory_displacement32() as usize / 4]
                }
                OpKind::Memory => {
                    assert_eq!(Register::None, i.memory_base());
                    let at = (i.memory_displacement32() - PAGE) as usize;
                    u32_at(&self.page.borrow(), at)
                }
                _ => i.immediate(n) as u32,
            }
        }

        fn store(&self, cpu: &mut Cpu, i: &Instruction, value: u32) {
            if i.op0_kind() == OpKind::Register {
                *cpu.register(i.op0_register()) = value;
            } else {
                // only the three values of the page may change, never the code or the names
                let at = i.memory_displacement32() - PAGE;
                assert!([176, 180, 184].contains(&at), "a write at {at}");
                self.page.borrow_mut()[at as usize..][..4].copy_from_slice(&d(value));
            }
        }

        fn text(&self, at: u32) -> Vec<u8> {
            let page = self.page.borrow();
            let text = &page[(at - PAGE) as usize..];
            text[..text.iter().position(|b| *b == 0).unwrap()].to_vec()
        }

        /// The call of what an address holds or is: its arguments are taken off the stack, eax is its result.
        fn call(&self, cpu: &mut Cpu, target: u32) {
            let mut w = self.world.borrow_mut();
            cpu.eax = if target == IMAGE + KNOWN.tick {
                w.now
            } else if target == IMAGE + KNOWN.get_module {
                assert_eq!(b"fmodex.dll".to_vec(), self.text(cpu.pop()));
                if w.no_library { 0 } else { LIBRARY }
            } else if target == IMAGE + KNOWN.get_proc {
                assert_eq!(LIBRARY, cpu.pop());
                assert_eq!(b"FMOD_System_SetDriver".to_vec(), self.text(cpu.pop()));
                if w.no_function { 0 } else { FUNCTION }
            } else {
                assert_eq!(FUNCTION, target);
                let (system, device) = (cpu.pop(), cpu.pop());
                w.log.push(format!("open {device} of {system}"));
                w.devices.get(device as usize).copied().unwrap_or(37) as u32
            };
        }

        /// Runs the routine at `entry` with these arguments up to its jump out of the page, which must find the stack and the registers as they were; returns where it goes.
        fn run(&self, entry: u32, arguments: &[u32]) -> u32 {
            let mut stack: Vec<u32> = arguments.iter().rev().copied().collect();
            stack.push(1234);
            let before = stack.clone();
            let mut cpu = Cpu {
                eax: 11,
                esi: 22,
                edi: 33,
                stack,
                zero: false,
                carry: false,
                sign: false,
            };
            let mut at = PAGE + entry;
            loop {
                let i = {
                    let page = self.page.borrow();
                    let rest = &page[(at - PAGE) as usize..];
                    Decoder::with_ip(32, rest, u64::from(at), DecoderOptions::NONE).decode()
                };
                at = i.next_ip32();
                let mut jump = |taken: bool| {
                    if taken {
                        at = i.near_branch32();
                    }
                };
                match i.mnemonic() {
                    Mnemonic::Ja => jump(!cpu.carry && !cpu.zero),
                    Mnemonic::Jae => jump(!cpu.carry),
                    Mnemonic::Je => jump(cpu.zero),
                    Mnemonic::Js => jump(cpu.sign),
                    Mnemonic::Jmp => {
                        let to = if i.op0_kind() == OpKind::Memory {
                            i.memory_displacement32()
                        } else {
                            i.near_branch32()
                        };
                        if !(PAGE..PAGE + SoundDevice::SYSTEM).contains(&to) {
                            assert_eq!((before, 22, 33), (cpu.stack, cpu.esi, cpu.edi));
                            return to;
                        }
                        at = to;
                    }
                    Mnemonic::Push => {
                        let value = self.value(&mut cpu, &i, 0);
                        cpu.stack.push(value);
                    }
                    Mnemonic::Pop => {
                        let value = cpu.pop();
                        self.store(&mut cpu, &i, value);
                    }
                    Mnemonic::Call => {
                        let target = if i.op0_kind() == OpKind::Memory {
                            i.memory_displacement32()
                        } else {
                            self.value(&mut cpu, &i, 0)
                        };
                        self.call(&mut cpu, target);
                    }
                    Mnemonic::Mov => {
                        let value = self.value(&mut cpu, &i, 1);
                        self.store(&mut cpu, &i, value);
                    }
                    Mnemonic::Inc | Mnemonic::Dec => {
                        let one = if i.mnemonic() == Mnemonic::Inc {
                            1
                        } else {
                            u32::MAX
                        };
                        let value = self.value(&mut cpu, &i, 0).wrapping_add(one);
                        self.store(&mut cpu, &i, value);
                        let carry = cpu.carry;
                        cpu.flags(value, carry);
                    }
                    other => {
                        let (a, b) = (self.value(&mut cpu, &i, 0), self.value(&mut cpu, &i, 1));
                        let (value, carry) = match other {
                            Mnemonic::Cmp | Mnemonic::Sub => a.overflowing_sub(b),
                            Mnemonic::Add => a.overflowing_add(b),
                            Mnemonic::Test => (a & b, false),
                            Mnemonic::Xor => (a ^ b, false),
                            _ => panic!("another instruction: {i}"),
                        };
                        if !matches!(other, Mnemonic::Cmp | Mnemonic::Test) {
                            self.store(&mut cpu, &i, value);
                        }
                        cpu.flags(value, carry);
                    }
                }
            }
        }

        fn set(&self, change: impl FnOnce(&mut World)) {
            change(&mut self.world.borrow_mut());
        }

        /// What the update at `now` does before the game's own update, which always follows with the game's argument.
        fn at(&self, now: u32) -> Vec<String> {
            self.set(|w| w.now = now);
            assert_eq!(IMAGE + KNOWN.update, self.run(SoundDevice::UPDATE, &[77]));
            core::mem::take(&mut self.world.borrow_mut().log)
        }

        /// The library's message `kind` at `now`, which the game's own answer gets too.
        fn message(&self, kind: u32, now: u32) {
            self.set(|w| w.now = now);
            assert_eq!(IMAGE + KNOWN.answer, self.run(0, &[41, kind, 2, 3]));
            assert!(self.world.borrow().log.is_empty());
        }
    }

    fn opens(devices: impl IntoIterator<Item = u32>) -> Vec<String> {
        devices
            .into_iter()
            .map(|n| format!("open {n} of 41"))
            .collect()
    }

    const NONE: [u32; 0] = [];

    #[test]
    fn half_a_second_after_a_message_about_the_devices_the_default_one_is_opened_once() {
        let run = Run::new(&[0, 0]);
        assert_eq!(opens(NONE), run.at(1_000_000));
        // the messages about other things are the game's alone
        for kind in [2, 3, 4, 5, u32::MAX] {
            run.message(kind, 1_000_000);
            assert_eq!(opens(NONE), run.at(1_010_000));
        }
        // also when the clock wraps between the message and the try, and with half its range on it
        for (kind, now) in [(0, 2_000_000u32), (1, u32::MAX - 100), (0, 2_147_483_600)] {
            run.message(kind, now);
            assert_eq!(opens(NONE), run.at(now));
            assert_eq!(opens(NONE), run.at(now.wrapping_add(499)));
            assert_eq!(opens([0]), run.at(now.wrapping_add(500)));
            assert_eq!(opens(NONE), run.at(now.wrapping_add(1500)));
            assert_eq!(opens(NONE), run.at(now.wrapping_add(60_000)));
        }
    }

    #[test]
    fn a_message_during_the_wait_starts_the_wait_again() {
        let run = Run::new(&[0]);
        run.message(0, 1000);
        run.message(0, 1400);
        assert_eq!(opens(NONE), run.at(1899));
        assert_eq!(opens([0]), run.at(1900));
        assert_eq!(opens(NONE), run.at(9000));
    }

    #[test]
    fn a_default_device_that_does_not_open_is_tried_four_times_and_the_last_time_the_others_too() {
        // 60: the device does not open
        let run = Run::new(&[60, 60, 0, 0]);
        run.message(1, 1000);
        assert_eq!(opens([0]), run.at(1500));
        assert_eq!(opens(NONE), run.at(2499));
        assert_eq!(opens([0]), run.at(2500));
        // a late update counts the second from itself
        assert_eq!(opens([0]), run.at(8000));
        assert_eq!(opens(NONE), run.at(8999));
        assert_eq!(opens([0, 1, 2]), run.at(9000));
        assert_eq!(opens(NONE), run.at(99_000));
        // the default opens at the second time: no other is asked for
        run.message(0, 100_000);
        assert_eq!(opens([0]), run.at(100_500));
        run.set(|w| w.devices = vec![0, 0]);
        assert_eq!(opens([0]), run.at(101_500));
        assert_eq!(opens(NONE), run.at(200_000));
    }

    #[test]
    fn without_a_device_that_opens_the_tries_end_and_the_next_message_starts_new_ones() {
        let run = Run::new(&[0]);
        for (devices, last) in [
            // no device at all: 0 is already past the end
            (vec![], opens([0])),
            (vec![60, 60], opens([0, 1, 2])),
            // a library that answers every number with an error is asked for its 32 devices and no more
            (vec![12; 100], opens(0..32)),
        ] {
            run.set(|w| w.devices = devices);
            run.message(0, 1000);
            for now in [1500, 2500, 3500] {
                assert_eq!(opens([0]), run.at(now));
            }
            assert_eq!(last, run.at(4500));
            assert_eq!(opens(NONE), run.at(5500));
            assert_eq!(opens(NONE), run.at(50_000));
        }
        run.set(|w| w.devices = vec![0]);
        run.message(0, 60_000);
        assert_eq!(opens([0]), run.at(60_500));
    }

    #[test]
    fn without_the_library_or_its_function_only_the_update_runs() {
        let run = Run::new(&[0]);
        for (no_library, no_function) in [(true, false), (false, true)] {
            run.set(|w| (w.no_library, w.no_function) = (no_library, no_function));
            run.message(0, 1000);
            for now in [1500, 2500, 3500, 4500, 5500] {
                assert_eq!(opens(NONE), run.at(now));
            }
        }
    }
}
