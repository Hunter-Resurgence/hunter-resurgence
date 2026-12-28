use crate::game::{Game, Outcome, check_all, d, h, rel};
use core::cell::Cell;
use core::sync::atomic::{AtomicU32, Ordering};
use std::sync::{Mutex, PoisonError};

/// The game opens its sound on the Windows default device at the start and never asks for another one: when a headset goes away during a hunt, the sound library tells the game that the devices changed, the game
/// ignores it, and the sound is gone until the next start. The game gives the library a routine in a page of its memory to tell it so: the routine notes the message and passes every message on to the game's own
/// answer. The game's call of the sound's update goes through a second routine, which does nothing more than that call as long as nothing is noted. Else it calls [`step`] before the update, on the thread and
/// under the lock of the update, where the library allows another device to be opened: half a second after the last message it asks for the current default device. The loaded sounds stay. It asks up to four times,
/// a second apart, and the last time takes any device that opens, first the one it played on if that is still there (a game started in surround sound can only play on a device with as many channels).
/// Then it waits for the next message, so a PC without a device costs nothing.
///
/// When only the default changes, both devices staying, the library sends no message. So a thread of its own ([`crate::sound`]) asks Windows once a second which device is the default (the one for sound, not the one
/// for calls) and notes another answer in the page; it never touches the library, and the fix asks Windows nothing on the game's thread (the library does, when it opens a device or lists them). The change is taken up like a message, with two differences: it waits longer, so that a message
/// about the same event still comes in time to make it one opening, and it is let go when the sound plays on that device, also when the player goes back to it during the wait. A default that does not open costs one short gap: the device the sound played on is
/// opened again at once.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
/// A game started without any sound device stays silent until the next start.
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
    /// The offset of the exe's import of `GetTickCount`.
    pub tick: u32,
    pub checks: &'static [(u32, &'static str)],
}

/// A device as Windows and the library name it; all zero: none.
pub type Id = [u32; 4];
pub const NO_ID: Id = [0; 4];

/// The library's answer for a number past its last device.
pub const NO_DEVICE: i32 = 37;

/// The default device both threads know of: the one the watching thread saw last, or the one the game's thread opened after that. The lock is held for a copy or a comparison alone.
#[derive(Debug, Default)]
pub struct Known(Mutex<Id>);

impl Known {
    pub const fn new() -> Self {
        Self(Mutex::new(NO_ID))
    }

    pub fn get(&self) -> Id {
        *self.0.lock().unwrap_or_else(PoisonError::into_inner)
    }

    pub fn set(&self, id: Id) {
        *self.0.lock().unwrap_or_else(PoisonError::into_inner) = id;
    }

    /// Takes Windows' answer; true when it is a new default. No answer is none, but the next one is new then.
    pub fn answer(&self, now: Option<Id>) -> bool {
        let now = now.unwrap_or(NO_ID);
        let mut known = self.0.lock().unwrap_or_else(PoisonError::into_inner);
        core::mem::replace(&mut *known, now) != now && now != NO_ID
    }
}

/// What the fix keeps in its page. All but `changed` belong to the thread of the update, on which the library's messages come too.
#[repr(C)]
#[derive(Debug)]
pub struct Notes {
    /// The library's system.
    pub system: Cell<u32>,
    /// The tries left; 0: nothing to do.
    pub left: Cell<u32>,
    /// The time of the next try.
    pub due: Cell<u32>,
    /// Set by the watching thread at every new default, and from the start, for the first update.
    pub changed: AtomicU32,
    /// The device the sound plays on, or played on until it could not be opened.
    pub playing: Cell<Id>,
    /// 1 once the watching thread was started.
    pub watched: Cell<u32>,
}

/// What [`Notes::step`] asks of Windows and the sound library.
pub trait Sound {
    fn now(&self) -> u32;
    /// The library's system behind what the game updates; 0: none.
    fn system(&self, events: u32) -> u32;
    /// Moves the sound to the device with this number, 0 being the default: 0 when it plays there. After any other answer but [`NO_DEVICE`] it plays nowhere.
    fn open(&self, system: u32, device: u32) -> i32;
    /// The device with this number.
    fn device(&self, system: u32, device: u32) -> Option<Id>;
    /// Starts the thread that sets `changed` when the default becomes another than `playing`.
    fn watch(&self, changed: &AtomicU32, playing: Id);
    /// The default that thread knows ([`Known`]).
    fn chosen(&self) -> Id;
    /// Tells that thread which default was opened: it may be another than the one it saw, for a moment only, and then the one it saw is a new one again.
    fn opened(&self, default: Id);
}

impl Notes {
    /// Everything the fix does before one of the sound's updates.
    pub fn step(&self, sound: &impl Sound, events: u32) {
        if self.changed.swap(0, Ordering::Acquire) != 0 {
            self.take_up(sound, events);
        }
        if self.left.get() == 0 || (sound.now().wrapping_sub(self.due.get()) as i32) < 0 {
            return;
        }
        self.left.set(self.left.get() - 1);
        self.due.set(sound.now().wrapping_add(SoundDevice::AGAIN));
        if self.open(sound) {
            self.left.set(0);
        } else if self.left.get() == 0 {
            self.playing.set(NO_ID);
        }
    }

    /// The first update: learns what the sound plays on and starts the watch. Later: a new default.
    fn take_up(&self, sound: &impl Sound, events: u32) {
        if self.system.get() == 0 {
            self.system.set(sound.system(events));
        }
        let system = self.system.get();
        if system == 0 {
            return;
        }
        if self.watched.replace(1) == 0 {
            self.playing
                .set(sound.device(system, 0).unwrap_or_default());
            sound.watch(&self.changed, self.playing.get());
            return;
        }
        let chosen = sound.chosen();
        let untried = u32::from(SoundDevice::TRIES) + 1;
        if chosen == NO_ID {
            // gone again: the next one is noted anew
        } else if chosen == self.playing.get() && [0, untried].contains(&self.left.get()) {
            // the sound never left it
            self.left.set(0);
        } else if self.left.get() > 0 {
            // one opening for this and what is noted already, not before the new default has settled
            let settled = sound.now().wrapping_add(SoundDevice::FIRST);
            if settled.wrapping_sub(self.due.get()) as i32 > 0 {
                self.due.set(settled);
            }
        } else {
            self.left.set(untried);
            self.due
                .set(sound.now().wrapping_add(SoundDevice::DEFAULT_CHANGED));
        }
    }

    /// One try: the default, then the device the sound played on. True when there is nothing left to ask for: the default plays, or the other one does at the last try or at the first for a new default, which is
    /// one try more than a message gets. The last try goes on with every other device, up to the library's limit of 32.
    fn open(&self, sound: &impl Sound) -> bool {
        let system = self.system.get();
        let opens = |device: u32| {
            let result = sound.open(system, device);
            if result == 0 {
                self.playing
                    .set(sound.device(system, device).unwrap_or_default());
            }
            result
        };
        match opens(0) {
            0 => {
                // not after a fall back: a default that does not open would be a new one for ever
                if self.playing.get() != NO_ID {
                    sound.opened(self.playing.get());
                }
                return true;
            }
            NO_DEVICE => return false,
            _ => {}
        }
        let last = self.left.get() == 0;
        let first_for_a_default = self.left.get() == u32::from(SoundDevice::TRIES);
        // the device it played on, if it is still there: the sound goes on, also while the default is asked for again
        let played = self.playing.get();
        if played != NO_ID
            && let Some(device) = (1..Self::DEVICES)
                .map_while(|n| Some((n, sound.device(system, n)?)))
                .find_map(|(n, id)| (id == played).then_some(n))
            && opens(device) == 0
        {
            return last || first_for_a_default;
        }
        last && (1..Self::DEVICES)
            .map(opens)
            .take_while(|result| *result != NO_DEVICE)
            .any(|result| result == 0)
    }

    const DEVICES: u32 = 32;
}

/// What the second routine calls: [`Notes::step`] with the real Windows and library.
///
/// # Safety
/// `notes` is the page's, which is never freed; only the thread of the sound's update calls it. The page keeps this function's address: `hr_core.dll` stays loaded until the game ends.
#[cfg_attr(not(windows), allow(unused_variables))]
pub unsafe extern "system" fn step(notes: *const Notes, events: u32) {
    #[cfg(windows)]
    // SAFETY: the contract above.
    unsafe { &*notes }.step(&crate::sound::Real, events);
}

impl SoundDevice {
    pub const KNOWN: Self = Self {
        registration: 6692156,
        answer: 6694704,
        site: 6682089,
        update: 9808012,
        tick: 9806168,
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
        ],
    };

    /// How often the default device is asked for after a message.
    /// With a default that does not fit and the old device gone, the sound is off 3 to 4 s, until the last try finds another device. The library opens the device inside the game's update, so the whole game stands still
    /// meanwhile: mostly 11 to 40 ms, longer when openings are slow; a driver that never answers hangs the game, as without the fix.
    pub const TRIES: u8 = 4;
    /// Milliseconds from a message to the first try, and between two tries.
    pub const FIRST: u32 = 500;
    pub const AGAIN: u32 = 1000;
    /// Milliseconds from a new default to the first try: the library counts the devices once a second, so its message about a device that came or went with the change is there before.
    pub const DEFAULT_CHANGED: u32 = 1500;

    /// Where the second routine and the [`Notes`] start in the page. [`Self::SIZE`] is the whole.
    pub const UPDATE: u32 = 48;
    pub const NOTES: u32 = 96;
    pub const SYSTEM: u32 = Self::NOTES + core::mem::offset_of!(Notes, system) as u32;
    pub const LEFT: u32 = Self::NOTES + core::mem::offset_of!(Notes, left) as u32;
    pub const DUE: u32 = Self::NOTES + core::mem::offset_of!(Notes, due) as u32;
    pub const CHANGED: u32 = Self::NOTES + core::mem::offset_of!(Notes, changed) as u32;
    pub const SIZE: usize = Self::NOTES as usize + size_of::<Notes>();

    /// The two routines and their data for an image loaded at `image`, written at `page`; `step` is the address of [`step`].
    pub fn code(&self, image: u32, page: u32, step: u32) -> Vec<u8> {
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

        // the update: no try left and no new default: straight on to it
        c.extend(h("833D"));
        c.extend(data(Self::LEFT));
        c.extend(h("00 7509 833D"));
        c.extend(data(Self::CHANGED));
        c.extend(h("00 740E"));
        // step(the notes, what the game updates)
        c.extend(h("FF742404 68"));
        c.extend(data(Self::NOTES));
        c.extend(h("E8"));
        c.extend(rel(page.wrapping_add(c.len() as u32), 4, step));
        // the update, which returns to the game
        c.extend(h("FF25"));
        c.extend(import(self.update));
        c.resize(Self::NOTES as usize, 0xCC);

        c.resize(Self::SIZE, 0);
        c[Self::CHANGED as usize] = 1;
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
        if !game.write(
            page,
            &self.code(image, page, step as *const () as usize as u32),
        ) {
            return Err("the routines could not be written".into());
        }
        // on its own it changes only what a new default does: no message is noted. In one write over the whole instruction: call the second routine, a nop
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
    /// Where the tests' routines find `step`.
    const STEP: u32 = 7000;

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
            let (tick, update) = (hex(image + 9806168), hex(image + 9808012));
            let (system, left, due, changed) = (
                hex(page + 96),
                hex(page + 100),
                hex(page + 104),
                hex(page + 108),
            );
            // the call at 75 ends at 80
            let step = hex(STEP.wrapping_sub(page + 80));
            // the jump at 42 ends at 47
            let answer = hex((image + 6694704).wrapping_sub(page + 47));
            let expected = format!(
                "837C240801 7723 8B442404 A3{system} C705{left}04000000 FF15{tick} 05F4010000 A3{due} E9{answer} CC \
                 833D{left}00 7509 833D{changed}00 740E FF742404 68{system} E8{step} FF25{update} {} \
                 00000000 00000000 00000000 01000000 {}",
                "CC".repeat(10),
                "00".repeat(20)
            );
            let code = KNOWN.code(image, page, STEP);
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
        // the import's slot holds the place of its hint and name
        let name = b"GetTickCount\0";
        assert_eq!(
            name[..],
            held(u32_at(&held(KNOWN.tick, 4), 0) + 2, name.len())
        );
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
            assert_eq!(
                KNOWN.code(image, PAGE, step as *const () as usize as u32),
                game.at(PAGE, SoundDevice::SIZE)
            );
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
        /// The result of opening device n; past the end: 37, no such device.
        devices: Vec<i32>,
        /// The devices' ids; past the end: the library does not know it.
        ids: Vec<u32>,
        /// What the watching thread and the fix share.
        known: Known,
        /// What it was started with.
        watched: Vec<Id>,
        log: Vec<String>,
    }

    impl Sound for RefCell<World> {
        fn now(&self) -> u32 {
            self.borrow().now
        }

        fn system(&self, events: u32) -> u32 {
            assert_eq!(77, events);
            if self.borrow().no_library { 0 } else { 41 }
        }

        fn open(&self, system: u32, device: u32) -> i32 {
            let mut w = self.borrow_mut();
            if w.no_library {
                return NO_DEVICE;
            }
            w.log.push(format!("open {device} of {system}"));
            w.devices.get(device as usize).copied().unwrap_or(NO_DEVICE)
        }

        fn device(&self, system: u32, device: u32) -> Option<Id> {
            assert_eq!(41, system);
            self.borrow().ids.get(device as usize).map(|n| id(*n))
        }

        fn watch(&self, _: &AtomicU32, playing: Id) {
            self.borrow().known.set(playing);
            self.borrow_mut().watched.push(playing);
        }

        fn chosen(&self) -> Id {
            self.borrow().known.get()
        }

        fn opened(&self, default: Id) {
            self.borrow().known.set(default);
        }
    }

    fn id(n: u32) -> Id {
        [n, 0, 0, 0]
    }

    /// The routines in their page, and what they keep in it between two calls.
    struct Run {
        page: RefCell<Vec<u8>>,
        world: RefCell<World>,
    }

    /// A small processor for the routines' few instructions.
    struct Cpu {
        eax: u32,
        stack: Vec<u32>,
        zero: bool,
        carry: bool,
    }

    impl Run {
        fn new(devices: &[i32]) -> Self {
            Self {
                page: RefCell::new(KNOWN.code(IMAGE, PAGE, STEP)),
                world: RefCell::new(World {
                    devices: devices.to_vec(),
                    ..World::default()
                }),
            }
        }

        /// The operand `n`: eax, a number, a value in the page, or one on the stack.
        fn value(&self, cpu: &Cpu, i: &Instruction, n: u32) -> u32 {
            match i.op_kind(n) {
                OpKind::Register => {
                    assert_eq!(Register::EAX, i.op_register(n));
                    cpu.eax
                }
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
                assert_eq!(Register::EAX, i.op0_register());
                cpu.eax = value;
            } else {
                // only these three values of the page may change, never the code
                let at = i.memory_displacement32() - PAGE;
                assert!([96, 100, 104].contains(&at), "a write at {at}");
                self.page.borrow_mut()[at as usize..][..4].copy_from_slice(&d(value));
            }
        }

        /// `step` with the notes of the page, which it may change.
        fn step(&self, events: u32) {
            let mut page = self.page.borrow_mut();
            let at = page[SoundDevice::NOTES as usize..]
                .as_mut_ptr()
                .cast::<Notes>();
            // SAFETY: the page ends with the notes, plain numbers.
            unsafe {
                let notes = at.read_unaligned();
                notes.step(&self.world, events);
                at.write_unaligned(notes);
            }
        }

        /// Runs the routine at `entry` with these arguments up to its jump out of the page, which must find the stack as it was; returns where it goes.
        fn run(&self, entry: u32, arguments: &[u32]) -> u32 {
            let mut stack: Vec<u32> = arguments.iter().rev().copied().collect();
            stack.push(1234);
            let before = stack.clone();
            let mut cpu = Cpu {
                eax: 11,
                stack,
                zero: false,
                carry: false,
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
                    Mnemonic::Je => jump(cpu.zero),
                    Mnemonic::Jne => jump(!cpu.zero),
                    Mnemonic::Jmp => {
                        assert_eq!(before, cpu.stack);
                        return if i.op0_kind() == OpKind::Memory {
                            i.memory_displacement32()
                        } else {
                            i.near_branch32()
                        };
                    }
                    Mnemonic::Push => {
                        let value = self.value(&cpu, &i, 0);
                        cpu.stack.push(value);
                    }
                    Mnemonic::Call if i.op0_kind() == OpKind::Memory => {
                        assert_eq!(IMAGE + KNOWN.tick, i.memory_displacement32());
                        cpu.eax = self.world.now();
                    }
                    Mnemonic::Call => {
                        assert_eq!(STEP, i.near_branch32());
                        assert_eq!(Some(PAGE + SoundDevice::NOTES), cpu.stack.pop());
                        self.step(cpu.stack.pop().expect("an empty stack"));
                    }
                    Mnemonic::Mov => {
                        let value = self.value(&cpu, &i, 1);
                        self.store(&mut cpu, &i, value);
                    }
                    Mnemonic::Add => {
                        let value = self
                            .value(&cpu, &i, 0)
                            .wrapping_add(self.value(&cpu, &i, 1));
                        self.store(&mut cpu, &i, value);
                    }
                    Mnemonic::Cmp => {
                        let (a, b) = (self.value(&cpu, &i, 0), self.value(&cpu, &i, 1));
                        (cpu.zero, cpu.carry) = (a == b, a < b);
                    }
                    _ => panic!("another instruction: {i}"),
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

        /// The devices in the library's order, the default first; all of them open.
        fn devices(&self, ids: &[u32]) {
            self.set(|w| {
                w.devices = vec![0; ids.len()];
                w.ids = ids.to_vec();
            });
        }

        /// The watching thread asks Windows, whose default is this one; 0: it names none.
        fn chosen(&self, default: u32) {
            let answer = (default != 0).then(|| id(default));
            if self.world.borrow().known.answer(answer) {
                self.page.borrow_mut()[SoundDevice::CHANGED as usize] = 1;
            }
        }

        /// The device the fix holds for the one the sound plays on.
        fn playing(&self) -> u32 {
            u32_at(
                &self.page.borrow(),
                SoundDevice::NOTES as usize + core::mem::offset_of!(Notes, playing),
            )
        }
    }

    /// A game that plays on device 1, the default, with 2 there too.
    fn started() -> Run {
        let run = Run::new(&[]);
        run.devices(&[1, 2]);
        assert_eq!(opens(NONE), run.at(0));
        assert_eq!(vec![id(1)], run.world.borrow().watched);
        run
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
        run.set(|w| w.no_library = true);
        assert_eq!(opens(NONE), run.at(0));
        assert!(run.world.borrow().watched.is_empty());
        run.message(0, 1000);
        for now in [1500, 2500, 3500, 4500, 5500] {
            assert_eq!(opens(NONE), run.at(now));
        }
    }

    #[test]
    fn a_new_default_alone_is_opened_once_and_the_first_one_again_when_it_is_chosen_again() {
        let run = started();
        for (new, old, now) in [(2, 1, 10_000u32), (1, 2, u32::MAX - 700)] {
            run.devices(&[new, old]);
            run.chosen(new);
            assert_eq!(opens(NONE), run.at(now));
            assert_eq!(opens(NONE), run.at(now.wrapping_add(1499)));
            assert_eq!(opens([0]), run.at(now.wrapping_add(1500)));
            assert_eq!(new, run.playing());
            assert_eq!(opens(NONE), run.at(now.wrapping_add(60_000)));
        }
        // the watch was started once
        assert_eq!(1, run.world.borrow().watched.len());
    }

    #[test]
    fn a_lost_device_and_the_new_default_are_one_opening_in_any_order() {
        // the time of the message, of the new default, of the opening
        for (message, chosen, opened) in [
            (10_000, 10_000, 10_500),
            (10_000, 10_300, 10_800),
            (10_300, 10_000, 10_800),
            // the library counts the devices late
            (11_200, 10_000, 11_700),
            // the watching thread asks late: the sound is there already
            (10_000, 11_000, 10_500),
        ] {
            let run = started();
            run.devices(&[2]);
            let mut all = vec![];
            for now in (10_000..20_000).step_by(100) {
                if now == message {
                    run.message(0, now);
                }
                if now == chosen {
                    run.chosen(2);
                }
                all.extend(run.at(now).into_iter().map(|o| (now, o)));
            }
            assert_eq!(vec![(opened, "open 0 of 41".to_string())], all);
        }
    }

    #[test]
    fn several_new_defaults_in_a_row_end_on_the_last() {
        let run = started();
        for (n, now) in (0..8).zip((10_000..).step_by(400)) {
            run.chosen(2 + n % 2);
            run.at(now);
        }
        run.devices(&[3, 1, 2]);
        for now in (12_801..20_000).step_by(100) {
            run.at(now);
        }
        assert_eq!(3, run.playing());
        // one that comes right after the opening is opened too
        run.devices(&[1, 2, 3]);
        run.chosen(1);
        assert_eq!(opens(NONE), run.at(20_000));
        assert_eq!(opens([0]), run.at(21_500));
        assert_eq!(1, run.playing());
    }

    #[test]
    fn a_new_default_that_does_not_open_leaves_the_sound_on_the_old_device_at_once() {
        let run = started();
        run.devices(&[3, 2, 1]);
        run.set(|w| w.devices[0] = 60);
        run.chosen(3);
        run.at(10_000);
        // 2 would open too, but the sound played on 1
        assert_eq!(opens([0, 2]), run.at(11_500));
        assert_eq!(1, run.playing());
        assert_eq!(opens(NONE), run.at(60_000));
        // neither opens: as after a message, in the end any other
        run.set(|w| w.devices = vec![60, 0, 60]);
        run.chosen(1);
        assert_eq!(opens(NONE), run.at(65_000));
        run.chosen(3);
        run.at(70_000);
        for now in [71_500, 72_500, 73_500, 74_500] {
            assert_eq!(opens([0, 2]), run.at(now));
        }
        assert_eq!(opens([0, 2, 1]), run.at(75_500));
        assert_eq!(2, run.playing());
        assert_eq!(opens(NONE), run.at(90_000));
    }

    #[test]
    fn after_a_message_the_old_device_plays_on_while_the_default_is_asked_for_again() {
        let run = started();
        run.devices(&[3, 1]);
        run.set(|w| w.devices[0] = 60);
        run.message(0, 10_000);
        assert_eq!(opens([0, 1]), run.at(10_500));
        assert_eq!(opens([0, 1]), run.at(11_500));
        run.set(|w| w.devices[0] = 0);
        assert_eq!(opens([0]), run.at(12_500));
        assert_eq!(3, run.playing());
        assert_eq!(opens(NONE), run.at(60_000));
    }

    #[test]
    fn a_device_that_was_lost_is_opened_again_when_it_is_the_default_again() {
        let run = started();
        run.devices(&[]);
        run.chosen(0);
        run.message(1, 10_000);
        for now in [10_500, 11_500, 12_500, 13_500] {
            assert_eq!(opens([0]), run.at(now));
        }
        run.devices(&[1]);
        run.chosen(1);
        assert_eq!(opens(NONE), run.at(20_000));
        assert_eq!(opens([0]), run.at(21_500));
        assert_eq!(1, run.playing());
    }

    /// The defaults of Windows over time as (from when, which), asked for once a second by the thread, with 30 updates a second. Returns the times of the openings.
    fn defaults(run: &Run, others: &[u32], over_time: &[(u32, u32)], asked_at: u32) -> Vec<u32> {
        let mut openings = vec![];
        for now in (10_000..30_000).step_by(33) {
            let default = over_time.iter().rfind(|d| d.0 <= now).map_or(1, |d| d.1);
            let mut ids = vec![default];
            ids.extend(others.iter().copied().filter(|n| *n != default));
            run.devices(&ids);
            if now % 1000 / 33 == asked_at / 33 {
                run.chosen(default);
            }
            openings.extend(run.at(now).iter().map(|_| now));
        }
        openings
    }

    #[test]
    fn a_default_that_is_another_for_a_moment_while_it_is_opened_ends_on_the_last() {
        // 2, then for less than a second 3 or 1 again, then 2: wherever the moment falls, and whenever the thread asks
        for moment in [3, 1] {
            let mut fell_into_the_opening = 0;
            for asked_at in (0..1000).step_by(90) {
                for from in (10_100..14_000).step_by(70) {
                    let run = started();
                    let over_time = [(10_050, 2), (from, moment), (from + 600, 2)];
                    let openings = defaults(&run, &[1, 2, 3], &over_time, asked_at);
                    assert_eq!(
                        2,
                        run.playing(),
                        "{moment} from {from}, asked at {asked_at}"
                    );
                    fell_into_the_opening +=
                        u32::from((from..from + 600).contains(&openings[0]) && openings.len() > 1);
                }
            }
            assert!(fell_into_the_opening > 0);
        }
    }

    #[test]
    fn going_back_to_the_device_it_plays_on_during_the_wait_opens_nothing() {
        let run = started();
        run.chosen(2);
        assert_eq!(opens(NONE), run.at(10_000));
        run.chosen(1);
        for now in (11_000..20_000).step_by(100) {
            assert_eq!(opens(NONE), run.at(now));
        }
        // with a message in between the sound may be gone: it is opened
        run.chosen(2);
        assert_eq!(opens(NONE), run.at(20_000));
        run.message(0, 20_500);
        run.chosen(1);
        assert_eq!(opens(NONE), run.at(20_600));
        assert_eq!(opens([0]), run.at(21_100));
    }

    #[test]
    fn a_default_that_does_not_open_is_not_a_new_one_again_and_again() {
        let run = started();
        run.devices(&[3, 1]);
        run.set(|w| w.devices[0] = 60);
        let mut all = vec![];
        for now in (10_000..60_000).step_by(100) {
            if now % 1000 == 0 {
                run.chosen(3);
            }
            all.extend(run.at(now));
        }
        assert_eq!(opens([0, 1]), all);
    }
}
