use crate::game::{Game, Outcome, check_all, d, h, rel};

/// The game draws all marks on the ground (tracks, blood, beds) from 15 buffers, one per picture, and a mark whose picture has no buffer takes one over: the buffer whose newest mark has the least life left, but only among those with
/// less than 666 s, else always the first one. All marks of the buffer taken over are cleared. A clue's marks get 15 hours of life, so once 15 pictures were shown in a hunt, every further picture took the first buffer: two tracks
/// near each other whose pictures came late (a wounded animal's blood beside another animal's footprints) cleared each other for the rest of the hunt, each drawn again by the lost track patch only to clear the other (#2401).
/// A jump at the end of the game's search now leads to a routine that picks the buffer whose nearest track is farthest from the camera. A buffer without a drawn track or a living effect comes before all others, the one with the least life left first.
/// A track of a wounded animal, or of the animal the local player follows, counts as nearer than every other (the same rank as in `track_jam`), so the tracks a hunter follows are not left out for nearer ones.
/// A mark whose track is not nearer than the nearest one of every buffer takes none: it gets the number the game's drawing skips and [`RETRY`] seconds of life, after which its track counts as lost and the lost track patch tries it again.
/// With it the tracks of 15 pictures are always drawn: the wounded and followed ones, then the nearest.
/// The new track and the drawn ones are measured the same way: the place of the track itself and its rank, never the places of its marks. A track that took a buffer comes before all tracks it cleared, so none of them can take the buffer back
/// while the player and the ranks stay as they are. (A mark can lie farther away than its track. With marks on one side of the comparison, two equally far tracks could still clear each other in turn.)
/// All marks of a track have one picture (true of all 154 sets of marks in the game's data), so all its marks get a buffer or none does, and no mark stays behind when the track is tried again.
/// The places and ranks are read from all of the game's clue records each time, not from its list of drawn clues, which holds only 256.
/// Only a track's marks are tried again: the mark of a shot in the ground or of another effect that got no buffer is never drawn, also when the player walks up to it. That takes 15 pictures with living marks nearer than the shot.
/// Without `lost_track` (left out with `skip_patches`) a left-out track is not tried again either: the game deletes it for good after [`RETRY`] seconds, as it deletes every track whose marks were cleared.
/// A left-out track counts as drawn: its red hint grows and vanishes about every [`RETRY`] seconds with no print.
/// The routine runs only when a new mark's picture has no buffer, reads the 200 marks of effects and the clue records once, keeps its numbers on the stack, writes nothing but the new mark's life and changes only registers the game's function has
/// saved or sets again.
/// Marks on models (bullet holes in wood) share the buffers through a search of their own with the same 666 s; it is left as it is: such a shot can clear the first buffer's marks once, and they come back with a buffer of their own.
/// Every value is checked before anything is written, the routine's page is written before the jump.
#[derive(Debug, Clone, Copy)]
pub struct TrackPictures {
    /// Offset of the 5 bytes that go on with the search; they become the jump to the routine.
    pub site: u32,
    /// Offset of the search's next step.
    pub next: u32,
    /// Offset of the code that gives the new mark the chosen buffer and clears that buffer's marks.
    pub take: u32,
    /// Offset of the function's end.
    pub leave: u32,
    /// Offset of the pointer that leads to the camera.
    pub camera: u32,
    /// Offset of the pointer that leads to the clue manager.
    pub reserve: u32,
    /// Offset of the game's character manager pointer (its first player is the local one).
    pub characters: u32,
    pub checks: &'static [(u32, &'static str)],
}

/// How long a mark without a buffer lives, in seconds. Shorter, and its red hint restarts more often; longer, and its track appears later when the player walks up to it.
const RETRY: f32 = 2.0;
/// The page: the routine's numbers, then the routine at this offset.
const CODE: u32 = 16;
/// Taken off a squared distance with a rank: more than any distance at which marks are drawn.
const FIRST: f32 = 1e6;

impl TrackPictures {
    pub const KNOWN: Self = Self {
        site: 4415024,
        next: 4414944,
        take: 4415040,
        leave: 4415266,
        camera: 16311804,
        reserve: 16311872,
        characters: 16311816,
        checks: &[
            // the whole search for a buffer: its frame, the buffers (316 bytes each, the life at 296), the marks (800 of 352 bytes at 64: buffer numbers at 236, life at 276, kind at 285) and its end
            (
                4414896,
                "83 EC 08 F3 0F 10 05 @11103276 53 8B 5C 24 18 55 56 8B 74 24 1C 33 ED 57 F3 0F 11 44 24 14 89 6C 24 10 C6 44 24 24 01 81 C6 28 01 00 00 8B FF 83 7E 0C 00 75 2A 83 BB E4 00 00 00 00 74 21 8B 4E F8 8B 01 8B 50 50 FF D2 8B 10 8B BB E4 00 00 00 8B C8 8B 42 0C 6A 00 FF D0 8B 08 3B 0F 74 27 F3 0F 10 06 F3 0F 10 4C 24 14 0F 2F C8 76 0A F3 0F 11 44 24 14 89 6C 24 10 45 81 C6 3C 01 00 00 83 FD 0F 7C AB EB 09 89 6C 24 10 C6 44 24 24 00 8B 6C 24 10 D9 83 14 01 00 00 69 ED 3C 01 00 00 03 6C 24 20 D9 9D 28 01 00 00 8B 8B A0 00 00 00 89 8D 34 01 00 00 8B BB E4 00 00 00 85 FF 74 43 8B B5 20 01 00 00 8B 56 10 8B 42 08 83 C6 10 57 6A 00 8B CE FF D0 8B 16 8B 52 08 8D 47 08 50 6A 01 8B CE FF D2 8B 06 8B 50 08 8D 4F 10 51 6A 02 8B CE FF D2 8B 06 8B 50 08 83 C7 18 57 6A 03 8B CE FF D2 80 7C 24 24 00 C7 85 38 01 00 00 00 00 00 00 74 5E 8B 54 24 1C 0F 57 C0 81 C2 2C 01 00 00 C7 44 24 20 20 03 00 00 8D A4 24 00 00 00 00 8A 42 31 3A 83 1D 01 00 00 75 2B 8B 4A 04 2B 0A B8 00 00 00 00 74 1F 8B 32 8D A4 24 00 00 00 00 0F B6 3C 06 3B 7C 24 10 74 07 40 3B C1 72 F1 EB 05 F3 0F 11 42 28 81 C2 60 01 00 00 FF 4C 24 20 75 BE 8B 44 24 10 5F 5E 5D 5B 83 C4 08 C2 0C 00",
            ),
            // a new mark's distance to the camera: the camera's place is at 88
            (
                4099530,
                "A1 @16311804 8B 4C 24 28 8B 40 10 F3 0F 10 41 08 F3 0F 10 09 F3 0F 5C 48 58 F3 0F 5C 40 60",
            ),
            // the mark's place in the list, then its life and its position (at 0)
            (4099612, "69 C0 60 01 00 00 8D 7C 38 40 57"),
            (
                4099644,
                "D9 46 40 80 A7 1C 01 00 00 FE D9 9F 14 01 00 00 0F B6 56 4C 88 97 20 01 00 00 F3 0F 7E 01 66 0F D6 07 8B 49 08 89 4F 08",
            ),
            // the drawing skips a buffer number of 15 or more
            (
                4413920,
                "8B 8F EC 00 00 00 8A 04 08 3C 0F 0F 83 80 03 00 00",
            ),
            // a clue's marks have the places 200 to 799 of the list, the marks of effects 0 to 199: the kind is 1 for a clue
            (
                2684548,
                "6A 01 8D 4C 24 2C 51 8D 54 24 60 52 8B 54 24 28 8D 4C 24 40 51 52 83 C0 1C E8 FE 96 15 00",
            ),
            (
                4103759,
                "89 5C 24 10 74 12 48 75 1D BE C8 00 00 00 C7 44 24 10 20 03 00 00 EB 0A 33 F6 C7 44 24 10 C8 00 00 00",
            ),
            // the clue manager
            (
                758610,
                "A1 @16311872 85 C0 75 0D 68 @10762532 E8 3B 68 3D 00 83 C4 04 8B 40 2C 8B B8 20 01 00 00 85 FF",
            ),
            // the clue update's next record (164 bytes), its place on the map in parts of 32768 m, and the drawing of that record
            (
                2674621,
                "8B 85 24 01 00 00 39 44 24 34 0F 8D 9F 02 00 00 B9 01 00 00 00 01 4C 24 34 01 8D 2C 01 00 00 39 85 2C 01 00 00 7C 06 89 9D 2C 01 00 00 8B B5 2C 01 00 00 69 F6 A4 00 00 00 03 B5 18 01 00 00 84 4E 08 0F 84 0B 02 00 00",
            ),
            (
                2674780,
                "8B 44 24 44 F3 0F 11 4E 34 F3 0F 10 48 04 F3 0F 10 00 F3 0F 5C 46 10 F3 0F 5C 4E 14 F3 0F 59 C0 F3 0F 59 C9 F3 0F 58 C1 F3 0F 59 05 @11105316",
            ),
            (2674907, "F6 46 08 04 75 0D 56 8B CD E8 B7 03 00 00"),
            // a clue is marked as drawn (4 at 8) once all its marks are made
            (2678211, "83 4D 08 04 8B D5 E8 52 F6 FF FF"),
            // the record's animal, where a wounded one notes its first blood (zero until it bled), the local player and the animal he follows
            (2683892, "8B 75 08 8B 44 19 5C F3 0F 7E 40 4C 8B 56 38"),
            (
                2455244,
                "8B 57 08 8B 74 24 1C 8B 4C 24 30 83 C7 08 89 96 34 12 00 00",
            ),
            (
                2682084,
                "A1 @16311816 3B C5 75 0D 68 @10762532 E8 A9 0E 20 00 83 C4 04 8B 48 5C 2B 48 58 33 FF C1",
            ),
            (2682270, "8B 89 E4 19 00 00 85 C9"),
            // a clue's marks with their ids, and the mark's own id (at 328)
            (
                2513689,
                "8B 4E 5C 53 57 8B 7E 58 2B CF C1 F9 03 33 C0 85 C9 74 21 8D 64 24 00 83 3C C7 00 74 12 8B 1C C7 8B 9B 48 01 00 00 3B 5C C7 04",
            ),
        ],
    };

    /// The size of the page: the numbers and the routine.
    pub const SIZE: usize = CODE as usize + 520;

    /// The page at `page` for an image loaded at `image`. 0 [`FIRST`], 4 and 8 the numbers that turn a place on the map into metres, then the routine.
    pub fn page(&self, image: u32, page: u32) -> Vec<u8> {
        let mut bytes = Vec::new();
        for number in [FIRST, 32768.0, 16384.0] {
            bytes.extend(number.to_le_bytes());
        }
        bytes.resize(CODE as usize, 0);
        bytes.extend(self.code(image, page));
        bytes
    }

    /// The routine. On entry: ebx the new mark, ebp the number of the buffer the search is at; on the stack 16 the chosen buffer, 28 the decal manager (its marks start at 64), 32 the buffers.
    fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let at = |n: u32| d(page.wrapping_add(n));
        let global = |n: u32| d(image.wrapping_add(n));
        let to = |at: u32, len: u32, target: u32| {
            rel(
                page.wrapping_add(CODE + at),
                len,
                image.wrapping_add(target),
            )
        };
        [
            // fewer than 15 buffers looked at: on with the search
            &h("83 FD 0F 0F 8C")[..],
            &to(3, 6, self.next),
            // edi = the camera, esi = the first mark; a distance for each of the 15 buffers on the stack, all as far as can be
            &h("8B 3D"),
            &global(self.camera),
            &h("8B 7F 10 8B 74 24 1C 83 C6 40 6A 0F 59 83 EC 3C C7 44 8C FC FF FF 7F 7F 49 75 F5"),
            // the list's first 200 marks (effects): each of the new mark's kind that is alive, by its own place
            &h("B9 C8 00 00 00 8A 86 1D 01 00 00 3A 83 1D 01 00 00 75 17 83 BE 14 01 00 00 00 7E 0E E8 3B 01 00 00 89 F0 51 E8 04 01 00 00 59 81 C6 60 01 00 00 49 75 D2"),
            // each drawn clue: its distance, for the buffers of all marks that are still its own and alive
            &h("8B 15"),
            &global(self.reserve),
            &h("85 D2 74 57 8B 52 2C 85 D2 74 50 8B B2 18 01 00 00 8B 8A 24 01 00 00 49 78 41 F6 46 08 04 74 33 E8 09 01 00 00 51 8B 4E 58 3B 4E 5C 74 24 8B 01 8B 51 04 83 C1 08 85 C0 74 EF 3B 90 48 01 00 00 75 E7 83 B8 14 01 00 00 00 7E DE E8 A4 00 00 00 EB D7 59 81 C6 A4 00 00 00 EB BC"),
            // eax = the buffer with the largest distance, xmm3 = that distance; of equal ones the one with the least life left
            &h("8B 74 24 5C 81 C6 28 01 00 00 31 C0 F3 0F 10 1C 24 F3 0F 10 16 6A 01 59 81 C6 3C 01 00 00 F3 0F 10 04 8C 0F 2F C3 72 10 77 05 0F 2F 16 76 09 89 C8 0F 28 D8 F3 0F 10 16 41 83 F9 0F 72 DA 83 C4 3C 89 44 24 10"),
            // the new mark's distance: that of the clue the game is at, for an effect's mark its own
            &h("8B 44 24 1C 05 40 13 01 00 89 DE 39 C3 72 20 8B 15"),
            &global(self.reserve),
            &h("8B 52 2C 69 B2 2C 01 00 00 A4 00 00 00 03 B2 18 01 00 00 E8 61 00 00 00 EB 05 E8 4F 00 00 00"),
            // smaller than that of the buffer found: take that buffer over
            &h("0F 2F D8 0F 87"),
            &to(314, 6, self.take),
            // else no buffer, and a short life
            &h("C7 83 14 01 00 00"),
            &RETRY.to_le_bytes(),
            &h("C7 44 24 10 0F 00 00 00 E9"),
            &to(338, 5, self.leave),
            // puts the distance in xmm0 in for each buffer of the mark in eax that has a larger one
            &h("8B 90 F0 00 00 00 8B 80 EC 00 00 00 39 D0 0F 83 9C 00 00 00 0F B6 28 83 FD 0F 73 10 F3 0F 10 4C AC 08 F3 0F 5D C8 F3 0F 11 4C AC 08 40 EB DD"),
            // the distance of the mark in esi
            &h("F3 0F 10 06 F3 0F 10 56 08 EB 60"),
            // the distance of the clue in esi: its place in metres
            &h("F3 0F 10 0D"),
            &at(4),
            &h("F3 0F 10 15"),
            &at(8),
            &h("F3 0F 10 46 10 F3 0F 59 C1 F3 0F 5C C2 F3 0F 59 4E 14 F3 0F 5C D1 E8 35 00 00 00"),
            // nearer than every clue without rank when its animal bled or is the one the local player follows
            &h("8B 56 38 85 D2 74 44 83 BA 34 12 00 00 00 75 1C A1"),
            &global(self.characters),
            &h("85 C0 74 32 8B 68 58 3B 68 5C 74 2A 8B 45 00 3B 90 E4 19 00 00 75 1F F3 0F 5C 05"),
            &at(0),
            &h("C3"),
            // the squared distance to the camera, on the map
            &h("F3 0F 5C 47 58 F3 0F 5C 57 60 F3 0F 59 C0 F3 0F 59 D2 F3 0F 58 C2 C3"),
        ]
        .concat()
    }

    /// Checks every place, then writes the routine and the jump to it; nothing is written unless every check passed.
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
        if !game.write(page, &self.page(image, page)) {
            return Err("the routine could not be written".into());
        }
        let site = image.wrapping_add(self.site);
        if game.write(
            site,
            &[&h("E9")[..], &rel(site, 5, page.wrapping_add(CODE))].concat(),
        ) {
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

    const KNOWN: TrackPictures = TrackPictures::KNOWN;
    const IMAGE_SIZE: usize = 4_500_000;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0u8; IMAGE_SIZE];
        for (at, expected) in KNOWN.checks {
            let bytes = expect(expected, image);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(image, memory)
    }

    #[test]
    fn the_routine_then_the_jump_are_written_and_nothing_else() {
        for image in [IMAGE, 134217728] {
            let mut game = game(image);
            assert_eq!(Ok(()), KNOWN.apply(&mut game));
            assert_eq!(TrackPictures::SIZE, game.allocated);
            assert_eq!(TrackPictures::SIZE, KNOWN.page(image, PAGE).len());
            let jump = [&[233][..], &rel(image + KNOWN.site, 5, PAGE + CODE)].concat();
            assert_eq!(
                vec![(PAGE, KNOWN.page(image, PAGE)), (image + KNOWN.site, jump)],
                game.writes
            );
        }
    }

    #[test]
    fn any_other_value_in_a_checked_place_and_an_unknown_base_write_nothing() {
        for (n, (at, expected)) in KNOWN.checks.iter().enumerate() {
            for i in 0..expect(expected, IMAGE).len() {
                let mut game = game(IMAGE);
                let i = *at as usize + i;
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
        let mut unknown = FakeGame::new(0, vec![0; IMAGE_SIZE]);
        assert_eq!(
            Err("the game's memory could not be read".to_string()),
            KNOWN.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());
    }

    #[test]
    fn a_refused_write_leaves_the_games_code_as_it_was() {
        for (allowed, why) in [
            (0, "the routine could not be written"),
            (1, "the jump to the routine could not be written"),
        ] {
            let mut part = game(IMAGE);
            part.writes_allowed = allowed;
            assert_eq!(Err(why.to_string()), KNOWN.apply(&mut part));
            assert_eq!(game(IMAGE).memory, part.memory);
        }
    }

    /// The game's own search run as the machine code it is (the first check holds all of it), with and without the patch.
    #[cfg(all(windows, target_arch = "x86"))]
    mod run {
        use super::*;
        use windows_sys::Win32::System::Memory::{
            MEM_COMMIT, MEM_RELEASE, MEM_RESERVE, PAGE_EXECUTE_READWRITE, VirtualAlloc, VirtualFree,
        };

        const SEARCH: u32 = 4414896;
        /// Free places of the image for the test's own data: the marks' list, its buffers, the marks' buffer numbers, the pictures, the buffers' drawing objects and their code, the camera.
        const LIST: u32 = 0x10_0000;
        const BUFFERS: u32 = LIST + 281664;
        const NUMBERS: u32 = 0x18_0000;
        const PICTURES: u32 = 0x18_1000;
        const OBJECTS: u32 = 0x18_2000;
        const STUBS: u32 = 0x18_3000;
        const CAMERA: u32 = 0x18_4000;
        const ROUTINE: u32 = 0x18_5000;
        /// The pointers' way to the clues and to the player, the clues (track n has the record n + 300) and their marks, and the three animals: any, one that bled, the one the player follows.
        const GLOBALS: u32 = 0x18_6000;
        const CLUES: u32 = 0x20_0000;
        const FIRST_CLUE: u32 = 300;
        const CLUE_MARKS: u32 = 0x18_9000;
        const ANIMALS: u32 = 0x18_A000;
        const PLAYER: u32 = 0x19_0000;
        const ANY: u32 = 0;
        const BLED: u32 = 1;
        const FOLLOWED: u32 = 2;
        const LIFE: f32 = 54000.0;

        /// A hunt in which 15 pictures were shown and none of their marks is left: every buffer has a picture (1 to 15) and more than 666 s of life, the 5th the least.
        struct Hunt(*mut u8);

        impl Hunt {
            fn new(patched: bool) -> Self {
                let at = unsafe {
                    VirtualAlloc(
                        std::ptr::null(),
                        0xF9_0000,
                        MEM_COMMIT | MEM_RESERVE,
                        PAGE_EXECUTE_READWRITE,
                    )
                };
                assert!(!at.is_null());
                let hunt = Self(at.cast());
                let image = at as u32;
                hunt.put(SEARCH, &expect(KNOWN.checks[0].1, image));
                hunt.put(11103276, &666f32.to_le_bytes());
                if patched {
                    let page = image + ROUTINE;
                    hunt.put(ROUTINE, &KNOWN.page(image, page));
                    hunt.put(KNOWN.site, &[233]);
                    hunt.put(KNOWN.site + 1, &rel(image + KNOWN.site, 5, page + CODE));
                }
                hunt.put(KNOWN.camera, &d(image + CAMERA));
                hunt.put(CAMERA + 16, &d(image + CAMERA));
                // a buffer's object answers with its material, the material with its picture, and takes a new one (texture 0 only)
                hunt.put(STUBS, &h("8D 41 10 C3"));
                hunt.put(STUBS + 16, &h("8D 41 10 C2 04 00"));
                hunt.put(
                    STUBS + 32,
                    &h("83 7C 24 04 00 75 09 8B 44 24 08 8B 00 89 41 10 C2 08 00"),
                );
                hunt.put(STUBS + 0x100 + 0x50, &d(image + STUBS));
                hunt.put(STUBS + 0x200 + 8, &d(image + STUBS + 32));
                hunt.put(STUBS + 0x200 + 12, &d(image + STUBS + 16));
                for picture in 0..32 {
                    hunt.put(PICTURES + picture * 64, &d(picture));
                }
                for b in 0..15 {
                    let object = OBJECTS + b * 64;
                    hunt.put(object, &d(image + STUBS + 0x100));
                    hunt.put(object + 16, &d(image + STUBS + 0x200));
                    hunt.put(object + 32, &d(b + 1));
                    hunt.put(BUFFERS + b * 316 + 288, &d(image + object));
                    let life = if b == 4 { 53000.0 } else { 53100.0 + b as f32 };
                    hunt.put(BUFFERS + b * 316 + 296, &life.to_le_bytes());
                }
                hunt.put(KNOWN.reserve, &d(image + GLOBALS));
                hunt.put(GLOBALS + 44, &d(image + GLOBALS));
                hunt.put(GLOBALS + 280, &d(image + CLUES));
                // more drawn clues (all their marks gone) than the game's list of them holds come first
                hunt.put(GLOBALS + 292, &d(FIRST_CLUE + 32));
                for clue in 0..FIRST_CLUE {
                    hunt.put(CLUES + clue * 164 + 8, &[5]);
                }
                hunt.put(KNOWN.characters, &d(image + GLOBALS + 0x400));
                hunt.put(GLOBALS + 0x458, &d(image + GLOBALS + 0x500));
                hunt.put(GLOBALS + 0x45C, &d(image + GLOBALS + 0x504));
                hunt.put(GLOBALS + 0x500, &d(image + PLAYER));
                hunt.put(PLAYER + 6628, &d(image + ANIMALS + FOLLOWED * 0x2000));
                hunt.put(ANIMALS + BLED * 0x2000 + 4660, &5f32.to_le_bytes());
                hunt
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
            /// Draws track `n` as the game does: three marks (places 200 + 3n on), 2 m behind the track's place, 2 m before it and at it. Returns their buffers.
            fn track(&self, n: u32, picture: u32, distance: f32, animal: u32) -> [u32; 3] {
                let marks = [[2.0, 0.0], [-2.0, 0.0], [0.0, 0.0]];
                self.track_with(n, picture, distance, animal, marks)
            }
            /// The same with the marks' places given: how far behind the track's place and how far beside it.
            fn track_with(
                &self,
                n: u32,
                picture: u32,
                distance: f32,
                animal: u32,
                places: [[f32; 2]; 3],
            ) -> [u32; 3] {
                let (image, index) = (self.0 as u32, FIRST_CLUE + n);
                let (clue, marks) = (CLUES + index * 164, CLUE_MARKS + n * 24);
                self.put(GLOBALS + 300, &d(index));
                self.put(clue + 8, &[1]);
                self.put(clue + 16, &((distance + 16384.0) / 32768.0).to_le_bytes());
                self.put(clue + 20, &0.5f32.to_le_bytes());
                self.put(clue + 56, &d(image + ANIMALS + animal * 0x2000));
                let buffers = [0, 1, 2].map(|i| {
                    let at = 200 + 3 * n + i;
                    let [behind, beside] = places[i as usize];
                    let buffer = self.mark(at, picture, [distance + behind, beside]);
                    self.put(marks + i * 8, &d(image + LIST + 64 + at * 352));
                    self.put(marks + i * 8 + 4, &d(at + 1));
                    buffer
                });
                self.put(clue + 88, &d(image + marks));
                self.put(clue + 92, &d(image + marks + 24));
                self.put(clue + 8, &[5]);
                buffers
            }
            /// Whether all marks of track `n` live on, or none does (a left-out track's short life is over at the next look); a track in parts is the fault.
            fn drawn(&self, n: u32) -> bool {
                let lives = [0, 1, 2].map(|i| self.life(200 + 3 * n + i) == LIFE);
                assert!(
                    lives == [true; 3] || lives == [false; 3],
                    "track {n} {lives:?}"
                );
                lives[0]
            }
            /// Draws mark `n` with a picture at a place seen from the camera: its data, the search, the number it answers. Returns the number.
            fn mark(&self, n: u32, picture: u32, [x, z]: [f32; 2]) -> u32 {
                let (image, mark, number) = (self.0 as u32, LIST + 64 + n * 352, NUMBERS + n * 4);
                self.put(mark, &x.to_le_bytes());
                self.put(mark + 8, &z.to_le_bytes());
                self.put(mark + 228, &d(image + PICTURES + picture * 64));
                self.put(mark + 236, &d(image + number));
                self.put(mark + 240, &d(image + number));
                self.put(mark + 276, &LIFE.to_le_bytes());
                self.put(mark + 328, &d(n + 1));
                let search: extern "stdcall" fn(u32, u32, u32) -> u32 =
                    unsafe { std::mem::transmute(self.0.add(SEARCH as usize)) };
                let buffer = search(image + LIST, image + BUFFERS, image + mark);
                self.put(number, &d(buffer));
                self.put(mark + 240, &d(image + number + 1));
                buffer
            }
            fn life(&self, n: u32) -> f32 {
                let at = (LIST + 64 + n * 352 + 276) as usize;
                unsafe { self.0.add(at).cast::<f32>().read_unaligned() }
            }
        }

        impl Drop for Hunt {
            fn drop(&mut self) {
                unsafe { VirtualFree(self.0.cast(), 0, MEM_RELEASE) };
            }
        }

        #[test]
        fn two_tracks_with_new_pictures_no_longer_clear_each_other() {
            // the game alone: the second takes the first one's buffer, and drawing the first again clears the second
            let game = Hunt::new(false);
            assert_eq!([0; 3], game.track(0, 20, 3.0, ANY));
            assert_eq!([0; 3], game.track(1, 21, 4.0, ANY));
            assert_eq!([false, true], [0, 1].map(|n| game.drawn(n)));
            game.track(0, 20, 3.0, ANY);
            assert_eq!([true, false], [0, 1].map(|n| game.drawn(n)));

            // with the patch each gets a buffer of its own, the one with the least life left first; one more track with a picture shares its buffer
            let hunt = Hunt::new(true);
            assert_eq!([4; 3], hunt.track(0, 20, 3.0, ANY));
            assert_eq!([0; 3], hunt.track(1, 21, 4.0, ANY));
            assert_eq!([4; 3], hunt.track(2, 20, 9.0, ANY));
            assert_eq!([true; 3], [0, 1, 2].map(|n| hunt.drawn(n)));
        }

        /// Twenty tracks, 1 m further each, drawn in a mixed order and again whenever they are not drawn; `rank` gives the animal of each. After the first round a drawn track stays drawn. Returns the drawn ones.
        fn twenty(hunt: &Hunt, rank: impl Fn(u32) -> u32) -> Vec<u32> {
            let mut before: Vec<u32> = Vec::new();
            for round in 0..30 {
                for n in (0..20).map(|i| (i * 7 + 13) % 20) {
                    if !hunt.drawn(n) {
                        hunt.track(n, 10 + n, 5.0 + n as f32, rank(n));
                    }
                }
                let drawn: Vec<u32> = (0..20).filter(|n| hunt.drawn(*n)).collect();
                assert!(round == 0 || drawn == before, "{before:?} {drawn:?}");
                before = drawn;
            }
            before
        }

        #[test]
        fn of_twenty_tracks_the_nearest_fifteen_stay_drawn_and_none_is_drawn_in_parts() {
            let hunt = Hunt::new(true);
            assert_eq!((0..15).collect::<Vec<_>>(), twenty(&hunt, |_| ANY));
            // left out: the number the drawing skips for all marks, and the short life after which it is tried again; its second mark alone is nearer than the 15th track
            assert_eq!([15; 3], hunt.track(15, 25, 20.0, ANY));
            assert_eq!([RETRY; 3], [0, 1, 2].map(|i| hunt.life(245 + i)));
            // the player walks up to it: it takes the buffer of the farthest one
            hunt.track(19, 29, 0.5, ANY);
            assert_eq!([true, false], [19, 14].map(|n| hunt.drawn(n)));
        }

        #[test]
        fn two_equally_far_tracks_with_marks_only_beside_them_do_not_take_turns() {
            let hunt = Hunt::new(true);
            for n in 0..14 {
                hunt.track(n, 10 + n, 1.0 + 0.1 * n as f32, ANY);
            }
            // no mark is as near as its track: 5 m and 5.05 m away, the marks 5.17 m and more
            let beside = [[0.0, 1.3], [0.0, -1.3], [0.0, 1.5]];
            let mut losses = 0;
            for _ in 0..30 {
                for (n, distance) in [(14, 5.0), (15, 5.05)] {
                    if !hunt.drawn(n) {
                        let was_drawn = hunt.drawn(29 - n);
                        hunt.track_with(n, 10 + n, distance, ANY, beside);
                        losses += u32::from(was_drawn && !hunt.drawn(29 - n));
                    }
                }
            }
            assert_eq!((0, true, false), (losses, hunt.drawn(14), hunt.drawn(15)));
        }

        #[test]
        fn tracks_of_a_wounded_and_of_the_followed_animal_come_before_nearer_ones() {
            let hunt = Hunt::new(true);
            let drawn = twenty(&hunt, |n| match n {
                18 => FOLLOWED,
                19 => BLED,
                _ => ANY,
            });
            assert_eq!((0..13).chain([18, 19]).collect::<Vec<_>>(), drawn);
            // more than 15 of them: the nearest
            let all = Hunt::new(true);
            assert_eq!((0..15).collect::<Vec<_>>(), twenty(&all, |_| BLED));
        }

        #[test]
        fn a_followed_animals_track_gives_its_rank_to_the_buffer_it_joins_and_takes_it_along() {
            let hunt = Hunt::new(true);
            for n in 0..15 {
                hunt.track(n, 10 + n, 5.0 + n as f32, ANY);
            }
            // the farthest track's picture is also the followed animal's: a new near track takes the next buffer
            assert_eq!(
                hunt.track(14, 24, 19.0, ANY),
                hunt.track(15, 24, 22.0, FOLLOWED)
            );
            hunt.track(16, 30, 4.0, ANY);
            assert_eq!(
                [true, true, true, false],
                [16, 14, 15, 13].map(|n| hunt.drawn(n))
            );
            // the player follows no animal any more
            hunt.put(PLAYER + 6628, &d(0));
            hunt.track(17, 31, 4.0, ANY);
            assert_eq!([true, false, false], [17, 14, 15].map(|n| hunt.drawn(n)));
        }

        #[test]
        fn a_mark_of_an_effect_goes_by_its_own_distance() {
            let hunt = Hunt::new(true);
            for n in 0..15 {
                hunt.track(n, 10 + n, 5.0 + n as f32, ANY);
            }
            // the clue at hand (19 m, not the mark's) does not count
            assert_eq!(15, hunt.mark(0, 30, [25.0, 0.0]));
            assert_ne!(15, hunt.mark(1, 30, [3.0, 0.0]));
            assert_eq!((LIFE, false), (hunt.life(1), hunt.drawn(14)));
        }
    }
}
