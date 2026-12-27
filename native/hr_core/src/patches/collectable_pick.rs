use crate::game::{Game, Outcome, check_all, d, h, rel};
use crate::patches::track_pick::TrackPick;

/// The HunterMate took a collectable only when its box was in the picture, the nearest one by distance, and a click went to it before a track (#2545). This fix gives collectables the rule of `track_pick` (#2401): any
/// collectable within its pickup reach counts, wherever the player looks, and where he looks only decides: the one nearest to the middle of the picture wins, and it gives way to a track that lies nearer the middle
/// (both measured to where the thing is, without the track's bonuses). While a heard animal call waits in the HunterMate, a collectable counts only within 15 degrees of the middle, so a click elsewhere answers the call.
/// Two places of the game's update of the collectables are replaced: the loop's "nearer than the best, and in the picture", and the look at the loop's end at what was found, which now decides whether it is reported.
/// The click, the indicator and the beep all follow that report, so nothing else is written. The clue's choice read here is that of the frame before (the clues are updated after the collectables); it names a record of
/// the game's fixed store, and is taken only while still spawned and within the HunterMate's reach. Applied only when `track_pick` is in the game: without it the HunterMate refuses a track outside the picture, and a
/// collectable would give way to a track nothing can take. A track record is read as in `track_pick`: +16 and +20 its place, +88 and +92 its marks, +60 its type.
#[derive(Debug, Clone, Copy)]
pub struct CollectablePick {
    /// Offset of the 51 bytes that keep a collectable which is nearer than the best and in the picture.
    pub choice: u32,
    /// Offset of the 8 bytes that leave the function with nothing found.
    pub report: u32,
    pub checks: &'static [(u32, &'static str)],
}

/// The page: the routines' numbers, then the routine for the loop, and at this distance from it the one for the loop's end.
const CODE: u32 = 32;
const REPORT: u32 = 237;

impl CollectablePick {
    pub const KNOWN: Self = Self {
        choice: 3499522,
        report: 3499606,
        checks: &[
            // the whole update of the collectables: its loop, its stack, the two sites and its two ends
            (
                3499296,
                "83 EC 10 F3 0F 10 05 @10666076 53 55 8B 6C 24 20 56 8B 74 24 20 57 6A 00 8D 86 A0 00 00 00 50 C7 44 24 24 00 00 00 00 F3 0F 11 44 24 1C E8 CD 9D 34 00 83 C6 0C 89 74 24 28 C7 44 24 18 09 00 00 00 8B 4C 24 28 8B 39 85 FF 0F 84 D7 00 00 00 8B 57 14 2B 57 10 33 DB C1 FA 02 85 D2 0F 84 C4 00 00 00 8B 47 10 8B 34 98 8B 16 8B 42 08 8B CE FF D0 F3 0F 10 4D 00 F3 0F 10 45 04 F3 0F 5C 46 3C F3 0F 5C 4E 38 F3 0F 10 55 08 F3 0F 5C 56 40 8B 4C 24 24 8B 16 F3 0F 59 C0 F3 0F 59 C9 F3 0F 58 C1 F3 0F 59 D2 F3 0F 58 C2 0F 2F 81 AC 00 00 00 F3 0F 11 44 24 10 76 09 8B 42 10 8B CE FF D0 EB 53 8B 42 0C 51 8B CE F3 0F 11 04 24 FF D0 8B 4E 04 F3 0F 10 49 7C F3 0F 10 44 24 10 0F 2F C8 76 33 F3 0F 10 4C 24 14 0F 2F C8 76 28 8B 4E 48 8B 15 @16311804 8B 42 10 83 C1 04 E8 AF D0 20 00 84 C0 74 10 F3 0F 10 44 24 10 F3 0F 11 44 24 14 89 74 24 1C 8B 47 14 2B 47 10 43 C1 F8 02 3B D8 0F 82 3C FF FF FF 83 44 24 28 04 FF 4C 24 18 0F 85 0C FF FF FF 8B 44 24 1C 85 C0 74 1E 5F 5E 5D 5B 83 C4 10 89 44 24 08 8B 4C 24 04 81 C1 98 00 00 00 89 4C 24 04 E9 A4 9C 34 00 5F 5E 5D 5B 83 C4 10 C2 08 00 CC CC",
            ),
            // the game's picture test, which names what the box is: its lowest and highest corner
            (
                5650128,
                "51 F3 0F 10 69 08 F3 0F 10 51 0C F3 0F 10 19 F3 0F 10 B0 2C 05 00 00 F3 0F 10 41 10 F3 0F 10",
            ),
            // the clue controller's choice and the HunterMate's tests of it: its distance from the camera (offset 344 of the HunterMate)
            (
                758610,
                "A1 @16311872 85 C0 75 0D 68 @10762532 E8 3B 68 3D 00 83 C4 04 8B 40 2C 8B B8 20 01 00 00 85 FF 74 7C F3 0F 10 05 @10666088 F3 0F 5C 47 14 F3 0F 59 05 @10676092 F3 0F 10 4F 10 F3 0F 59 0D @10676092 F3 0F 5C 0D @11103000 8B",
            ),
        ],
    };

    /// The size of the page: the numbers and the routines.
    pub const SIZE: usize = CODE as usize + 672;

    /// The page at `page` for an image loaded at `image`: the numbers, then the routines.
    pub fn page(&self, image: u32, page: u32) -> Vec<u8> {
        let mut bytes = vec![0; CODE as usize];
        // one, a half, one less the cosine of 15 degrees, a record's place to metres (times, minus), the water's height
        let numbers: [f32; 6] = [1.0, 0.5, 0.034_074_17, 32768.0, 16384.0, 200.0];
        for (at, value) in numbers.iter().enumerate() {
            bytes[at * 4..at * 4 + 4].copy_from_slice(&value.to_le_bytes());
        }
        bytes.extend(self.code(image, page));
        bytes
    }

    /// The loop's routine (`esi` the collectable, `ebp` the camera's place, on the stack the best number so far at 20 and the found collectable at 28) keeps in the best number one less the cosine of the angle from the
    /// middle of the picture to the middle of the collectable's box. The end's routine leaves what was found to the game's report, or goes to the function's end with nothing: with no collectable, with a waiting call and
    /// the collectable over 15 degrees off, or with a spawned track of the clue update's choice within the HunterMate's reach nearer the middle. While the loop's place does not jump here, it reports all as before.
    fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let at = |n: u32| d(page.wrapping_add(n));
        let of = |n: u32| d(image.wrapping_add(n));
        // a call or jump into the game, `from` bytes into the routines
        let to = |from: u32, target: u32| {
            rel(
                page.wrapping_add(CODE + from),
                5,
                image.wrapping_add(target),
            )
        };
        [
&h("A1")[..],
&of(16311804),
&h("8B40108B4E4883EC0CF30F104104F30F584110F30F5905"),
&at(4),
&h("F30F110424F30F104108F30F584114F30F5905"),
&at(4),
&h("F30F11442404F30F10410CF30F584118F30F5905"),
&at(4),
&h("F30F1144240889E2E81D00000083C40CF30F104C24140F2FC8760AF30F114424148974241CE9"),
&to(116, 3499573),
&h("F30F100AF30F5C8858020000F30F105204F30F5C905C020000F30F105A08F30F5C98600200000F28C1F30F5980480200000F28E2F30F59A04C020000F30F58C40F28E3F30F59A050020000F30F58C4F30F59C9F30F59D2F30F59DBF30F58CAF30F58CBF30F51C9F30F5EC1F30F5805"),
&at(0),
&h("C38B44241C85C00F84A201000089C6803D"),
&of(3499522),
&h("E90F858901000031FF8B0D"),
&of(16311816),
&h("85C90F84790100008B41583B415C0F846D0100008B0085C00F84630100008B80F415000085C00F84550100008B804404000085C00F84470100008B784085FF0F843C01000080BF1C070000007413F30F104424140F2F05"),
&at(8),
&h("0F872A010000A1"),
&of(16311872),
&h("85C00F84130100008B402C85C00F84080100008B982001000085DB0F84FA000000F64308040F84F000000083EC10F30F104310F30F5905"),
&at(12),
&h("F30F5C05"),
&at(16),
&h("F30F110424F30F1015"),
&at(0),
&h("F30F5C5314F30F5915"),
&at(12),
&h("F30F5C15"),
&at(16),
&h("F30F11542408F30F5C4500F30F5C5508F30F59C0F30F59D2F30F58C2F30F108F58010000F30F59C90F2FC80F86820000008B3D"),
&of(16311804),
&h("8B7F108B4B588B535C39D174218B0185C074125289C289F8E84AFEFFFF5A0F2F442424726183C10839D175E1EB4E8B433C83B84C01000007750AF30F1005"),
&at(20),
&h("EB2280BB8400000000740AF30F108388000000EB0FFF35"),
&of(16311876),
&h("8D442404E8"),
&to(627, 5355808),
&h("F30F1144240489E289F8E8F2FDFFFF0F2F442424720A83C41089F0E9"),
&to(659, 3499614),
&h("83C410E9"),
&to(667, 3499644),
        ]
        .concat()
    }

    /// Checks every place and `track_pick`'s jump, then writes the page, the end's jump and the loop's jump; nothing is written unless every check passed.
    pub fn apply(&self, game: &mut impl Game) -> Outcome {
        let image = game.image();
        if image == 0 {
            return Err("the game's memory could not be read".into());
        }
        check_all(game, image, self.checks)?;
        let picked = game.read(image.wrapping_add(TrackPick::KNOWN.site), 1);
        if picked.is_none_or(|now| now != [0xE9]) {
            return Err("the track pick patch is not applied".into());
        }
        let page = game.allocate(Self::SIZE, false);
        if page == 0 {
            return Err("no memory could be allocated in the game".into());
        }
        if !game.write(page, &self.page(image, page)) {
            return Err("the routine could not be written".into());
        }
        let jump = |from: u32, to: u32, length: usize| {
            let mut bytes = vec![0x90; length];
            bytes[0] = 0xE9;
            bytes[1..5].copy_from_slice(&rel(from, 5, to));
            bytes
        };
        let start = page.wrapping_add(CODE);
        // the end first: it reports all as before while the loop's place is the game's
        let report = image.wrapping_add(self.report);
        if !game.write(report, &jump(report, start.wrapping_add(REPORT), 8)) {
            return Err(
                "the jump at the loop's end could not be written; the write before it is harmless"
                    .into(),
            );
        }
        let choice = image.wrapping_add(self.choice);
        if game.write(choice, &jump(choice, start, 51)) {
            Ok(())
        } else {
            Err(
                "the jump in the loop could not be written; the writes before it are harmless"
                    .into(),
            )
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};
    use crate::game::expect;
    use iced_x86::{Decoder, DecoderOptions, OpKind};

    const KNOWN: CollectablePick = CollectablePick::KNOWN;
    const IMAGE_SIZE: usize = 11_000_000;

    fn game() -> FakeGame {
        let mut memory = vec![0u8; IMAGE_SIZE];
        for (at, expected) in KNOWN.checks {
            let bytes = expect(expected, IMAGE);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
        memory[TrackPick::KNOWN.site as usize] = 0xE9;
        FakeGame::new(IMAGE, memory)
    }

    fn jump(from: u32, to: u32, length: usize) -> Vec<u8> {
        let mut bytes = vec![0x90; length];
        bytes[0] = 0xE9;
        bytes[1..5].copy_from_slice(&rel(from, 5, to));
        bytes
    }

    #[test]
    fn on_the_expected_bytes_the_page_then_the_ends_jump_then_the_loops_are_written() {
        let mut game = game();
        assert_eq!(Ok(()), KNOWN.apply(&mut game));
        assert_eq!(CollectablePick::SIZE, game.allocated);
        assert!(!game.last_writable);
        assert_eq!(
            vec![
                (PAGE, KNOWN.page(IMAGE, PAGE)),
                (
                    IMAGE + KNOWN.report,
                    jump(IMAGE + KNOWN.report, PAGE + CODE + REPORT, 8)
                ),
                (
                    IMAGE + KNOWN.choice,
                    jump(IMAGE + KNOWN.choice, PAGE + CODE, 51)
                ),
            ],
            game.writes
        );
    }

    #[test]
    fn without_the_track_pick_patch_nothing_is_written() {
        let mut game = game();
        game.memory[TrackPick::KNOWN.site as usize] = 0x0F;
        assert_eq!(
            Err("the track pick patch is not applied".to_string()),
            KNOWN.apply(&mut game)
        );
        assert!(game.writes.is_empty());
    }

    #[test]
    fn every_instruction_decodes_and_jumps_stay_inside_or_reach_the_game() {
        let page = KNOWN.page(IMAGE, PAGE);
        let code = &page[CODE as usize..];
        let mut decoder = Decoder::with_ip(32, code, u64::from(PAGE + CODE), DecoderOptions::NONE);
        let mut outside = Vec::new();
        while decoder.can_decode() {
            let instruction = decoder.decode();
            assert!(!instruction.is_invalid());
            if instruction.op0_kind() == OpKind::NearBranch32 {
                let target = instruction.near_branch_target() as u32;
                if !(PAGE + CODE..PAGE + CollectablePick::SIZE as u32).contains(&target) {
                    outside.push(target - IMAGE);
                }
            }
        }
        // back into the loop, the ground's height, the report and the function's end
        assert_eq!(vec![3499573, 5355808, 3499614, 3499644], outside);
    }

    #[test]
    fn any_other_byte_at_a_checked_place_means_no_write() {
        for (n, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for i in 0..expect(expected, IMAGE).len() {
                let mut game = game();
                game.memory[*at as usize + i] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
            }
        }
    }

    #[test]
    fn a_second_application_writes_nothing_and_a_refused_write_stops_there() {
        let mut first = game();
        assert_eq!(Ok(()), KNOWN.apply(&mut first));
        assert!(KNOWN.apply(&mut first).is_err());
        assert_eq!(3, first.writes.len());
        for refused in 0..3 {
            let mut game = game();
            game.refused = Some(refused);
            assert!(KNOWN.apply(&mut game).is_err());
            assert_eq!(refused + 1, game.writes.len());
        }
    }

    /// The routines themselves, run as the machine code they are: an image of zeroes holds the game's globals, a flat ground and the ways back.
    #[cfg(all(windows, target_arch = "x86"))]
    mod run {
        use super::*;
        use windows_sys::Win32::System::Memory::{
            MEM_COMMIT, MEM_RELEASE, MEM_RESERVE, PAGE_EXECUTE_READWRITE, VirtualAlloc, VirtualFree,
        };

        const SPAN: usize = 0x00F9_0000;
        const LOOP: u32 = 0x1000;
        const END: u32 = 0x1100;

        struct Pages(*mut u8);

        impl Pages {
            fn new(size: usize) -> Self {
                let at = unsafe {
                    VirtualAlloc(
                        std::ptr::null(),
                        size,
                        MEM_COMMIT | MEM_RESERVE,
                        PAGE_EXECUTE_READWRITE,
                    )
                };
                assert!(!at.is_null());
                Self(at.cast())
            }
            fn put(&self, at: u32, bytes: &[u8]) {
                unsafe {
                    std::ptr::copy_nonoverlapping(
                        bytes.as_ptr(),
                        self.0.add(at as usize),
                        bytes.len(),
                    )
                }
            }
            fn address(&self) -> u32 {
                self.0 as u32
            }
        }

        impl Drop for Pages {
            fn drop(&mut self) {
                unsafe { VirtualFree(self.0.cast(), 0, MEM_RELEASE) };
            }
        }

        fn address(words: &[u32]) -> u32 {
            words.as_ptr() as u32
        }

        struct Dice(u64);

        impl Dice {
            fn below(&mut self, n: u32) -> u32 {
                self.0 ^= self.0 << 13;
                self.0 ^= self.0 >> 7;
                self.0 ^= self.0 << 17;
                (self.0 % u64::from(n)) as u32
            }
            fn between(&mut self, low: f32, high: f32) -> f32 {
                low + (high - low) * self.below(1 << 20) as f32 / (1 << 20) as f32
            }
        }

        #[test]
        fn what_is_reported_is_what_the_rule_takes_in_3000_random_views() {
            let image = Pages::new(SPAN);
            let page = Pages::new(CollectablePick::SIZE);
            page.put(0, &KNOWN.page(image.address(), page.address()));
            // the ground's height: (x + z) / 10000 of the point in eax; the other volatile registers spoiled
            image.put(0x2000, &1e-4f32.to_le_bytes());
            image.put(
                5355808,
                &[
                    &h("F3 0F 10 00 F3 0F 58 40 08 F3 0F 59 05")[..],
                    &d(image.address() + 0x2000),
                    &h("31 C9 31 D2 0F 57 C9 0F 57 D2 0F 57 DB 0F 57 E4 0F 57 ED C2 04 00"),
                ]
                .concat(),
            );
            // the ways back: the loop's (0x2004 = 1), the report's (the found collectable to 0x2008) and the end's (0x2008 = 0); each restores the caller's stack, kept at 0x200C
            let out = |store: Vec<u8>| {
                [
                    store,
                    [
                        &h("8B 25")[..],
                        &d(image.address() + 0x200C),
                        &h("5F 5E 5D 5B C3"),
                    ]
                    .concat(),
                ]
                .concat()
            };
            image.put(3499573, &out(vec![]));
            image.put(
                3499614,
                &out([&h("A3")[..], &d(image.address() + 0x2008)].concat()),
            );
            image.put(
                3499644,
                &out([
                    &h("C7 05")[..],
                    &d(image.address() + 0x2008),
                    &h("00 00 00 00"),
                ]
                .concat()),
            );
            // (collectable, camera's place, best, found) for the loop's routine; (camera's place, best, found) for the end's: the function's stack as the routines find it
            let enter = |to: u32| {
                [
                    &h("53 55 56 57 89 25")[..],
                    &d(image.address() + 0x200C),
                    &h("8B 74 24 14 8B 6C 24 18 8B 44 24 1C 8B 4C 24 20 83 EC 30 89 44 24 14 89 4C 24 1C B8"),
                    &d(to),
                    &h("FF E0"),
                ]
                .concat()
            };
            image.put(LOOP, &enter(page.address() + CODE));
            // the loop's way back writes the two stack slots out before it returns
            image.put(
                3499573,
                &out([
                    &h("8B 44 24 14 A3")[..],
                    &d(image.address() + 0x2010),
                    &h("8B 44 24 1C A3"),
                    &d(image.address() + 0x2014),
                ]
                .concat()),
            );
            image.put(END, &enter(page.address() + CODE + REPORT));
            let keep: extern "C" fn(u32, u32, u32, u32) =
                unsafe { std::mem::transmute(image.0.add(LOOP as usize)) };
            let report: extern "C" fn(u32, u32, u32, u32) =
                unsafe { std::mem::transmute(image.0.add(END as usize)) };
            let word = |at: u32| unsafe { image.0.add(at as usize).cast::<u32>().read() };

            let mut camera = vec![0u32; 0x270 / 4];
            let camera_manager = [0, 0, 0, 0, address(&camera)];
            image.put(16311804, &d(address(&camera_manager)));
            let mut players = vec![0u32; 1];
            let mut characters = vec![0u32; 0x60 / 4];
            let mut player = vec![0u32; 0x1600 / 4];
            let mut holder = vec![0u32; 0x448 / 4];
            let mut slot = vec![0u32; 0x44 / 4];
            let mut mate = vec![0u32; 0x720 / 4];
            players[0] = address(&player);
            characters[0x58 / 4] = address(&players);
            characters[0x5C / 4] = address(&players) + 4;
            image.put(16311816, &d(address(&characters)));
            image.put(16311876, &d(1));
            player[0x15F4 / 4] = address(&holder);
            holder[0x444 / 4] = address(&slot);
            slot[0x40 / 4] = address(&mate);
            mate[0x158 / 4] = 3.0f32.to_bits();
            let mut clues = vec![0u32; 0x124 / 4];
            let mut owner = vec![0u32; 0x30 / 4];
            owner[0x2C / 4] = address(&clues);
            image.put(16311872, &d(address(&owner)));
            let mut kind = vec![0u32; 0x150 / 4];
            let mut record = vec![0u32; 0xA4 / 4];
            let mut mark = vec![0u32; 3];
            let mut list = [address(&mark), 0];
            // the loop's jump is in place
            image.put(3499522, &[0xE9]);

            let mut dice = Dice(2545);
            let (mut none, mut call, mut track, mut taken) = (0, 0, 0, 0);
            for view in 0..3000 {
                let eye = [
                    dice.between(5991.0, 6009.0),
                    dice.between(1.0, 3.0),
                    dice.between(-4009.0, -3991.0),
                ];
                let (yaw, pitch) = (
                    dice.between(0.0, std::f32::consts::TAU),
                    dice.between(-1.4, 0.4),
                );
                let forward = [
                    yaw.sin() * pitch.cos(),
                    pitch.sin(),
                    yaw.cos() * pitch.cos(),
                ];
                for i in 0..3 {
                    camera[0x248 / 4 + i] = (-forward[i]).to_bits();
                    camera[0x258 / 4 + i] = eye[i].to_bits();
                }
                let measure = |point: [f32; 3]| {
                    let to = [point[0] - eye[0], point[1] - eye[1], point[2] - eye[2]];
                    let along: f32 = (0..3).map(|k| to[k] * forward[k]).sum();
                    1.0 - along / to.iter().map(|a| a * a).sum::<f32>().sqrt()
                };
                let near = |dice: &mut Dice| {
                    [
                        eye[0] + dice.between(-4.0, 4.0),
                        dice.between(0.0, 1.0),
                        eye[2] + dice.between(-4.0, 4.0),
                    ]
                };
                // the collectables, one by one through the loop's routine
                let (mut best, mut found) = (f32::MAX.to_bits(), 0u32);
                let mut want = (f32::MAX, 0u32);
                let count = dice.below(4);
                for n in 1..=count {
                    let middle = near(&mut dice);
                    let mut bounds = [0.0f32; 7];
                    for i in 0..3 {
                        let half = dice.between(0.0, 0.5);
                        bounds[1 + i] = middle[i] - half;
                        bounds[4 + i] = middle[i] + half;
                    }
                    let mut thing = [0u32; 0x4C / 4];
                    thing[0x48 / 4] = bounds.as_ptr() as u32;
                    unsafe { image.0.add(0x2010).cast::<u64>().write_unaligned(0) };
                    keep(address(&thing), address(&camera[0x258 / 4..]), best, found);
                    let rank = measure([0, 1, 2].map(|i| (bounds[1 + i] + bounds[4 + i]) * 0.5));
                    if rank < want.0 {
                        assert_eq!(
                            address(&thing),
                            word(0x2014),
                            "view {view}: collectable {n}"
                        );
                        want = (rank, address(&thing));
                    }
                    best = word(0x2010);
                    found = word(0x2014);
                }
                assert_eq!(want.1, found, "view {view}");
                // a waiting call and a track of the clue update's choice
                let waiting = dice.below(3) == 0;
                mate[0x71C / 4] = u32::from(waiting);
                let place = near(&mut dice);
                let (spawned, marked, water, raised) = (
                    dice.below(8) != 0,
                    dice.below(3) != 0,
                    dice.below(8) == 0,
                    dice.below(6) == 0,
                );
                let chosen = dice.below(4) != 0;
                kind[0x14C / 4] = if water { 7 } else { 0 };
                record[8 / 4] = if spawned { 5 } else { 1 };
                record[0x10 / 4] = ((place[0] + 16384.0) / 32768.0).to_bits();
                record[0x14 / 4] = (1.0 - (place[2] + 16384.0) / 32768.0).to_bits();
                record[0x3C / 4] = address(&kind);
                record[0x84 / 4] = u32::from(raised);
                record[0x88 / 4] = 2.5f32.to_bits();
                let at = near(&mut dice);
                for i in 0..3 {
                    mark[i] = at[i].to_bits();
                }
                list[0] = address(&mark);
                record[0x58 / 4] = list.as_ptr() as u32;
                record[0x5C / 4] = list.as_ptr() as u32 + if marked { 8 } else { 0 };
                clues[0x120 / 4] = if chosen { address(&record) } else { 0 };
                // the record's place as the routine reads it back
                let back = [
                    f32::from_bits(record[0x10 / 4]) * 32768.0 - 16384.0,
                    (1.0 - f32::from_bits(record[0x14 / 4])) * 32768.0 - 16384.0,
                ];
                let reach = (back[0] - eye[0]).powi(2) + (back[1] - eye[2]).powi(2);
                let height = if water {
                    200.0
                } else if raised {
                    2.5
                } else {
                    (back[0] + back[1]) * 1e-4
                };
                let point = if marked {
                    at
                } else {
                    [back[0], height, back[1]]
                };
                let of_track = measure(point);
                // a hair from a limit may come out either way
                if (reach - 9.0).abs() < 0.01
                    || (want.0 - of_track).abs() < 2e-5
                    || (want.0 - 0.034_074_17).abs() < 2e-5
                {
                    continue;
                }
                let expected = if found == 0 {
                    none += 1;
                    0
                } else if waiting && want.0 > 0.034_074_17 {
                    call += 1;
                    0
                } else if chosen && spawned && reach < 9.0 && of_track < want.0 {
                    track += 1;
                    0
                } else {
                    taken += 1;
                    found
                };
                image.put(0x2008, &d(1));
                report(0, address(&camera[0x258 / 4..]), best, found);
                assert_eq!(expected, word(0x2008), "view {view}");
            }
            assert!(
                none > 300 && call > 200 && track > 100 && taken > 500,
                "{none} {call} {track} {taken}"
            );
        }
    }
}
