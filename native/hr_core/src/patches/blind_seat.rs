use crate::game::{Game, Outcome, check_all, d, h, rel};

/// Every game keeps its own list of who sits in which blind, stand, tripod or mat. A player's own enter and exit reach the others as a message that flips his entry, and after a guest changes his equipment his game
/// also sends its whole list, which the receiver copies over its own, the receiver's own seat included. A list written before the news of the host's exit (or entry) reached the guest sets the host back, the next
/// flip then goes the wrong way, and he sits in a blind that does not list him: his dog has no place for its owner and the bird it carries can be lost. The two places that copy a seat of a received list are each
/// pointed at one routine in a page of the game's memory: it skips the write when the new value or the present value is the local player's id, so only his own enter and exit change his own seat.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
/// It protects only this game's player. A received seat that concerns him is skipped whole, so when the two lists differ in order or the received one is old, another player can be missing or listed twice
/// (in a two-seat blind that leaves no free seat, and his next enter is not recorded). Some rare orders were right before and are wrong now, and a patched game passes such a gap on with its own list.
#[derive(Debug, Clone, Copy)]
pub struct BlindSeat {
    /// The offsets of the two places that write a seat of a received list; each has 14 bytes of the three instructions the routine replaces.
    pub sites: [u32; 2],
    /// The offset of the game's network object, whose client holds the local player's id (the field the enter and exit message sends).
    pub network: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl BlindSeat {
    pub const KNOWN: Self = Self {
        sites: [1329713, 1329821],
        network: 16310268,
        checks: &[
            // the received list's handling of one enterable: the found enterable, both loops over the seats with their frame-slot value, and both writes
            (
                1329652,
                "8B 54 24 1C 8B 44 24 40 52 50 E8 0D A8 F3 FF 8B C8 E8 D6 70 FD FF 8B D8 39 74 24 2C 76 37 33 FF \
                 8D 4C 24 24 51 8D 8C 24 B0 01 00 00 C7 44 24 28 00 00 00 00 E8 E3 91 F4 FF 85 DB 74 0E \
                 8B 93 E4 00 00 00 8B 44 24 24 89 44 3A 0C 46 83 C7 10 3B 74 24 2C 72 CB \
                 8D 8C 24 AC 01 00 00 E8 2B 36 6A 00 84 C0 74 5C 8D 4C 24 28 51 33 F6 8D 8C 24 B0 01 00 00 89 74 24 2C E8 A0 91 F4 FF 39 74 24 28 76 3F 33 FF EB 06 8D 9B 00 00 00 00 \
                 8D 54 24 24 52 8D 8C 24 B0 01 00 00 C7 44 24 28 00 00 00 00 E8 77 91 F4 FF 85 DB 74 0E \
                 8B 83 E4 00 00 00 8B 4C 24 24 89 4C 38 0C 46 83 C7 10 3B 74 24 28 72 CB \
                 8B 44 24 38 40 89 44 24 38 3B 44 24 30 0F 82 EB FE FF FF",
            ),
            // the enter message of a ground blind: the network object, its client and the local player's id it sends
            (
                680614,
                "A1 @16310268 66 C7 44 24 10 F7 03 C6 44 24 12 02 89 5C 24 14 89 5C 24 18 89 74 24 1C 88 5C 24 20 3B C3 75 0D 68 @10762532 E8 CB 98 3E 00 83 C4 04 8B 78 20 66 C7 44 24 11 01 02 8B 97 A0 01 00 00 8D 4C 24 28 89 54 24 14",
            ),
        ],
    };

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 40;

    /// The bytes of each site the routine replaces.
    const SITE: usize = 14;

    /// The routine for an image loaded at `image`. It is called with the enterable in `ebx`, the seat's offset in the table in `edi` and the received value in the caller's frame slot.
    pub fn code(&self, image: u32) -> Vec<u8> {
        let mut c = Vec::with_capacity(Self::SIZE);
        // the seat table (replaced code); the received value, one return address above the caller's slot
        c.extend(h("8B93E4000000 8B442428 8B0D"));
        c.extend(d(image.wrapping_add(self.network)));
        // the client, and in it the local player's id
        c.extend(h("8B4920 8B89A0010000"));
        // the new value or the present value is the local player: leave the seat alone; else the replaced write
        c.extend(h("3BC1 740A 394C3A0C 7404 89443A0C C3"));
        c
    }

    /// The bytes of a site at `at`: a call of the routine at `page`, then filler up to the next instruction of the game.
    fn call(&self, at: u32, page: u32) -> Vec<u8> {
        let mut call = h("E8");
        call.extend(rel(at, 5, page));
        call.resize(Self::SITE, 0x90);
        call
    }

    /// Checks every place, then writes the routine and points the two sites at it; nothing is written unless every check passed.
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
        if !game.write(page, &self.code(image)) {
            return Err("the routine could not be written".into());
        }
        // after the routine: each site in one write
        for site in self.sites {
            let at = image.wrapping_add(site);
            if !game.write(at, &self.call(at, page)) {
                return Err("the call of the routine could not be written".into());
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
    use iced_x86::{Decoder, DecoderOptions, Mnemonic};

    const KNOWN: BlindSeat = BlindSeat::KNOWN;

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 1_400_000];
        for (at, expected) in KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_routine_skips_a_seat_of_the_local_player_and_else_writes_as_before() {
        for image in [IMAGE, 134217728] {
            let code = KNOWN.code(image);
            // the network object at its place in this image
            let network = hex(&(image + 0xF8_DFFC).to_le_bytes());
            assert_eq!(
                format!(
                    "8B93E40000008B4424288B0D{network}8B49208B89A00100003BC1740A394C3A0C740489443A0CC3"
                ),
                hex(&code)
            );
            assert_eq!(BlindSeat::SIZE, code.len());
            let mut decoder = Decoder::with_ip(32, &code, u64::from(PAGE), DecoderOptions::NONE);
            let mut starts = vec![];
            let mut jumps = vec![];
            let mut last = None;
            while decoder.can_decode() {
                let i = decoder.decode();
                assert!(!i.is_invalid());
                starts.push(i.ip32());
                if i.mnemonic() == Mnemonic::Je {
                    jumps.push(i.near_branch32());
                }
                last = Some(i);
            }
            let last = last.unwrap();
            assert_eq!(Mnemonic::Ret, last.mnemonic());
            // both "leave it alone" jumps go to the return
            assert_eq!(vec![last.ip32(); 2], jumps);
            assert!(starts.contains(&last.ip32()));
        }
    }

    #[test]
    fn each_site_is_a_call_of_the_routine_and_filler_up_to_the_next_instruction() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 83886080)] {
            let mut game = game(image);
            game.page_at = page;
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(3, game.writes.len());
            assert_eq!(page, game.writes[0].0);
            assert_eq!(BlindSeat::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(KNOWN.code(image), game.writes[0].1);
            for (write, site) in game.writes[1..].iter().zip([0x14_4A31u32, 0x14_4A9D]) {
                // the call's displacement counts from the instruction after it
                let to = page.wrapping_sub(image + site + 5);
                assert_eq!(image + site, write.0);
                assert_eq!(
                    format!("E8{}909090909090909090", hex(&to.to_le_bytes())),
                    hex(&write.1)
                );
            }
            for (i, b) in before.iter().enumerate() {
                if !(0x14_4A31..0x14_4A3F).contains(&i) && !(0x14_4A9D..0x14_4AAB).contains(&i) {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn each_site_holds_the_table_load_the_value_load_and_the_write_the_routine_replaces() {
        let (start, all) = (KNOWN.checks[0].0, expect(KNOWN.checks[0].1, IMAGE));
        for (site, replaced) in KNOWN.sites.iter().zip([
            "8B93E40000008B44242489443A0C",
            "8B83E40000008B4C2424894C380C",
        ]) {
            let at = (site - start) as usize;
            assert_eq!(replaced, hex(&all[at..at + 14]));
        }
        // the routine's network object is the one the checked enter message loads
        assert_eq!(
            KNOWN.network,
            u32::from_le_bytes(expect(KNOWN.checks[1].1, IMAGE)[1..5].try_into().unwrap()) - IMAGE
        );
    }

    #[test]
    fn any_other_value_in_any_checked_byte_writes_nothing_at_all() {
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
    fn a_failed_allocation_or_write_is_reported_and_no_site_calls_a_missing_routine() {
        let mut none = game(IMAGE);
        none.can_allocate = false;
        let before = none.memory.clone();
        assert_eq!(
            Err("no memory could be allocated in the game".into()),
            KNOWN.apply(&mut none)
        );
        assert!(none.writes.is_empty());
        assert_eq!(before, none.memory);
        for (writes, why) in [
            (0, "the routine could not be written"),
            (1, "the call of the routine could not be written"),
            (2, "the call of the routine could not be written"),
        ] {
            let mut game = game(IMAGE);
            game.writes_allowed = writes;
            assert_eq!(Err(why.into()), KNOWN.apply(&mut game));
            assert_eq!(writes, game.writes.len());
            // only the sites written before the failure differ: with two writes, the first site calls the written routine
            let mut expected = before.clone();
            for (at, call) in game.writes.iter().skip(1) {
                let at = (at - IMAGE) as usize;
                expected[at..at + call.len()].copy_from_slice(call);
            }
            assert_eq!(expected, game.memory);
            if writes == 2 {
                assert_eq!(IMAGE + 0x14_4A31, game.writes[1].0);
                assert_eq!(KNOWN.code(IMAGE), game.writes[0].1);
            }
        }
    }

    #[test]
    fn another_exe_and_an_unreadable_image_write_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; 1_400_000]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            KNOWN.apply(&mut other)
        );
        let mut unread = game(IMAGE);
        unread.image = 0;
        assert_eq!(
            Err("the game's memory could not be read".into()),
            KNOWN.apply(&mut unread)
        );
        assert!(other.writes.is_empty() && unread.writes.is_empty());
    }
}
