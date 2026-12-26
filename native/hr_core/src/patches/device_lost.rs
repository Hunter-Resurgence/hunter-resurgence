use crate::game::{Game, Outcome, check_all, d, h, rel};

/// When Windows takes the graphics device away (a screen switched off or changed, a driver reset) and then refuses to give it back, a single player's game waits: it sleeps and does not update. A multiplayer
/// game updates the whole world all the same, without a device, after it has released its device's resources, and the first code that locks a picture or buffer writes through the null the refused lock returned
/// (the in-game browser's picture, the clouds). The main loop's test for a failed restore is pointed at a routine in a page of the game's memory which sends a multiplayer game down the single player's wait
/// as well, but only while the resources are released: a device that is merely lost (a full-screen game in the background) has released nothing, and the multiplayer update runs on as before, so a
/// host goes on serving its guests until the first refused reset of that loss; from then on it waits until the device is back. Every place is checked before anything is written, the code the routine relies on included; on any other exe or any other value nothing is written.
/// While a host waits, its world stands still for the guests and the server gets no heartbeat; guests see their connection page after a few seconds, and after 20 s host and guest may not see each other again in that session.
/// A device Windows never gives back leaves the last picture until the player closes the window.
#[derive(Debug, Clone, Copy)]
pub struct DeviceLost {
    /// The offset of the main loop's test of the multiplayer flag after a failed restore: the six bytes replaced.
    pub site: u32,
    /// The offset of the single player's way on after its sleep: the web client's ping, then the end of the pass.
    pub wait: u32,
    /// The offset of the multiplayer update's entry.
    pub update: u32,
    /// The offset of the game's multiplayer flag.
    pub multiplayer: u32,
    /// The offset of the pointer to the graphics device's state.
    pub device: u32,
    /// The offset of the exe's import of `Sleep`.
    pub sleep: u32,
    pub checks: &'static [(u32, &'static str)],
}

impl DeviceLost {
    pub const KNOWN: Self = Self {
        site: 11536,
        wait: 11564,
        update: 11593,
        multiplayer: 12833248,
        device: 14213416,
        sleep: 9806248,
        checks: &[
            // the restore's call and its test: the site is reached only when it failed, with its result (zero) still in eax and ebp
            (11277, "E8 5E E2 58 00 8B E8 3B EB 0F 84 F4 00 00 00"),
            // the main loop from the end of a restored pass to the multiplayer update's call: the site (the flag, the sleep), the single player's way on with the web client's ping, the update's entry
            (
                11534,
                "EB 10 38 1D @12833248 75 31 6A 64 FF 15 @9806248 38 1D @12833248 75 21 3B EB 75 1F 39 1D @16310264 74 69 F3 0F 10 05 @11104872 51 F3 0F 11 04 24 E8 59 91 19 00 EB 54 3B EB 0F 95 C0 A2 @13524676 50 68 @14218884 E8 A2 34 00 00",
            ),
            // the restore itself: it releases the resources through the manager in the device's state, resets the device and, only when that succeeded, restores them through the same manager
            (
                5836419,
                "80 7E 40 00 0F 85 DC 00 00 00 8B 46 08 8B 08 8B 51 0C 50 FF D2 3D 69 08 76 88 75 DE 8B 46 44 50 E8 18 0E 00 00 83 3D @14143676 00 74 14 C7 05 @14143644 00 00 00 00 C7 05 @14143648 00 00 00 00 8B 46 08 8B 08 8B 51 40 68 @14143644 50 FF D2 85 C0 75 A4 A1 @14143644 83 3D @14143676 00 8B 0D @14143648 8B 15 @14143696 A3 @14143608 89 0D @14143612 0F 94 C0 89 15 @14143616 A2 @14143640 8B 4E 44 51 8B 0D @14213416 C6 46 40 01 E8 23 10 00 00",
            ),
            // the release marks the manager: the byte the routine reads
            (
                5840064,
                "83 EC 38 53 8B 5C 24 40 80 7B 3C 00 55 56 8B 35 @14213416 57 0F 85 23 02 00 00 53 C6 43 3C 01",
            ),
            // the restore of the resources clears the mark
            (
                5840726,
                "8B AC 24 E4 00 00 00 80 7D 3C 00 56 57 8B F9 89 6C 24 40 89 7C 24 28 0F 84 CD 06 00 00 55 C6 45 3C 00",
            ),
        ],
    };

    /// The size of the routine, the whole page.
    pub const SIZE: usize = 47;

    /// The routine for an image loaded at `image`, written at `page`. It changes only ecx: eax still holds the failed restore's zero, which the update's entry passes on.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let at = |offset: u32| d(image.wrapping_add(offset));
        let mut c = Vec::with_capacity(Self::SIZE);
        // a single player waits as before
        c.extend(h("381D"));
        c.extend(at(self.multiplayer));
        c.extend(h("741A"));
        // no device state, or nothing released: the multiplayer update, as before
        c.extend(h("8B0D"));
        c.extend(at(self.device));
        c.extend(h("85C9 0F84"));
        let to = |c: &[u8], offset: u32| {
            rel(
                page.wrapping_add(c.len() as u32),
                4,
                image.wrapping_add(offset),
            )
        };
        c.extend(to(&c, self.update));
        c.extend(h("8B4944 38593C 0F84"));
        c.extend(to(&c, self.update));
        // the wait: Sleep(100), then the single player's way on
        c.extend(h("6A64 FF15"));
        c.extend(at(self.sleep));
        c.extend(h("E9"));
        c.extend(to(&c, self.wait));
        c
    }

    /// Checks every place, then writes the routine and points the site at it; nothing is written unless every check passed.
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
        // after the routine, in one write over the whole instruction: jmp to the routine, a nop
        let site = image.wrapping_add(self.site);
        let mut jump = h("E9");
        jump.extend(rel(site, 5, page));
        jump.push(0x90);
        if game.write(site, &jump) {
            Ok(())
        } else {
            Err("the jump to the routine could not be written".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;
    use iced_x86::{Decoder, DecoderOptions, Instruction};

    const KNOWN: DeviceLost = DeviceLost::KNOWN;
    const IMAGE_SIZE: usize = 6_000_000;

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

    fn check_holding(offset: u32) -> Vec<u8> {
        let (at, expected) = KNOWN
            .checks
            .iter()
            .find(|(at, e)| (*at..*at + expect(e, IMAGE).len() as u32).contains(&offset))
            .expect("no check holds the offset");
        expect(expected, IMAGE)[(offset - at) as usize..].to_vec()
    }

    fn decode(code: &[u8], at: u32) -> Vec<Instruction> {
        let mut decoder = Decoder::with_ip(32, code, u64::from(at), DecoderOptions::NONE);
        let mut all = Vec::new();
        while decoder.can_decode() {
            all.push(decoder.decode());
        }
        all
    }

    /// Where the routine leaves to with these values in the game's memory: what a small processor for its few instructions does with it.
    fn leaves_to(multiplayer: u8, device: u32, released: u8) -> (u32, bool) {
        let code = KNOWN.code(IMAGE, PAGE);
        let instructions = decode(&code, PAGE);
        let (mut at, mut ecx, mut zero, mut slept) = (PAGE, 0u32, false, false);
        loop {
            let i = instructions
                .iter()
                .find(|i| i.ip32() == at)
                .expect("a jump lands inside an instruction");
            let bytes = &code[(at - PAGE) as usize..][..i.len()];
            at = i.next_ip32();
            match bytes[0] {
                0x38 if bytes[1] == 0x1D => {
                    assert_eq!(IMAGE + KNOWN.multiplayer, u32_at(bytes, 2));
                    zero = multiplayer == 0;
                }
                0x74 => {
                    if zero {
                        at = i.near_branch32();
                    }
                }
                0x8B if bytes[1] == 0x0D => {
                    assert_eq!(IMAGE + KNOWN.device, u32_at(bytes, 2));
                    ecx = device;
                }
                0x85 => zero = ecx == 0,
                0x0F => {
                    if zero {
                        at = i.near_branch32();
                    }
                }
                0x8B => {
                    assert_eq!([0x8B, 0x49, 0x44], bytes);
                    ecx = 1;
                }
                0x38 => {
                    assert_eq!([0x38, 0x59, 0x3C], bytes);
                    zero = released == 0;
                }
                0x6A => assert_eq!(100, bytes[1]),
                0xFF => {
                    assert_eq!(IMAGE + KNOWN.sleep, u32_at(bytes, 2));
                    slept = true;
                }
                0xE9 => return (i.near_branch32() - IMAGE, slept),
                other => panic!("unexpected instruction {other:02X}"),
            }
            if at == IMAGE + KNOWN.update {
                return (KNOWN.update, slept);
            }
        }
    }

    #[test]
    fn a_multiplayer_game_waits_only_while_the_resources_are_released() {
        let (wait, update) = (KNOWN.wait, KNOWN.update);
        // single player: waits whatever the device's state
        assert_eq!((wait, true), leaves_to(0, 1, 1));
        assert_eq!((wait, true), leaves_to(0, 0, 0));
        // multiplayer: waits only with the resources released
        assert_eq!((wait, true), leaves_to(1, 1, 1));
        assert_eq!((update, false), leaves_to(1, 1, 0));
        assert_eq!((update, false), leaves_to(1, 0, 0));
    }

    #[test]
    fn the_routine_is_the_expected_bytes_at_any_base_with_the_page_above_or_below() {
        for (image, page) in [
            (4194304u32, 536870912u32),
            (134217728, 536870912),
            (4194304, 65536),
            (134217728, 83886080),
        ] {
            let code = KNOWN.code(image, page);
            assert_eq!(DeviceLost::SIZE, code.len());
            let hex = |b: &[u8]| b.iter().map(|x| format!("{x:02X}")).collect::<String>();
            let abs = |offset: u32| hex(&d(image + offset));
            let to = |offset: u32, next: u32| hex(&d((image + offset).wrapping_sub(page + next)));
            assert_eq!(
                format!(
                    "381D{} 741A 8B0D{} 85C9 0F84{} 8B4944 38593C 0F84{} 6A64 FF15{} E9{}",
                    abs(KNOWN.multiplayer),
                    abs(KNOWN.device),
                    to(KNOWN.update, 22),
                    to(KNOWN.update, 34),
                    abs(KNOWN.sleep),
                    to(KNOWN.wait, 47)
                )
                .replace(' ', ""),
                hex(&code)
            );
        }
    }

    #[test]
    fn the_offsets_are_where_the_checked_bytes_show_them() {
        // the only jump into the site is the failed restore's: the jump of the first check lands on it
        let restore = decode(&expect(KNOWN.checks[0].1, IMAGE), IMAGE + KNOWN.checks[0].0);
        assert_eq!(IMAGE + KNOWN.site, restore.last().unwrap().near_branch32());
        // the site is the flag's test, then the jump to the update, the sleep of 100 and the call of the imported Sleep
        let site = check_holding(KNOWN.site);
        assert_eq!([0x38, 0x1D], site[..2]);
        assert_eq!(IMAGE + KNOWN.multiplayer, u32_at(&site, 2));
        assert_eq!(0x75, site[6]);
        assert_eq!(KNOWN.update, KNOWN.site + 8 + u32::from(site[7]));
        assert_eq!([0x6A, 0x64, 0xFF, 0x15], site[8..12]);
        assert_eq!(IMAGE + KNOWN.sleep, u32_at(&site, 12));
        // the single player's way on: past the flag's second test (6 + 2 bytes) and the restore's result (2 + 2), at the web client's test
        assert_eq!(KNOWN.wait, KNOWN.site + 16 + 8 + 4);
        assert_eq!([0x39, 0x1D], check_holding(KNOWN.wait)[..2]);
        // the device's state is read where the release reads it, and the restore passes its +0x44 to the release and its restore
        let release = check_holding(KNOWN.checks[3].0 + 14);
        assert_eq!(IMAGE + KNOWN.device, u32_at(&release, 2));
    }

    #[test]
    fn on_the_expected_bytes_the_routine_is_written_first_and_then_the_site_in_one_write() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(
                vec![PAGE, image + KNOWN.site],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(DeviceLost::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(KNOWN.code(image, PAGE), game.writes[0].1);
            let jump = &game.writes[1].1;
            assert_eq!(6, jump.len());
            assert_eq!(0xE9, jump[0]);
            assert_eq!(PAGE, (image + KNOWN.site + 5).wrapping_add(u32_at(jump, 1)));
            assert_eq!(0x90, jump[5]);
            let site = KNOWN.site as usize;
            for (i, b) in before.iter().enumerate() {
                if i < site || i >= site + 6 {
                    assert_eq!(*b, game.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_of_the_checked_places_writes_nothing_at_all() {
        for n in 1..=KNOWN.checks.len() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let (at, expected) = KNOWN.checks[n - 1];
                let i = at as usize
                    + if last {
                        expect(expected, IMAGE).len() - 1
                    } else {
                        0
                    };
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
    fn another_exe_and_an_unreadable_image_write_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; IMAGE_SIZE]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        assert_eq!(0, other.allocated);
        let mut too_short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".into()),
            KNOWN.apply(&mut too_short)
        );
        let mut unknown_image = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            KNOWN.apply(&mut unknown_image)
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_site_keeps_its_bytes() {
        let at = IMAGE + KNOWN.site;
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_jump = game(IMAGE);
        no_jump.writes_allowed = 1;
        for (game, why) in [
            (&mut no_page, "no memory could be allocated in the game"),
            (&mut no_routine, "the routine could not be written"),
            (&mut no_jump, "the jump to the routine could not be written"),
        ] {
            let site = game.at(at, 6);
            assert_eq!(Err(why.to_string()), KNOWN.apply(game));
            assert_eq!(site, game.at(at, 6));
        }
        assert!(no_page.writes.is_empty());
        assert!(no_routine.writes.is_empty());
        // a failed final write leaves the routine present but not activated
        assert_eq!(
            vec![PAGE],
            no_jump.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
    }
}
