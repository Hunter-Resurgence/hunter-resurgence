use crate::game::{Game, Outcome, check_all, d, h, rel};

/// In a multiplayer game a guest whose pings are not answered for a moment gets the "lost connection to the host" page. The game tells the page who is missing as it starts loading the page, so the message
/// is lost: the new page has nobody in its list, starts no countdown and never asks the game to go on, and it stays until the player quits, although the connection came back and the game behind it never
/// stopped. This patch has the game resume by itself: when the host's answers return while the page is open, the guest notes the number of the page it has, and each frame it calls the page's own "resume" once
/// when all hold: the state is still the lost connection one, no main server was reported lost since the state was entered, the page noted is still the current one and has finished loading, no connection
/// is on the dropped list, and the host is a known player who is not being removed. Only the host's own return counts: the host also relays the return of every other guest.
///
/// The main server's loss shows the same page and must wait for the server, so it has a mark of its own. The mark is cleared by the step the state runs when it is entered and set where the loss is
/// reported to the page. The enter step runs inside the set-state call (that call ends by jumping to it), and the handler of the server's loss sets the state first and reports the loss after the call
/// returns, so the mark is set after the step cleared it. A ping lost while the page is open sets the state that is already set, which returns at once: no enter step runs, so the mark stays until the
/// state has been left and entered again.
///
/// The number is the current page's when it is read: the enter step starts the page's load through its event inside the same call, so the load has started before any answer can be handled, also when the
/// state was already on. A later page has a later number, which the mark cannot fit.
///
/// Four places are pointed at routines in one page of their own; the page is written first, then the places in an order in which a part applied closes nothing. Every value is checked before anything is
/// written; on any other value nothing is written.
///
/// The guest needs a host with the late answer patch (`late_pong`): an older one may have removed him while somebody else was loading, and he then resumes a hunt that no longer has him, plays on unseen, and a caller he switches
/// closes the games of players without `caller_sender`. Host and guest each count their own 20 s, so after a break of about that length this can happen with both patched (inferred from the code, not seen).
#[derive(Debug, Clone, Copy)]
pub struct LostPage {
    /// The offset of the set-state call's jump to the lost connection state's enter step.
    pub enter_jump: u32,
    /// The offset of that enter step.
    pub enter: u32,
    /// The offset of the call of the state's "main server lost" step.
    pub lost_call: u32,
    /// The offset of the "connection lost" step.
    pub lost: u32,
    /// The offset of the call of the state's "connection regained" step, the connection's number in ecx.
    pub regain_call: u32,
    /// The offset of the "connection regained" step.
    pub regained: u32,
    /// The offset of the state's call of the page's update, the page's handler in edi.
    pub update_call: u32,
    /// The offset of that update.
    pub update: u32,
    /// The offset of the page's "resume the game".
    pub resume: u32,
    /// The offset of the player lookup: the character manager in edx, the number in edi, a pointer to the entry in eax.
    pub lookup: u32,
    /// The offset of the game's state.
    pub state: u32,
    /// The offset of the pointer to the page's handler.
    pub handler: u32,
    /// The offset of the pointer to the network game, whose network manager is 32 bytes in.
    pub network: u32,
    /// The offset of the pointer to the character manager.
    pub characters: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl LostPage {
    pub const KNOWN: Self = Self {
        enter_jump: 1396115,
        enter: 1410848,
        lost_call: 1325930,
        lost: 1411136,
        regain_call: 1347981,
        regained: 1411936,
        update_call: 1412541,
        update: 1467232,
        resume: 383280,
        lookup: 3358464,
        state: 14208492,
        handler: 16310280,
        network: 16310268,
        characters: 16311816,
        checks: &[
            // setting the state: the same state returns at once
            (1395792, "A1 @14208492 56 3B C7 0F 84 47 01 00 00"),
            // a new state is written, then the step of the state entered is taken from a table and jumped to, inside the call
            (
                1395979,
                "A1 @14208492 C7 86 @13524984 FF FF FF FF A3 @14208496 89 3D @14208492 E8 E6 01 00 00 A1 @14208492 48 83 F8 09 77 70 FF 24 85 @1396176",
            ),
            // the table's entry of the lost connection state, and that entry's jump to the enter step
            (1396208, "@1396114"),
            (1396114, "5E E9 88 39 00 00"),
            // the server's loss: the state is set, then the "main server lost" step is called
            (
                1325895,
                "E8 A4 34 EC FF 8B 90 94 00 00 00 BF 09 00 00 00 89 15 @14208516 E8 EE 10 01 00 8B 4D 04 68 B4 00 00 00 E8 D1 4C 01 00 83 C4 04 B0 01 E9 75 11 00 00",
            ),
            // the answers' return on a guest: the number in ecx, the call of the "regained" step
            (
                1347968,
                "80 3D @12833191 00 75 09 8B 4C 24 04 E8 CE F9 00 00 C2 04 00",
            ),
            // the "regained" step: it takes the number from ecx; the character manager and the lookup
            (
                1411936,
                "55 8B EC 83 E4 F8 6A FF 68 @8886672 64 A1 00 00 00 00 50 83 EC 30 A1 @12825424 33 C4 89 44 24 28 53 56 57 A1 @12825424 33 C4 50 8D 44 24 40 64 A3 00 00 00 00 BB 01 00 00 00 8B F9 84 1D @16316632 75 18 09 1D @16316632 E8 3F 18 F0 FF 68 @9705552 E8 13 17 6B 00 83 C4 04 80 3D @16315424 00 74 0F 57 68 @10836136 FF 15 @9807732 83 C4 08 8B 15 @16311816 E8 1F B3 1D 00",
            ),
            // the network game's manager and the host's number in it, as the state itself compares it
            (
                1411308,
                "A1 @16310268 8B 48 20 33 DB 38 1D @12833191 0F 95 C3 33 D2 3B B9 B8 01 00 00 0F 94 C2",
            ),
            // the state's update: the site is its last call
            (
                1412336,
                "51 A1 @16311888 80 78 08 00 56 57 74 0A F3 0F 10 05 @10402744 EB 05 F3 0F 10 40 18 51 8B 0D @16310264 F3 0F 11 44 24 0C F3 0F 11 04 24 E8 8C 2C 04 00 A1 @16311860 85 C0 75 0D 68 @10762532 E8 69 6E 33 00 83 C4 04 F3 0F 10 44 24 08 51 F3 0F 11 04 24 50 E8 F4 EC 02 00 E8 CF 96 55 00 50 E8 79 9E 55 00 A1 @16310268 85 C0 75 0D 68 @10762532 E8 36 6E 33 00 83 C4 04 8B 70 20 8B 06 F3 0F 10 44 24 08 8B 10 6A 00 51 8B CE F3 0F 11 04 24 FF D2 83 3D @14208492 09 75 33 F3 0F 10 44 24 08 51 8D BE E0 03 00 00 F3 0F 11 04 24 E8 4A 8F FC FF 8B 3D @16310280 85 FF 75 0D 68 @10762584 E8 E6 6D 33 00 83 C4 04 E8 9E D5 00 00 5F 5E 59 C3",
            ),
            // a page load begins: the load number counts up (never zero) and "loading" is set
            (
                1477328,
                "B8 01 00 00 00 01 86 A0 00 00 00 75 06 89 86 A0 00 00 00 8B 8E A0 00 00 00 89 8E A4 00 00 00 C6 86 A8 00 00 00 00 88 86 9E 00 00 00",
            ),
            // and ends: "loading" is cleared (bl is zeroed at the start)
            (
                1477955,
                "33 DB 8B F1 B8 @10760200 38 9C 24 90 00 00 00 75 05 B8 @10760192 50 68 @10848024 E8 0B A1 47 00 83 C4 08 88 9E 9E 00 00 00",
            ),
            // a player being removed from the hunt is flagged
            (
                3361873,
                "8B 4D 58 8B 1D @16311812 8B 14 0F C6 82 68 1A 00 00 01",
            ),
            // the lookup of a player by his number: an unknown one gives a pointer to an empty entry, whose first word is null
            (
                3358464,
                "8B 42 5C 2B 42 58 55 C1 F8 03 33 C9 56 85 C0 74 17 8B 72 58 8B D6 8B 2A 39 BD 00 1A 00 00 74 41 41 83 C2 08 3B C8 72 EE F6 05 @16316444 01 75 28 83 0D @16316444 01 68 @9758912 C7 05 @16316436 00 00 00 00 C7 05 @16316440 00 00 00 00 E8 78 63 4D 00 83 C4 04 5E B8 @16316436 5D C3 8D 04 CE 5E 5D C3",
            ),
            // the dropped list, where the manager keeps it
            (
                6183376,
                "8B 87 5C 02 00 00 2B 87 58 02 00 00 56 C1 F8 02 33 F6 85 C0 74 51 8B 8F 58 02 00 00 8D 64 24 00 39 11 74 0A 46 83 C1 04 3B F0 72 F4 5E C3 52 68 @11053392 E8 67 D4 FF FF 8B 87 58 02 00 00 8B 97 5C 02 00 00 8D 04 B0 8D 48 04 2B D1 C1 FA 02 03 D2 03 D2 52 51 50 FF 15 @9806748 83 C4 14 83 87 5C 02 00 00 FC 5E C3",
            ),
            // the page's "resume the game": no arguments, it keeps the registers a function must
            (
                383280,
                "6A FF 68 @8948176 64 A1 00 00 00 00 50 83 EC 3C A1 @12825424 33 C4 89 44 24 38 53 55 56 57 A1 @12825424 33 C4 50 8D 44 24 50 64 A3 00 00 00 00 A1 @14208492 83 F8 09 74 09 83 F8 08 0F 85 FB 00 00 00 83 3D @14208516 05 0F 85 C8 00 00 00 BF 04 00 00 00 E8 C4 72 0F 00 33 DB 53 BF 0F 00 00 00 68 @10760211 8D 4C 24 1C 89 7C 24 30 89 5C 24 2C 88 5C 24 1C E8 22 9B FA FF 89 5C 24 58 57 68 @10784160 8D 4C 24 38 89 7C 24 4C 89 5C 24 48 88 5C 24 38 E8 03 9B FA FF 53 8D 44 24 18 50 8D 4C 24 38 51 C6 44 24 64 01 E8 3E 28 64 00 8B 2D @9806144 83 C4 0C 83 7C 24 44 10 72 24 8B 74 24 30 3B F3 74 1C 8B 3D @13524672 57 FF D5 8B C6 E8 26 10 64 00 57 FF 15 @9806160 BF 0F 00 00 00 83 7C 24 28 10 89 7C 24 44 89 5C 24 40 88 5C 24 30 72 47 8B 74 24 14 3B F3 74 3F 8B 3D @13524672 57 FF D5 8B C6 E8 EF 0F 64 00 57 FF 15 @9806160 EB 26 A1 @14208496 BF 03 00 00 00 83 F8 02 74 05 83 F8 07 75 02 8B F8 8B C7 E8 29 71 0F 00 84 C0 74 05 E8 E0 71 0F 00 8B 4C 24 50 64 89 0D 00 00 00 00 59 5F 5E 5D 5B 8B 4C 24 38 33 CC E8 CE C3 7A 00 83 C4 48 C3",
            ),
        ],
    };

    /// The offsets in the page: the mark (a load number) at 0, the lost server at 4, then the routines.
    pub const ENTER: u32 = 8;
    pub const SERVER: u32 = 23;
    pub const REGAIN: u32 = 38;
    pub const FRAME: u32 = 91;
    /// The size of the page.
    pub const SIZE: usize = 218;

    /// The page's bytes for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let at = |offset: u32| d(image.wrapping_add(offset));
        let mark = d(page);
        let lost_server = d(page.wrapping_add(4));
        // a call (E8) or jump (E9) from the end of what is written so far to an offset of the image
        let branch = |c: &mut Vec<u8>, opcode: u8, to: u32| {
            let from = page.wrapping_add(c.len() as u32);
            c.push(opcode);
            c.extend(rel(from, 5, image.wrapping_add(to)));
        };
        // a short jump (74 equal, 75 not equal) to a routine's end, filled in by `end`
        let leave = |c: &mut Vec<u8>, open: &mut Vec<usize>, opcode: u8| {
            c.extend([opcode, 0]);
            open.push(c.len() - 1);
        };
        // the routine's end: every short jump out lands here
        let end = |c: &mut Vec<u8>, open: &mut Vec<usize>| {
            for place in open.drain(..) {
                c[place] = (c.len() - place - 1) as u8;
            }
            c.push(0xC3);
        };
        let mut open = Vec::new();
        let mut c = vec![0; Self::ENTER as usize];

        // the state is entered: no server is lost yet; on to the enter step
        c.extend(h("C705"));
        c.extend(lost_server);
        c.extend(d(0));
        branch(&mut c, 0xE9, self.enter);

        // the main server is lost: note it; on to the state's step
        c.extend(h("C705"));
        c.extend(lost_server);
        c.extend(d(1));
        branch(&mut c, 0xE9, self.lost);

        // answers returned: the game's own step first, ecx kept
        c.push(0x51);
        branch(&mut c, 0xE8, self.regained);
        c.push(0x59);
        // in the lost connection state only
        c.extend(h("833D"));
        c.extend(at(self.state));
        c.push(9);
        leave(&mut c, &mut open, 0x75);
        // and only the host's, and only if a host is known
        c.push(0xA1);
        c.extend(at(self.network));
        c.extend(h("8B4020 3B88B8010000"));
        leave(&mut c, &mut open, 0x75);
        c.extend(h("85C9"));
        leave(&mut c, &mut open, 0x74);
        // note the number of the page on screen
        c.push(0xA1);
        c.extend(at(self.handler));
        c.extend(h("8B80A0000000 A3"));
        c.extend(mark);
        end(&mut c, &mut open);

        // each frame of the state: the page's update as before
        branch(&mut c, 0xE8, self.update);
        // a page was noted
        c.push(0xA1);
        c.extend(mark);
        c.extend(h("85C0"));
        leave(&mut c, &mut open, 0x74);
        // the state is still the lost connection one
        c.extend(h("833D"));
        c.extend(at(self.state));
        c.push(9);
        leave(&mut c, &mut open, 0x75);
        // no server is lost
        c.extend(h("833D"));
        c.extend(lost_server);
        c.push(0);
        leave(&mut c, &mut open, 0x75);
        // the noted page is the current one and has finished loading
        c.extend(h("8B0D"));
        c.extend(at(self.handler));
        c.extend(h("3B81A0000000"));
        leave(&mut c, &mut open, 0x75);
        c.extend(h("80B99E000000 00"));
        leave(&mut c, &mut open, 0x75);
        // nobody is on the dropped list
        c.push(0xA1);
        c.extend(at(self.network));
        c.extend(h("8B4020 8B8858020000 3B885C020000"));
        leave(&mut c, &mut open, 0x75);
        // the host is a known player (edi is the caller's and is kept)
        c.extend(h("8B15"));
        c.extend(at(self.characters));
        c.extend(h("57 8BB8B8010000"));
        branch(&mut c, 0xE8, self.lookup);
        c.extend(h("5F 8B00 85C0"));
        leave(&mut c, &mut open, 0x74);
        // and is not being removed
        c.extend(h("80B8681A0000 00"));
        leave(&mut c, &mut open, 0x75);
        // once: forget the page, then resume
        c.extend(h("C705"));
        c.extend(mark);
        c.extend(d(0));
        branch(&mut c, 0xE8, self.resume);
        end(&mut c, &mut open);
        c
    }

    /// Checks every place, then writes the page and points the four places at it; nothing is written unless every check passed. A write that fails later leaves routines that never resume: the state's
    /// update is pointed last.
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
        // the state's enter step before the server's mark, so that a mark can never stay for good
        for (site, opcode, routine) in [
            (self.enter_jump, 0xE9, Self::ENTER),
            (self.lost_call, 0xE8, Self::SERVER),
            (self.regain_call, 0xE8, Self::REGAIN),
            (self.update_call, 0xE8, Self::FRAME),
        ] {
            let site = image.wrapping_add(site);
            let mut branch = vec![opcode];
            branch.extend(rel(site, 5, page.wrapping_add(routine)));
            if !game.write(site, &branch) {
                return Err("a jump to a routine could not be written".into());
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

    const KNOWN: LostPage = LostPage::KNOWN;

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    fn u32_at(b: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 6_200_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    // the model the routines run on: the objects they read, at addresses of their own
    const HANDLER: u32 = 1_000_000_000;
    const NETWORK: u32 = 1_100_000_000;
    const MANAGER: u32 = 1_200_000_000;
    const CHARACTERS: u32 = 1_300_000_000;
    const ENTRIES: u32 = 1_400_000_000;
    const PLAYERS: u32 = 1_500_000_000;
    const NOBODY: u32 = 1_600_000_000;
    /// A number above 2 to the 31st, as the network's numbers often are.
    const HOST: u32 = 3_000_000_000;
    const OTHER: u32 = 1234;
    const EAX: usize = 0;
    const ECX: usize = 1;
    const EDX: usize = 2;
    const EDI: usize = 7;

    /// The game as the routines see it, running only the instructions they use.
    struct World {
        memory: HashMap<u32, u8>,
        code: Vec<u8>,
        registers: [u32; 8],
        zero: bool,
        /// The game's functions the last routine called or jumped to.
        calls: Vec<&'static str>,
        players: Vec<u32>,
    }

    impl World {
        fn new() -> Self {
            let mut world = World {
                memory: HashMap::new(),
                code: KNOWN.code(IMAGE, PAGE),
                registers: [0; 8],
                zero: false,
                calls: Vec::new(),
                players: vec![OTHER, HOST],
            };
            for (i, b) in world.code.clone().into_iter().enumerate() {
                world.memory.insert(PAGE + i as u32, b);
            }
            world.set(IMAGE + KNOWN.state, 3);
            world.set(IMAGE + KNOWN.handler, HANDLER);
            world.set(IMAGE + KNOWN.network, NETWORK);
            world.set(IMAGE + KNOWN.characters, CHARACTERS);
            world.set(NETWORK + 32, MANAGER);
            world.set(MANAGER + 440, HOST);
            world.set(HANDLER + 160, 7);
            world.memory.insert(HANDLER + 158, 0);
            world.dropped(0);
            world.set(NOBODY, 0);
            for (i, _) in world.players.clone().iter().enumerate() {
                let player = PLAYERS + i as u32 * 65_536;
                world.set(ENTRIES + i as u32 * 8, player);
                world.memory.insert(player + 6760, 0);
            }
            world
        }

        fn set(&mut self, address: u32, value: u32) {
            for (i, b) in value.to_le_bytes().into_iter().enumerate() {
                self.memory.insert(address + i as u32, b);
            }
        }

        fn get(&self, address: u32, size: u32) -> u32 {
            (0..size).fold(0, |v, i| {
                let b = self
                    .memory
                    .get(&(address + i))
                    .unwrap_or_else(|| panic!("the routine read {}", address + i));
                v | u32::from(*b) << (8 * i)
            })
        }

        fn state(&self) -> u32 {
            self.get(IMAGE + KNOWN.state, 4)
        }

        fn mark(&self) -> u32 {
            self.get(PAGE, 4)
        }

        fn server_lost(&self) -> u32 {
            self.get(PAGE + 4, 4)
        }

        fn dropped(&mut self, connections: u32) {
            self.set(MANAGER + 600, 4000);
            self.set(MANAGER + 604, 4000 + 4 * connections);
        }

        fn loading(&mut self, loading: bool) {
            self.memory.insert(HANDLER + 158, u8::from(loading));
        }

        fn next_page(&mut self) {
            let number = self.get(HANDLER + 160, 4);
            self.set(HANDLER + 160, number + 1);
        }

        fn leaving(&mut self, number: u32) {
            let i = self.players.iter().position(|p| *p == number).unwrap() as u32;
            self.memory.insert(PLAYERS + i * 65_536 + 6760, 1);
        }

        /// The game sets the lost connection state: nothing if it is on; else a new page starts loading and the state's enter step runs, before the call returns.
        fn set_lost_state(&mut self) {
            if self.state() != 9 {
                self.set(IMAGE + KNOWN.state, 9);
                self.next_page();
                self.loading(true);
                self.run(LostPage::ENTER, 0);
                assert_eq!(vec!["enter"], self.calls);
            }
        }

        fn leave_state(&mut self) {
            self.set(IMAGE + KNOWN.state, 3);
        }

        /// The host's pings are not answered: the state is set.
        fn lose_ping(&mut self) {
            self.set_lost_state();
        }

        /// The message "the main server is lost": the state is set, then the loss is reported to the page.
        fn lose_server(&mut self) {
            self.set_lost_state();
            self.run(LostPage::SERVER, 0);
            assert_eq!(vec!["lost"], self.calls);
        }

        fn answers_return(&mut self, number: u32) {
            self.run(LostPage::REGAIN, number);
            assert_eq!(vec!["regained"], self.calls);
        }

        /// One frame of the state; whether the game was resumed.
        fn frame(&mut self) -> bool {
            self.run(LostPage::FRAME, 0);
            assert_eq!("update", self.calls[0]);
            let resumed = self.calls.contains(&"resume");
            if resumed {
                self.leave_state();
            }
            resumed
        }

        /// A lost ping, the host's return during the load, and the load's end: the case the patch is for.
        fn page_that_missed_the_return() -> Self {
            let mut world = World::new();
            world.lose_ping();
            world.answers_return(HOST);
            world.loading(false);
            world
        }

        fn address(&self, i: &Instruction) -> u32 {
            let base = match i.memory_base() {
                Register::None => 0,
                r => self.registers[r as usize - Register::EAX as usize],
            };
            base.wrapping_add(i.memory_displacement32())
        }

        fn value(&self, i: &Instruction, operand: u32) -> u32 {
            match i.op_kind(operand) {
                OpKind::Register => {
                    self.registers[i.op_register(operand) as usize - Register::EAX as usize]
                }
                OpKind::Memory => {
                    let size = if i.code() == Code::Cmp_rm8_imm8 { 1 } else { 4 };
                    self.get(self.address(i), size)
                }
                _ => i.immediate(operand) as u32,
            }
        }

        fn move_to(&mut self, i: &Instruction, value: u32) {
            match i.op0_kind() {
                OpKind::Register => {
                    self.registers[i.op0_register() as usize - Register::EAX as usize] = value;
                }
                _ => self.set(self.address(i), value),
            }
        }

        /// A call of or jump to one of the game's functions: it is noted, and a call changes the registers a function may change.
        fn game_function(&mut self, to: u32, called: bool, number: u32) {
            let known = [
                (KNOWN.enter, "enter"),
                (KNOWN.lost, "lost"),
                (KNOWN.regained, "regained"),
                (KNOWN.update, "update"),
                (KNOWN.lookup, "lookup"),
                (KNOWN.resume, "resume"),
            ];
            let name = known
                .iter()
                .find(|(at, _)| IMAGE + at == to)
                .unwrap_or_else(|| panic!("a branch to {to}"))
                .1;
            self.calls.push(name);
            if name == "regained" {
                assert_eq!(number, self.registers[ECX], "the step's argument");
            }
            if name == "update" {
                assert_eq!(
                    77, self.registers[EDI],
                    "the update's argument, the page's handler"
                );
            }
            let found = (name == "lookup").then(|| {
                assert_eq!(CHARACTERS, self.registers[EDX]);
                self.players
                    .iter()
                    .position(|p| *p == self.registers[EDI])
                    .map_or(NOBODY, |i| ENTRIES + i as u32 * 8)
            });
            if called {
                (
                    self.registers[EAX],
                    self.registers[ECX],
                    self.registers[EDX],
                ) = (111, 222, 333);
            }
            if let Some(entry) = found {
                self.registers[EAX] = entry;
            }
        }

        /// Runs a routine with `number` in ecx. The registers a function must keep are checked, and all of them when the routine ends in a jump.
        fn run(&mut self, routine: u32, number: u32) {
            self.calls.clear();
            let before = [11, number, 22, 33, 44, 55, 66, 77];
            self.registers = before;
            let mut stack = Vec::new();
            let mut at = PAGE + routine;
            loop {
                let rest = &self.code[(at - PAGE) as usize..];
                let i = Decoder::with_ip(32, rest, u64::from(at), DecoderOptions::NONE).decode();
                let mut next = i.next_ip32();
                match i.mnemonic() {
                    Mnemonic::Mov => self.move_to(&i, self.value(&i, 1)),
                    Mnemonic::Cmp => self.zero = self.value(&i, 0) == self.value(&i, 1),
                    Mnemonic::Test => self.zero = self.value(&i, 0) & self.value(&i, 1) == 0,
                    Mnemonic::Je if self.zero => next = i.near_branch32(),
                    Mnemonic::Jne if !self.zero => next = i.near_branch32(),
                    Mnemonic::Je | Mnemonic::Jne => {}
                    Mnemonic::Push => stack.push(self.value(&i, 0)),
                    Mnemonic::Pop => {
                        let value = stack.pop().expect("a pop without a push");
                        self.move_to(&i, value);
                    }
                    Mnemonic::Call => self.game_function(i.near_branch32(), true, number),
                    Mnemonic::Jmp => {
                        self.game_function(i.near_branch32(), false, number);
                        assert_eq!(before, self.registers, "a jump changes no register");
                        break;
                    }
                    Mnemonic::Ret => break,
                    other => panic!("the model does not run {other:?}"),
                }
                at = next;
            }
            assert!(stack.is_empty());
            // ebx, ebp, esi, edi
            for kept in [3, 5, 6, 7] {
                assert_eq!(before[kept], self.registers[kept]);
            }
        }
    }

    #[test]
    fn a_page_that_missed_the_hosts_return_resumes_the_game_once_when_it_has_loaded() {
        let mut world = World::new();
        world.lose_ping();
        assert!(!world.frame(), "nothing returned yet");
        world.answers_return(HOST);
        assert!(!world.frame(), "the page is still loading");
        world.loading(false);
        assert!(world.frame());
        assert_eq!(vec!["update", "lookup", "resume"], world.calls);
        assert_eq!(0, world.mark());
        // the same page again, as if the state were still on: the return was used
        world.set(IMAGE + KNOWN.state, 9);
        assert!(!world.frame());
        assert_eq!(vec!["update"], world.calls);
    }

    #[test]
    fn answers_returning_after_the_page_has_loaded_resume_in_the_next_frame() {
        let mut world = World::new();
        world.lose_ping();
        world.loading(false);
        assert!(!world.frame(), "nothing returned yet");
        world.answers_return(HOST);
        assert!(world.frame());
        assert_eq!(0, world.mark());
    }

    #[test]
    fn every_condition_alone_keeps_the_page_open() {
        type Change = fn(&mut World);
        let cases: [(&str, Change); 5] = [
            ("the state is another one", |w| w.leave_state()),
            ("the page is a later one", |w| w.next_page()),
            ("the page is loading", |w| w.loading(true)),
            ("a connection is on the dropped list", |w| w.dropped(1)),
            ("the host is being removed", |w| w.leaving(HOST)),
        ];
        for (why, change) in cases {
            let mut world = World::page_that_missed_the_return();
            change(&mut world);
            assert!(!world.frame(), "{why}");
        }
        let mut world = World::page_that_missed_the_return();
        world.players = vec![OTHER];
        assert!(!world.frame(), "the host is not a known player");
    }

    #[test]
    fn a_condition_that_passes_lets_the_noted_page_close() {
        for wait in [true, false] {
            let mut world = World::page_that_missed_the_return();
            if wait {
                world.loading(true);
            } else {
                world.dropped(1);
            }
            assert!(!world.frame());
            world.loading(false);
            world.dropped(0);
            assert!(world.frame());
        }
    }

    #[test]
    fn only_the_hosts_return_in_the_lost_connection_state_notes_the_page() {
        let mut world = World::new();
        world.answers_return(HOST);
        assert_eq!(0, world.mark(), "no page is open");
        world.lose_ping();
        world.answers_return(OTHER);
        assert_eq!(
            0,
            world.mark(),
            "another guest's return, relayed by the host"
        );
        world.set(MANAGER + 440, 0);
        world.answers_return(0);
        assert_eq!(0, world.mark(), "no host is known");
        world.set(MANAGER + 440, HOST);
        world.answers_return(HOST);
        assert_eq!(world.get(HANDLER + 160, 4), world.mark());
    }

    #[test]
    fn a_lost_server_alone_never_resumes() {
        let mut world = World::new();
        world.lose_server();
        world.loading(false);
        assert!(!world.frame());
    }

    #[test]
    fn a_server_lost_from_the_hunt_stays_marked_after_the_states_enter_step() {
        let mut world = World::new();
        world.lose_server();
        assert_eq!((9, 1), (world.state(), world.server_lost()));
    }

    #[test]
    fn a_server_lost_after_a_ping_page_keeps_that_page_open() {
        for returned_first in [true, false] {
            let mut world = World::new();
            world.lose_ping();
            if returned_first {
                world.answers_return(HOST);
                world.lose_server();
            } else {
                world.lose_server();
                world.answers_return(HOST);
            }
            world.loading(false);
            assert!(!world.frame());
        }
    }

    #[test]
    fn a_ping_lost_and_back_while_the_server_is_lost_keeps_the_page_open() {
        let mut world = World::new();
        world.lose_server();
        world.loading(false);
        world.lose_ping();
        world.answers_return(HOST);
        assert!(!world.frame());
        assert_eq!(1, world.server_lost());
    }

    #[test]
    fn a_ping_page_opened_after_the_server_came_back_resumes() {
        let mut world = World::new();
        world.lose_server();
        world.leave_state();
        world.lose_ping();
        world.answers_return(HOST);
        world.loading(false);
        assert!(world.frame());
    }

    #[test]
    fn the_page_is_the_expected_bytes_at_any_base_with_the_page_above_or_below() {
        for (image, page) in [(4194304, 536870912), (134217728, 65536)] {
            let abs = |offset: u32| hex(&d(image + offset));
            let to = |end: u32, offset: u32| hex(&d((image + offset).wrapping_sub(page + end)));
            let (mark, server) = (hex(&d(page)), hex(&d(page + 4)));
            let (state, handler, network) =
                (abs(KNOWN.state), abs(KNOWN.handler), abs(KNOWN.network));
            let characters = abs(KNOWN.characters);
            let enter = format!("C705{server}00000000E9{}", to(23, KNOWN.enter));
            let lost = format!("C705{server}01000000E9{}", to(38, KNOWN.lost));
            let regain = format!(
                "51E8{}59833D{state}097524A1{network}8B40203B88B8010000751485C97410A1{handler}8B80A0000000A3{mark}C3",
                to(44, KNOWN.regained)
            );
            let frame = format!(
                "E8{}A1{mark}85C07470833D{state}097567833D{server}00755E8B0D{handler}3B81A0000000755080B99E000000007547A1{network}8B40208B88580200003B885C02000075318B15{characters}578BB8B8010000E8{}5F8B0085C0741880B8681A000000750FC705{mark}00000000E8{}C3",
                to(96, KNOWN.update),
                to(186, KNOWN.lookup),
                to(217, KNOWN.resume),
            );
            let code = KNOWN.code(image, page);
            assert_eq!(LostPage::SIZE, code.len());
            assert_eq!([0; 8], code[..8]);
            let routine = |from: u32, to: u32| hex(&code[from as usize..to as usize]);
            assert_eq!(enter, routine(LostPage::ENTER, LostPage::SERVER));
            assert_eq!(lost, routine(LostPage::SERVER, LostPage::REGAIN));
            assert_eq!(regain, routine(LostPage::REGAIN, LostPage::FRAME));
            assert_eq!(frame, routine(LostPage::FRAME, LostPage::SIZE as u32));
        }
    }

    #[test]
    fn the_sites_and_every_address_used_are_the_ones_the_checked_bytes_show() {
        let game = game(IMAGE);
        let image = &game.memory;
        for (site, opcode, target) in [
            (KNOWN.enter_jump, 0xE9, KNOWN.enter),
            (KNOWN.lost_call, 0xE8, KNOWN.lost),
            (KNOWN.regain_call, 0xE8, KNOWN.regained),
            (KNOWN.update_call, 0xE8, KNOWN.update),
        ] {
            let site = site as usize;
            assert_eq!(opcode, image[site]);
            assert_eq!(
                target,
                (site as u32 + 5).wrapping_add(u32_at(image, site + 1))
            );
        }
        for global in [KNOWN.state, KNOWN.handler, KNOWN.network, KNOWN.characters] {
            let address = d(IMAGE + global);
            assert!(image.windows(4).any(|w| w == address), "{global}");
        }
        for function in [KNOWN.resume, KNOWN.lookup, KNOWN.regained] {
            assert!(KNOWN.checks.iter().any(|c| c.0 == function), "{function}");
        }
    }

    #[test]
    fn on_the_expected_bytes_the_page_is_written_first_and_then_the_four_places() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(LostPage::SIZE, game.allocated);
            assert!(game.last_writable);
            assert_eq!((PAGE, KNOWN.code(image, PAGE)), game.writes[0]);
            let places = [
                (KNOWN.enter_jump, 0xE9, LostPage::ENTER),
                (KNOWN.lost_call, 0xE8, LostPage::SERVER),
                (KNOWN.regain_call, 0xE8, LostPage::REGAIN),
                (KNOWN.update_call, 0xE8, LostPage::FRAME),
            ];
            assert_eq!(1 + places.len(), game.writes.len());
            for ((site, opcode, routine), (at, bytes)) in places.iter().zip(&game.writes[1..]) {
                assert_eq!(image + site, *at);
                assert_eq!(5, bytes.len());
                assert_eq!(*opcode, bytes[0]);
                assert_eq!(PAGE + routine, (at + 5).wrapping_add(u32_at(bytes, 1)));
            }
            for (i, b) in before.iter().enumerate() {
                if !places
                    .iter()
                    .any(|(site, ..)| (*site as usize..*site as usize + 5).contains(&i))
                {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn every_byte_written_is_the_literal_one_with_the_page_above_or_below_the_image() {
        let le = |v: u32| v.to_le_bytes().map(|b| format!("{b:02X}")).concat();
        for image in [4_194_304u32, 134_217_728] {
            let mut game = game(image);
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            // an address of the image, and the displacement from `end` bytes into the page to it
            let at = |offset: u32| le(image + offset);
            let to = |end: u32, offset: u32| le((image + offset).wrapping_sub(PAGE + end));
            let (mark, server) = (le(PAGE), le(PAGE + 4));
            let (state, handler) = (at(14_208_492), at(16_310_280));
            let (network, characters) = (at(16_310_268), at(16_311_816));
            let page = [
                "0000000000000000".to_string(),
                format!("C705{server}00000000E9{}", to(23, 1_410_848)),
                format!("C705{server}01000000E9{}", to(38, 1_411_136)),
                format!(
                    "51E8{}59833D{state}097524A1{network}8B40203B88B8010000751485C97410A1{handler}8B80A0000000A3{mark}C3",
                    to(44, 1_411_936)
                ),
                format!(
                    "E8{}A1{mark}85C07470833D{state}097567833D{server}00755E8B0D{handler}3B81A0000000755080B99E000000007547",
                    to(96, 1_467_232)
                ),
                format!("A1{network}8B40208B88580200003B885C02000075318B15{characters}578BB8B8010000"),
                format!("E8{}5F8B0085C0741880B8681A000000750F", to(186, 3_358_464)),
                format!("C705{mark}00000000E8{}C3", to(217, 383_280)),
            ]
            .concat();
            let site = |opcode: &str, offset: u32, routine: u32| {
                let bytes = le((PAGE + routine).wrapping_sub(image + offset + 5));
                (image + offset, h(&format!("{opcode}{bytes}")))
            };
            assert_eq!(
                vec![
                    (PAGE, h(&page)),
                    site("E9", 1_396_115, 8),
                    site("E8", 1_325_930, 23),
                    site("E8", 1_347_981, 38),
                    site("E8", 1_412_541, 91),
                ],
                game.writes
            );
        }
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing() {
        let mut game = game(IMAGE);
        for (n, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for i in *at as usize..*at as usize + expect(expected, IMAGE).len() {
                game.memory[i] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    KNOWN.apply(&mut game)
                );
                game.memory[i] ^= 1;
            }
        }
        assert!(game.writes.is_empty());
        assert_eq!(0, game.allocated);
    }

    #[test]
    fn an_unreadable_image_no_memory_and_a_failed_write_are_reported() {
        let mut short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".into()),
            KNOWN.apply(&mut short)
        );
        let mut unknown = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            KNOWN.apply(&mut unknown)
        );
        assert!(short.writes.is_empty() && unknown.writes.is_empty());
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        assert_eq!(
            Err("no memory could be allocated in the game".into()),
            KNOWN.apply(&mut no_page)
        );
        // the update's place, the only one that can lead to a resume, is pointed last
        let frame = KNOWN.update_call as usize;
        let was = game(IMAGE).memory[frame..frame + 5].to_vec();
        for allowed in 0..5 {
            let mut game = game(IMAGE);
            game.writes_allowed = allowed;
            let why = if allowed == 0 {
                "the routines could not be written"
            } else {
                "a jump to a routine could not be written"
            };
            assert_eq!(Err(why.to_string()), KNOWN.apply(&mut game));
            assert_eq!(was, game.memory[frame..frame + 5]);
        }
    }
}
