use crate::game::{Game, Outcome, check_all, d, h, rel};

/// In a multiplayer hunt every game keeps a copy of the other players' item lists, and players name an item by its position in the list.
/// When the in-game pages add items (the ammunition boxes copied from the lodge's stack), the game appends them to its own list and tells nobody, so everything added later has another position in the other games: their games crash when such an item is placed or fired, and clothes put on are not shown.
/// The one call of the function that adds them is pointed at a routine in a page of the game's memory: it counts the own items, makes the call, and when items were appended and another player stays in the hunt, sends them with the message the game sends after a purchase (reliable and in order, so that a slot change cannot overtake it).
/// The items are sent from the old count, so skipped (unknown) ids shift nothing and the order is that of the own list; when nothing was appended, nothing is sent.
/// The item list comes from the game's own getter.
/// The receivers need no change. Every place is checked before anything is written; on any other exe or any other value nothing is written.
/// Not covered: a purchase and a box announcement at once on a bad connection can arrive swapped, and a player joining at the moment of a box save misses it, as he does a purchase.
#[derive(Debug, Clone, Copy)]
pub struct BoxAnnounce {
    /// The call of the function that adds the items.
    pub site: u32,
    pub add_items: u32,
    pub characters: u32,
    pub network: u32,
    /// The getter of the item manager, which holds the own list: no argument, the manager or 0 in `eax`.
    pub items_get: u32,
    pub stream_new: u32,
    pub stream_write: u32,
    pub serialize: u32,
    pub broadcast: u32,
    pub stream_drop: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl BoxAnnounce {
    pub const KNOWN: Self = Self {
        site: 378594,
        add_items: 384720,
        characters: 16311816,
        network: 16310268,
        items_get: 513088,
        stream_new: 8290064,
        stream_write: 8292432,
        serialize: 891840,
        broadcast: 1351184,
        stream_drop: 8290336,
        checks: &[
            // the page message that adds items: its argument and the call (the replaced bytes)
            (378591, "8D 7E 1C E8 E9 17 00 00 E9 76 02 00 00"),
            // the function called: its start and the loop that appends every item
            (384720, "81 EC 10 01 00 00 A1 @12825424 33 C4"),
            (
                384740,
                "8B 4F 04 53 55 56 8B 37 2B CE B8 C9 42 16 B2 F7 E9 03 D1 C1 FA 07 8B C2 C1 E8 1F 33 DB 33 ED 03 C2 74 36 8D 0C 33 51 E8 30 F5 01 00 50 E8 CA 7A 07 00 8B 37 8B 4F 04 2B CE B8 C9 42 16 B2 F7 E9 03 D1 C1 FA 07 8B C2 C1 E8 1F 45 03 C2 81 C3 B8 00 00 00 3B E8 72 CC 33 DB",
            ),
            // the game's own announcement of bought items: the players that stay, the message, the items, the network
            (1688211, "A1 @16311816"),
            (
                1688251,
                "8B 48 5C 2B 48 58 33 FF C1 F9 03 85 C9 0F 84 CB 00 00 00 8B 48 58 8B 31 80 BE 68 1A 00 00 00 75 01 47 8B 70 5C 2B 70 58 42 C1 FE 03 83 C1 08 3B D6 72 E3 83 FF 01 0F 86 A2 00 00 00",
            ),
            (
                1688313,
                "2B EB 8D 4C 24 44 66 C7 44 24 28 D0 03 C6 44 24 2A 02 89 74 24 2C 89 74 24 30 66 89 6C 24 34 E8 F3 BB 64 00 6A 10 8D 54 24 2C 52 8D 4C 24 4C C6 84 24 74 01 00 00 02 E8 1B C5 64 00 8B 3D @16311796 3B FE 75 0D 68 @10762532 E8 57 38 2F 00 83 C4 04 8D 44 24 44 50 8B CB E8 68 D8 F3 FF",
            ),
            (
                1688408,
                "A1 @16310268 3B C6 75 0D 68 @10762532 E8 35 38 2F 00 83 C4 04 8B 4C 24 44 8B 78 20 83 C1 07 C1 E9 03 51 56 8B 74 24 58 6A 02 E8 88 DA FA FF 8D 4C 24 44 C6 84 24 6C 01 00 00 00 E8 87 BC 64",
            ),
            // the items' serializer: it starts at the given position, the list's bounds and record size, and it takes its argument off the stack
            (891903, "8B F1 8B 45 08"),
            (891935, "8B 8F AC 00 00 00 2B 8F A8 00 00 00 B8 93 24 49 92"),
            (893213, "C2 04 00"),
            // the send: how it takes its arguments
            (
                1351205,
                "8B 44 24 34 53 8B 5C 24 3C 88 5E 01 88 46 02 8B 8F A0 01 00 00",
            ),
            (1351343, "C2 0C 00"),
            // the message stream's start, write and end
            (8290064, "8B C1 8D 48 11 C7 00"),
            (8292432, "56 57 8B 7C 24 10 85 FF"),
            (8292499, "C2 08 00"),
            (8290336, "80 79 10 00 74 20 81 79"),
            // the items' getter, whole: it changes nothing but `eax` (without a manager it also calls the game's empty log function)
            (
                513088,
                "A1 @16311796 85 C0 75 0D 68 @10762532 E8 4D 27 41 00 83 C4 04 C3",
            ),
        ],
    };

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 254;

    /// The routine for an image loaded at `image`, written at `page`. It is called in place of the function that adds the items, with that function's argument (in `edi`).
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        fn call(c: &mut Vec<u8>, image: u32, page: u32, to: u32) {
            let at = page.wrapping_add(c.len() as u32);
            c.push(0xE8);
            c.extend(rel(at, 5, image.wrapping_add(to)));
        }
        fn global(c: &mut Vec<u8>, image: u32, opcode: &str, offset: u32) {
            c.extend(h(opcode));
            c.extend(d(image.wrapping_add(offset)));
        }
        let mut c = Vec::with_capacity(Self::SIZE);
        // count the own items (the subroutine at the end), add, count again; done when nothing was appended
        c.extend(h("53 55 56 57 E8 D4000000 89C3"));
        call(&mut c, image, page, self.add_items);
        c.extend(h("E8 C8000000 29D8 0F8E BB000000 89C5"));
        // the players that stay in the hunt: done unless there is more than one
        global(&mut c, image, "A1", self.characters);
        c.extend(h(
            "85C0 0F84 AC000000 8B4858 8B505C 31F6 39D1 7311 8B01 80B8681A000000 7501 46 83C108 EBEB 83FE01 0F86 86000000",
        ));
        // the network manager
        global(&mut c, image, "A1", self.network);
        c.extend(h("85C0 747D 8B7020 85F6 7476"));
        // the message: its 16-byte header (id, the number of new items) and a stream holding it
        c.extend(h(
            "81EC30010000 C70424D0030200 C744240400000000 C744240800000000 896C240C 8D4C2410",
        ));
        call(&mut c, image, page, self.stream_new);
        c.extend(h("6A10 8D442404 50 8D4C2418"));
        call(&mut c, image, page, self.stream_write);
        // the items from the old count on, then send it to the others: reliable and ordered, at once
        c.extend(h("8D442410 50"));
        call(&mut c, image, page, self.items_get);
        c.extend(h("89C7 89D9"));
        call(&mut c, image, page, self.serialize);
        c.extend(h("8B442410 83C007 C1E803 50 6A00 6A03 89F7 8B742428"));
        call(&mut c, image, page, self.broadcast);
        c.extend(h("8D4C2410"));
        call(&mut c, image, page, self.stream_drop);
        c.extend(h("81C430010000 5F 5E 5D 5B C3"));
        // the number of own items, 0 without an item manager
        call(&mut c, image, page, self.items_get);
        c.extend(h(
            "85C0 7417 89C1 8B81AC000000 2B81A8000000 31D2 B9E0000000 F7F1 C3",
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
        // after the routine, in one write: the call's target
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
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;

    const KNOWN: BoxAnnounce = BoxAnnounce::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 11_000_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    fn le(v: u32) -> String {
        v.to_le_bytes().iter().map(|b| format!("{b:02X}")).collect()
    }

    /// The whole routine as literal bytes; every image- and page-dependent field is worked out from the addresses.
    fn routine(image: u32, page: u32) -> Vec<u8> {
        // a call whose next instruction is at `end` of the page, to `to` of the image
        let call = |end: u32, to: u32| le((image + to).wrapping_sub(page + end));
        h(&format!(
            "53 55 56 57 E8D4000000 89C3 E8{add} E8C8000000 29D8 0F8EBB000000 89C5 \
             A1{characters} 85C0 0F84AC000000 8B4858 8B505C 31F6 39D1 7311 8B01 80B8681A000000 7501 46 83C108 EBEB \
             83FE01 0F8686000000 A1{network} 85C0 747D 8B7020 85F6 7476 81EC30010000 \
             C70424D0030200 C744240400000000 C744240800000000 896C240C 8D4C2410 E8{new} \
             6A10 8D442404 50 8D4C2418 E8{write} 8D442410 50 E8{sent} 89C7 89D9 E8{serialize} \
             8B442410 83C007 C1E803 50 6A00 6A03 89F7 8B742428 E8{broadcast} 8D4C2410 E8{end} \
             81C430010000 5F 5E 5D 5B C3 \
             E8{counted} 85C0 7417 89C1 8B81AC000000 2B81A8000000 31D2 B9E0000000 F7F1 C3",
            add = call(16, 384720),
            characters = le(image + 16311816),
            network = le(image + 16310268),
            new = call(140, 8290064),
            write = call(156, 8292432),
            sent = call(166, 513088),
            serialize = call(175, 891840),
            broadcast = call(201, 1351184),
            end = call(210, 8290336),
            counted = call(226, 513088),
        ))
    }

    #[test]
    fn the_routine_is_these_bytes_at_any_base_with_the_page_above_or_below() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864), (134217728, 268435456)] {
            assert_eq!(routine(image, page), KNOWN.code(image, page));
            assert_eq!(BoxAnnounce::SIZE, routine(image, page).len());
        }
    }

    /// The routine run as code: the getter answers with another list than the game's stored reference holds.
    #[cfg(all(windows, target_arch = "x86"))]
    #[test]
    fn the_list_the_getter_returns_is_the_one_counted_and_announced() {
        use windows_sys::Win32::System::Memory::{
            MEM_COMMIT, MEM_RELEASE, MEM_RESERVE, PAGE_EXECUTE_READWRITE, VirtualAlloc, VirtualFree,
        };

        /// Room for the image up to its globals, then the objects of the test.
        const DATA: u32 = 17_000_000;
        const SPAN: usize = DATA as usize + 65536;

        // SAFETY: a new readable, writable and executable block, zeroed, freed below.
        let base = unsafe {
            VirtualAlloc(
                core::ptr::null(),
                SPAN,
                MEM_COMMIT | MEM_RESERVE,
                PAGE_EXECUTE_READWRITE,
            )
        }
        .cast::<u8>();
        assert!(!base.is_null());
        let image = base as u32;
        // SAFETY (of both): every offset used here is inside the block.
        let put = |at: u32, bytes: &[u8]| unsafe {
            core::ptr::copy_nonoverlapping(bytes.as_ptr(), base.add(at as usize), bytes.len());
        };
        let get = |at: u32| unsafe { base.add(at as usize).cast::<u32>().read_volatile() };
        let address = |at: u32| d(image + at);

        let (stored, returned, list) = (DATA, DATA + 0x100, DATA + 0x1000);
        let (characters, players, player, network) =
            (DATA + 0x200, DATA + 0x300, DATA + 0x2000, DATA + 0x400);
        // what the stubs saw: the serializer's list and start, the announced number
        let (seen_list, seen_start, seen_added) = (DATA + 0x500, DATA + 0x504, DATA + 0x508);
        // two players who stay, the network
        put(16311816, &address(characters));
        put(characters + 0x58, &address(players));
        put(characters + 0x5C, &address(players + 16));
        put(players, &address(player));
        put(players + 8, &address(player));
        put(16310268, &address(network));
        put(network + 0x20, &d(1));
        // the game's functions
        let add = [
            &h("81 05")[..],
            &address(returned + 0xAC),
            &d(2 * 224),
            &h("C3"),
        ]
        .concat();
        put(KNOWN.add_items, &add);
        put(KNOWN.stream_new, &h("C3"));
        let write = [
            &h("8B442404 8B400C A3")[..],
            &address(seen_added),
            &h("C20800"),
        ]
        .concat();
        put(KNOWN.stream_write, &write);
        let serialize = [
            &h("893D")[..],
            &address(seen_list),
            &h("890D"),
            &address(seen_start),
            &h("C20400"),
        ]
        .concat();
        put(KNOWN.serialize, &serialize);
        put(KNOWN.broadcast, &h("C20C00"));
        put(KNOWN.stream_drop, &h("C3"));
        // the page, after the objects
        let page = DATA + 0x8000;
        put(page, &KNOWN.code(image, image + page));
        // SAFETY: the routine takes nothing and keeps the registers a C function keeps.
        let run: extern "C" fn() = unsafe { std::mem::transmute(base.add(page as usize)) };

        // the stored reference: a list of 7 items; the getter's: one of 3, to which 2 are added
        put(16311796, &address(stored));
        put(stored + 0xA8, &address(list));
        put(stored + 0xAC, &address(list + 7 * 224));
        for (answer, expected) in [(image + returned, (image + returned, 3, 2)), (0, (0, 0, 0))] {
            put(
                KNOWN.items_get,
                &[&h("B8")[..], &d(answer), &h("C3")].concat(),
            );
            put(returned + 0xA8, &address(list));
            put(returned + 0xAC, &address(list + 3 * 224));
            put(seen_list, &[0; 12]);
            run();
            assert_eq!(expected, (get(seen_list), get(seen_start), get(seen_added)));
            // the game's own add ran, also without a manager
            assert_eq!(image + list + 5 * 224, get(returned + 0xAC));
        }
        // SAFETY: the block allocated above; nothing runs in it any more.
        unsafe { VirtualFree(base.cast(), 0, MEM_RELEASE) };
    }

    #[test]
    fn the_replaced_bytes_are_the_games_call_of_the_add_function() {
        let (at, expected) = KNOWN.checks[0];
        let bytes = h(expected);
        assert_eq!(h("E8 E9170000"), bytes[(378594 - at) as usize..][..5]);
        assert_eq!(378594, KNOWN.site);
        // the called function: the next instruction plus the distance
        assert_eq!(384720, 378599 + 0x17E9);
    }

    #[test]
    fn on_the_expected_bytes_the_routine_is_written_first_and_then_the_call() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + KNOWN.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert!(!game.last_writable);
            assert_eq!(routine(image, PAGE), game.writes[0].1);
            let call = h(&format!("E8{}", le(PAGE.wrapping_sub(image + 378599))));
            assert_eq!(call, game.writes[1].1);
            let site = KNOWN.site as usize;
            for (i, b) in before.iter().enumerate() {
                if i < site || i >= site + 5 {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for n in 1..=KNOWN.checks.len() {
            let (at, expected) = KNOWN.checks[n - 1];
            for changed in [at, at + expect(expected, IMAGE).len() as u32 - 1] {
                let mut game = game(IMAGE);
                game.memory[changed as usize] = game.memory[changed as usize].wrapping_add(1);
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
    fn no_memory_and_a_failed_write_are_reported_and_the_call_keeps_its_bytes() {
        let at = IMAGE + KNOWN.site;
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_call = game(IMAGE);
        no_call.writes_allowed = 1;
        for (game, why) in [
            (&mut no_page, "no memory could be allocated in the game"),
            (&mut no_routine, "the routine could not be written"),
            (&mut no_call, "the call of the routine could not be written"),
        ] {
            let site = game.at(at, 5);
            assert_eq!(Err(why.to_string()), KNOWN.apply(game));
            assert_eq!(site, game.at(at, 5));
        }
    }
}
