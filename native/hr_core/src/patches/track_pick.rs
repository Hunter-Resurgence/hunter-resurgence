use crate::game::{Game, Outcome, check_all, d, h, rel};

/// The HunterMate takes the track the clue update chose, and the game chose it by `cos(angle) / distance` on the ground: a track at the feet, often out of the picture, won over the one the player looked at, and the click then
/// took another track or nothing (#2401). The HunterMate also refused a choice outside the picture, so a near track the player did not look at did nothing.
/// This fix replaces the game's loop over the drawn tracks by a routine with another rule, and lets the HunterMate take the choice wherever it lies, as long as it is still spawned (the maintainer's rule: any near track that is drawn triggers it). A candidate is a track of the clue update's drawn list within 3 m of the camera on the ground (the reach of the HunterMate)
/// that has something to see: what the game's view test asks without the camera (spawned; for a model also not still spawning and with its parts; for marks at least one with a decal), so a bed with nothing to see never wins. In the picture or not, the lowest number wins: the angle from the middle of the picture to the nearest of its marks (none: where the game shows the clue, the water's surface for one in water, the clue's own height for a raised one, else the ground), 10 degrees off for a track of the
/// animal the player follows or of a wounded one as long as it is not collected since it was last drawn, 2 degrees off for the choice of the frame before (so that two equal tracks do not take turns). While a heard animal call waits in the player's HunterMate, only tracks within 15 degrees of the middle are candidates, so that a click elsewhere answers the call. The 2 degrees of the last choice count here too, so it leaves only past 17 degrees and the choice does not blink at the limit. No candidate: no choice.
/// A track this player has collected (the game's own look) is a candidate only while the game's view test passes it, and is chosen only when no other track is a candidate (#2619).
/// Angles are compared as chords of the unit circle, which the routine has without a trigonometric function. Their order holds up to 180 degrees (behind the player); the fixed amounts taken off are worth more degrees the farther from the middle a track lies (10 degrees are about 15 at a right angle), which only matters between tracks nobody looks at. A second write lets a track without a red hint go on to the game's outline and blink, which it left out before; and
/// the old choice's blink mark is cleared on a change, or the game would leave that track outlined.
/// The routine runs in the clue update only (one thread), writes the manager's choice and that mark, keeps its values on the stack and in a page it only reads.
/// That rule is for a hunter on foot (#2579): from a tree stand a track under it, out of the picture, lit the HunterMate and was taken for a call. While the local player sits in or stands on something (a tree stand, a tripod, a blind or the climbing rope, which the game records as entered, or the tower mark of a hunting tower; a rifle rest and a shooting mat are entered too, but on the ground, and count as on foot), the jump goes on into the game's own loop and the HunterMate asks the game's view test again, so it is the original choice. The outline's jump stays, so from a seat too a track in the picture without a red hint can blink.
/// Every value is checked before anything is written. The order of the writes keeps every first part harmless: the page, then the outline's jump, then the jump to the routine, then the HunterMate's question: the game's own choice can be a clue with nothing drawn, which its view test alone keeps from the HunterMate.
#[derive(Debug, Clone, Copy)]
pub struct TrackPick {
    /// Offset of the 6 bytes that leave the choice with no drawn track; they become a jump to the routine and filler.
    pub site: u32,
    /// Offset of the 4-byte distance of the jump a track without a red hint takes, and its new value.
    pub outline: (u32, u32),
    /// Offset of the 9 bytes with which the HunterMate asked the view test about the choice; they become a call that asks whether the clue is still drawn, or the view test for a seated hunter.
    pub mate: u32,
    pub checks: &'static [(u32, &'static str)],
}

/// The page: the routine's numbers, then the routine at this offset.
pub(crate) const CODE: u32 = 64;
/// Behind the routine, from its start: the jump's entry, the HunterMate's question and the look whether the hunter is seated.
pub(crate) const GATE: u32 = 800;
const MATE: u32 = GATE + 40;
pub(crate) const SEAT: u32 = MATE + 22;
/// The game's view test and the loop's end, where the routine and the game's loop both go on.
const VIEW_TEST: u32 = 2513120;
const AFTER: u32 = 2679504;
/// The game's look whether this player has collected a track (`eax` the clue, `ecx` the HunterMate).
const IDENTIFIED: u32 = 758784;
/// The game's look for an entered thing's item (its number on the stack, its owner's in edi), and the class tables of the two entered things that lie on the ground.
const ITEM: u32 = 1169776;
const SHOOTING_MAT: u32 = 10826228;
const RIFLE_REST: u32 = 10825252;

impl TrackPick {
    pub const KNOWN: Self = Self {
        site: 2679317,
        outline: (2679865, 263),
        mate: 758745,
        checks: &[
            // the choice: its registers, the drawn list (offsets 264 and 268), the old choice (288) and the jump with no drawn track
            (
                2679264,
                "51 F3 0F 10 05 @11103136 8B 8A 20 01 00 00 53 8B 5C 24 0C 55 8B 6C 24 14 56 57 8B BA 08 01 00 00 F3 0F 11 44 24 1C F3 0F 10 05 @10666088 3B BA 0C 01 00 00 0F 84 B5 00 00 00",
            ),
            // the game's own loop over the drawn tracks, which a seated hunter keeps
            (
                2679323,
                "F3 0F 10 2D @10676092 F3 0F 10 35 @11103000 8B F1 8D 49 00 8B 07 F3 0F 5C 40 14 F3 0F 10 48 10 F3 0F 10 23 F3 0F 10 53 08 F3 0F 59 CD F3 0F 59 C5 F3 0F 5C CE F3 0F 5C C6 0F 28 DC F3 0F 5C D9 F3 0F 5C D0 F3 0F 59 DB F3 0F 59 D2 F3 0F 58 DA 85 F6 74 41 F3 0F 10 55 00 F3 0F 5C 43 08 F3 0F 5C CC F3 0F 59 D1 F3 0F 10 4D 04 F3 0F 59 0D @10666164 F3 0F 58 D1 F3 0F 10 4D 08 F3 0F 59 C8 F3 0F 58 D1 F3 0F 5E D3 0F 2F 54 24 1C 76 0E F3 0F 11 54 24 1C 8B F0 89 B2 20 01 00 00 F3 0F 10 05 @10666088 83 C7 04 3B BA 0C 01 00 00 0F 85 60 FF FF FF",
            ),
            // a player's entered seat (offset 6792, minus one for none) and tower mark (offset 4824, bit 2)
            (1884384, "8B 88 88 1A 00 00 57 8B B8 8C 1A 00 00 51"),
            (1874875, "8B 91 D8 12 00 00 D1 EA"),
            // the look for an entered thing's item, and the class tables a shooting mat and a rifle rest get
            (
                1169776,
                "8B 15 @16311816 85 D2 75 0D 68 @10762532 E8 1C 22 37 00 83 C4 04 E8 74 65 21 00 8B 00 85 C0 74 2B 8B 80 F4 15 00 00 85 C0 74 21 8B 80 44 04 00 00 85 C0 74 17 8B 88 E0 01 00 00 85 C9 74 0D 8B 01 8B 54 24 04 8B 40 30 52 FF D0 C3 33 C0 C3",
            ),
            (944944, "C7 06 @10826228"),
            (1021808, "C7 06 @10825252"),
            // where the routine jumps back: ecx the old choice, edx the manager, xmm0 1.0
            (
                2679504,
                "85 C9 74 29 3B 8A 20 01 00 00 74 21 8B 41 08 A9 00 08 00 00 74 17 A8 04 74 13 F3 0F 5C 41 40 6A 03 51 F3 0F 11 04 24 52 E8 03 FD FF FF 5F 5E 5D 5B 59",
            ),
            // a track without a red hint leaves here, and the outline's code, which the new jump reaches
            (2679856, "8B E8 89 6E 44 85 ED 0F 84 63 03 00 00"),
            (
                2680132,
                "F3 0F 10 0D @12832312 0F 2F C8 0F 86 2C 01 00 00 F3 0F 10 46 40",
            ),
            // the game's view test of a record (in eax): its kind, flags and marks, and the camera
            (
                2513120,
                "8B 48 3C 8B 49 24 83 EC 20 53 56 57 83 F9 01 0F 85 8D 00 00 00 8B 48 08 F6 C1 02 75 7C F6 C1 04 74 77 F3 0F 10 05 @10666076 8B 78 48 8B 15 @16311804 8B 5A 10",
            ),
            // and what of it says that a record is drawn: a model's parts (offset 72), the kind 4, the marks (offsets 88 and 92) with their decals
            (2513218, "8B 37 3B 77 04 74 30"),
            (
                2513282,
                "BA 04 00 00 00 3B CA 0F 85 80 00 00 00 84 50 08 74 E5 F3 0F 10 50",
            ),
            (
                2513423,
                "84 50 08 0F 84 61 FF FF FF 8B 78 58 8B 50 5C 8B 0D @16311804 8B 59 10 2B D7 C1 FA 03 33 F6 85 D2 0F 84 43 FF FF FF 8B 0F 85 C9 74 0B 8B C3 E8 ED C6 2F 00 84 C0 75 11 46 83 C7 08 3B F2",
            ),
            // the camera's axis (offset 584) and position (600)
            (
                5644609,
                "F3 0F 10 A0 48 02 00 00 F3 0F 10 80 4C 02 00 00 F3 0F 5C 88 58 02 00 00 F3 0F 5C 90 5C 02 00 00 F3 0F 10 59 08 F3 0F 10 B0 50 02 00 00 F3 0F 5C 98 60 02 00 00",
            ),
            // the ground's height at a point, and a call of it with the terrain
            (
                5355808,
                "55 8B EC 83 E4 F8 F3 0F 10 00 F3 0F 58 05 @11103000 F3 0F 10 48 08 F3 0F 59",
            ),
            (1462545, "A1 @16311876 85 C0 74 14 50 8B 44 24 0C E8"),
            // a collected track holds its estimates at offset 40
            (708958, "EB 02 33 C0 89 46 28"),
            // a new blood clue's place is noted in the animal (offset 4660; zero until it bled)
            (
                2455244,
                "8B 57 08 8B 74 24 1C 8B 4C 24 30 83 C7 08 89 96 34 12 00 00",
            ),
            // the character manager and its list of players
            (
                2682084,
                "A1 @16311816 3B C5 75 0D 68 @10762532 E8 A9 0E 20 00 83 C4 04 8B 48 5C 2B 48 58 33 FF C1",
            ),
            // a player's followed animal (offset 6628)
            (2682270, "8B 89 E4 19 00 00 85 C9"),
            // the player's HunterMate: at offset 64 behind the offsets 5620 and 1092
            (763670, "8B 91 F4 15 00 00 39 BA 44 04 00 00"),
            (4174544, "83 C1 40 8B C6"),
            // its flag of a heard call that waits (offset 1820): set, read and cleared
            (757864, "C6 85 1C 07 00 00 01"),
            (758499, "80 BE 1C 07 00 00 00"),
            (758590, "C6 86 1C 07 00 00 00"),
            // where the red hint of a clue without marks stands: the water's height for the kind 7, else the record's own (offsets 132 and 136), else the ground
            (
                2679900,
                "8B 4E 3C 83 B9 4C 01 00 00 07 F3 0F 11 44 24 10 F3 0F 10 43 08 F3 0F 11 44 24 14 75 0A F3 0F 10 05 @10676172 EB 11 80 BE 84 00 00 00 00 74 0E F3 0F 10 86 88 00 00 00",
            ),
            (10676172, "00 00 48 43"),
            // the game's look whether this player has collected a track
            (
                758784,
                "56 8B F0 85 F6 75 04 32 C0 5E C3 8B 46 3C 83 78 20 04 75 26 8B 81 24 07 00 00 8B 89 28 07 00 00 8B 76 38 3B C1 74 E0 39 30 74 0B 83 C0 04 3B C1 75 F5 32 C0 5E C3 B0 01 5E C3 8B 91 9C 07 00 00 8B 81 98 07 00 00 3B C2 74 11 8B 76 0C 8D 49 00 39 30 74 07 83 C0 04 3B C2 75 F5 33 C9 3B C2 0F 95 C0 5E C3",
            ),
            // the HunterMate takes the choice only if the view test passes (the question this fix replaces), then stores it (offset 1652) and sets its blink flag
            (
                758745,
                "8B C7 E8 00 C5 1A 00 84 C0 74 0D 89 BE 74 06 00 00 81 4F 08 00 10 00 00",
            ),
        ],
    };

    /// The size of the page: the numbers and the routine.
    pub const SIZE: usize = CODE as usize + SEAT as usize + 98;

    /// The page at `page` for an image loaded at `image`: the numbers, then the routine.
    pub fn page(&self, image: u32, page: u32) -> Vec<u8> {
        let mut bytes = vec![0; CODE as usize];
        // the reach squared, the chords of 10 and of 2 degrees, two, a record's place to metres (times, minus), one and minus one, the chord of 15 degrees, the water's height, what puts a collected track behind every other
        let numbers: [f32; 11] = [
            9.0,
            0.174_311_49,
            0.034_904_81,
            2.0,
            32768.0,
            16384.0,
            1.0,
            -1.0,
            0.261_052_37,
            200.0,
            10.0,
        ];
        for (at, value) in numbers.iter().enumerate() {
            bytes[at * 4..at * 4 + 4].copy_from_slice(&value.to_le_bytes());
        }
        bytes.extend(self.code(image, page));
        bytes.extend(self.seated(image, page));
        bytes
    }

    /// The jump's entry: on foot the routine; else the replaced jump of an empty list and on into the game's loop, with every register as it was and xmm0 its 1.0 again. Then the HunterMate's question (the clue in edi, the answer
    /// in al): on foot whether it is still spawned, else the game's view test. Last, the look both use: not zero when the first player of the game's list, the local one, has entered something that is not a shooting mat or a
    /// rifle rest, or carries the tower mark; it uses eax, ecx and, inside, saves edx and edi.
    fn seated(&self, image: u32, page: u32) -> Vec<u8> {
        let start = page.wrapping_add(CODE);
        let from = |n: u32, len: u32, target: u32| rel(start.wrapping_add(n), len, target);
        let seat = start.wrapping_add(SEAT);
        let of = |n: u32| image.wrapping_add(n);
        [
            &h("50 51 E8")[..],
            &from(GATE + 2, 5, seat),
            &h("59 58 0F 84"),
            &from(GATE + 9, 6, start),
            &h("F3 0F 10 05"),
            &d(of(10666088)),
            &h("3B BA 0C 01 00 00 0F 84"),
            &from(GATE + 29, 6, of(AFTER)),
            &h("E9"),
            &from(GATE + 35, 5, of(self.site + 6)),
            &h("E8"),
            &from(MATE, 5, seat),
            &h("74 07 8B C7 E9"),
            &from(MATE + 9, 5, of(VIEW_TEST)),
            &h("F6 47 08 04 0F 95 C0 C3 8B 0D"),
            &d(of(16311816)),
            // no list or no player: on foot; nothing entered: the tower mark decides
            &h("85 C9 74 55 8B 41 58 3B 41 5C 74 4D 8B 00 85 C0 74 47 83 B8 88 1A 00 00 FF 74 36"),
            // the entered thing's item, of the owner in edi; none found: seated
            &h("50 57 52 8B B8 8C 1A 00 00 FF B0 88 1A 00 00 E8"),
            &from(SEAT + 48, 5, of(ITEM)),
            &h("83 C4 04 8B C8 5A 5F 58 85 C9 74 12 8B 09 81 F9"),
            &d(of(SHOOTING_MAT)),
            &h("74 0C 81 F9"),
            &d(of(RIFLE_REST)),
            &h("74 04 83 C8 01 C3 F6 80 D8 12 00 00 02 C3 31 C0 C3"),
        ]
        .concat()
    }

    /// The routine. On entry edx is the clue manager and ecx the old choice; it stores the new one and jumps back with ecx, edx and the stack as they were and xmm0 1.0. The registers it uses besides are popped by the game
    /// right after. A record: +8 flags, +16 and +20 its place, +40 the estimates, +56 the animal, +88 and +92 its marks.
    fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let at = |n: u32| d(page.wrapping_add(n));
        let of = |n: u32| d(image.wrapping_add(n));
        // a call or jump into the game, `from` bytes into the page
        let to =
            |from: u32, target: u32| rel(page.wrapping_add(from), 5, image.wrapping_add(target));
        [
            &h("51 52 83 EC 20 89 D5 8B BD 08 01 00 00 A1")[..],
            &of(16311804),
            &h("8B 58 10 C7 04 24 00 00 00 00 C7 44 24 04 FF FF 7F 7F C7 44 24 1C 00 00 00 00 C7 44 24 18 00 00 00 00 31 C0 8B 0D"),
            &of(16311816),
            &h("85 C9 74 44 8B 51 58 3B 51 5C 74 3C 8B 12 85 D2 74 36 8B 82 E4 19 00 00 8B 92 F4 15 00 00 85 D2 74 26 8B 92 44 04 00 00 85 D2 74 1C 8B 52 40 85 D2 74 15 89 54 24 1C 80 BA 1C 07 00 00 00 74 08 C7 44 24 18 01 00 00 00 89 44 24 08 3B BD 0C 01 00 00 0F 84 EB 01 00 00 8B 37 83 C7 04 F3 0F 10 46 10 F3 0F 59 05"),
            &at(16),
            &h("F3 0F 5C 05"),
            &at(20),
            &h("F3 0F 11 44 24 0C F3 0F 10 0D"),
            &at(24),
            &h("F3 0F 5C 4E 14 F3 0F 59 0D"),
            &at(16),
            &h("F3 0F 5C 0D"),
            &at(20),
            &h("F3 0F 11 4C 24 14 F3 0F 5C 83 58 02 00 00 F3 0F 5C 8B 60 02 00 00 F3 0F 59 C0 F3 0F 59 C9 F3 0F 58 C1 0F 2F 05"),
            &at(0),
            &h("73 8C F6 46 08 04 74 86 8B 46 3C 83 78 24 01 75 1A F6 46 08 02 0F 85 73 FF FF FF 8B 46 48 8B 08 3B 48 04 0F 84 65 FF FF FF EB 1C 83 78 24 04 74 16 8B 4E 58 3B 4E 5C 0F 83 51 FF FF FF 83 39 00 75 05 83 C1 08 EB ED F3 0F 10 3D"),
            &at(28),
            &h("8B 4E 58 8B 56 5C 39 D1 75 51 8B 46 3C 83 B8 4C 01 00 00 07 75 0A F3 0F 10 05"),
            &at(36),
            &h("EB 22 80 BE 84 00 00 00 00 74 0A F3 0F 10 86 88 00 00 00 EB 0F FF 35"),
            &of(16311876),
            &h("8D 44 24 10 E8"),
            &to(454, 5355808),
            &h("F3 0F 11 44 24 10 F3 0F 10 3D"),
            &at(28),
            &h("8D 44 24 0C E8 07 01 00 00 EB 12 8B 01 85 C0 74 05 E8 FA 00 00 00 83 C1 08 39 D1 75 EE F3 0F 10 05"),
            &at(12),
            &h("F3 0F 58 FF F3 0F 5C C7 0F 57 C9 F3 0F 5F C1 F3 0F 51 C0 83 7C 24 18 00 74 1E 0F 28 C8 3B 74 24 24 75 08 F3 0F 5C 0D"),
            &at(8),
            &h("0F 2F 0D"),
            &at(32),
            &h("0F 87 92 FE FF FF 8B 4C 24 1C 85 C9 74 36 F3 0F 11 44 24 0C 89 F0 E8"),
            &to(582, IDENTIFIED),
            &h("84 C0 74 1F 89 F0 E8"),
            &to(593, VIEW_TEST),
            &h("84 C0 0F 84 6A FE FF FF F3 0F 10 44 24 0C F3 0F 58 05"),
            &at(40),
            &h("EB 06 F3 0F 10 44 24 0C 8B 46 38 85 C0 74 1D 83 7E 28 00 75 17 3B 44 24 08 74 09 83 B8 34 12 00 00 00 74 08 F3 0F 5C 05"),
            &at(4),
            &h("3B 74 24 24 75 08 F3 0F 5C 05"),
            &at(8),
            &h("0F 2F 44 24 04 0F 83 17 FE FF FF F3 0F 11 44 24 04 89 34 24 E9 09 FE FF FF 8B 04 24 83 C4 20 5A 59 89 82 20 01 00 00 39 C8 74 0B 85 C9 74 07 81 61 08 FF EF FF FF F3 0F 10 05"),
            &at(24),
            &h("E9"),
            &to(740, AFTER),
            &h("F3 0F 10 00 F3 0F 10 48 04 F3 0F 10 50 08 F3 0F 5C 83 58 02 00 00 F3 0F 5C 8B 5C 02 00 00 F3 0F 5C 93 60 02 00 00 0F 28 D8 F3 0F 59 9B 48 02 00 00 0F 28 E1 F3 0F 59 A3 4C 02 00 00 F3 0F 58 DC 0F 28 E2 F3 0F 59 A3 50 02 00 00 F3 0F 58 DC F3 0F 59 C0 F3 0F 59 C9 F3 0F 59 D2 F3 0F 58 C1 F3 0F 58 C2 F3 0F 51 C0 0F 57 E4 F3 0F 5C E3 F3 0F 5E E0 F3 0F 5F FC C3"),
        ]
        .concat()
    }

    /// Checks every place, then writes the page, the outline's jump, the jump to the routine and the HunterMate's question; nothing is written unless every check passed.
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
        let (at, distance) = self.outline;
        if !game.write(image.wrapping_add(at), &d(distance)) {
            return Err("the outline's jump could not be written".into());
        }
        let site = image.wrapping_add(self.site);
        let jump = [
            &h("E9")[..],
            &rel(site, 5, page.wrapping_add(CODE + GATE)),
            &h("90"),
        ]
        .concat();
        if !game.write(site, &jump) {
            return Err(
                "the jump to the routine could not be written; the write before it is harmless"
                    .into(),
            );
        }
        // last: the game's own choice can be a clue with nothing drawn, which the view test kept from the HunterMate; the routine never takes one.
        // A call of the page's question, `test al, al` and no operations: on foot the choice must still be spawned (a clue can go between the choice and this look at it), and the game's own jump refuses it otherwise.
        // Nothing jumps into these bytes, and nothing after them reads what the call leaves in eax, ecx or edx.
        let mate = image.wrapping_add(self.mate);
        let ask = [
            &h("E8")[..],
            &rel(mate, 5, page.wrapping_add(CODE + MATE)),
            &h("84 C0 90 90"),
        ]
        .concat();
        if game.write(mate, &ask) {
            Ok(())
        } else {
            Err(
                "the HunterMate's question could not be written; the writes before it are harmless"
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

    const KNOWN: TrackPick = TrackPick::KNOWN;
    const IMAGE_SIZE: usize = 11_000_000;

    fn game() -> FakeGame {
        let mut memory = vec![0u8; IMAGE_SIZE];
        for (at, expected) in KNOWN.checks {
            let bytes = expect(expected, IMAGE);
            memory[*at as usize..*at as usize + bytes.len()].copy_from_slice(&bytes);
        }
        FakeGame::new(IMAGE, memory)
    }

    #[test]
    fn on_the_expected_bytes_the_page_the_two_jumps_and_the_huntermates_question_are_written_in_that_order()
     {
        let mut game = game();
        assert_eq!(Ok(()), KNOWN.apply(&mut game));
        assert_eq!(TrackPick::SIZE, game.allocated);
        // nothing in the page changes while the game runs
        assert!(!game.last_writable);
        let jump = [
            &[0xE9][..],
            &rel(IMAGE + KNOWN.site, 5, PAGE + CODE + GATE),
            &[0x90],
        ]
        .concat();
        assert_eq!(
            vec![
                (PAGE, KNOWN.page(IMAGE, PAGE)),
                (IMAGE + 2679865, vec![0x07, 0x01, 0, 0]),
                (IMAGE + KNOWN.site, jump),
                (
                    IMAGE + 758745,
                    [
                        &[0xE8][..],
                        &rel(IMAGE + 758745, 5, PAGE + CODE + MATE),
                        &h("84 C0 90 90"),
                    ]
                    .concat()
                ),
            ],
            game.writes
        );
    }

    #[test]
    fn the_new_outline_jump_reaches_the_outlines_code_and_the_old_one_the_functions_end() {
        // 0F 84 rel32 starts two bytes before the written distance
        let from = KNOWN.outline.0 - 2;
        assert_eq!(2680132, from + 6 + KNOWN.outline.1);
        assert_eq!(2680736, from + 6 + 0x363);
    }

    #[test]
    fn every_instruction_of_the_routine_decodes_and_its_jumps_stay_inside_or_reach_the_game() {
        let page = KNOWN.page(IMAGE, PAGE);
        let code = &page[CODE as usize..];
        let mut decoder = Decoder::with_ip(32, code, u64::from(PAGE + CODE), DecoderOptions::NONE);
        let mut outside = Vec::new();
        while decoder.can_decode() {
            let instruction = decoder.decode();
            assert!(!instruction.is_invalid());
            if instruction.op0_kind() == OpKind::NearBranch32 {
                let target = instruction.near_branch_target() as u32;
                if !(PAGE + CODE..PAGE + TrackPick::SIZE as u32).contains(&target) {
                    outside.push(target - IMAGE);
                }
            }
        }
        // the ground's height, the look for a collected track and its view test, and back after the loop; then the seated ways: the loop's end, the game's loop, its view test and the look for the entered item
        assert_eq!(
            vec![
                5355808,
                IDENTIFIED,
                VIEW_TEST,
                AFTER,
                AFTER,
                KNOWN.site + 6,
                VIEW_TEST,
                ITEM
            ],
            outside
        );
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
    fn a_second_application_writes_nothing() {
        let mut game = game();
        assert_eq!(Ok(()), KNOWN.apply(&mut game));
        let written = game.writes.len();
        assert!(KNOWN.apply(&mut game).is_err());
        assert_eq!(written, game.writes.len());
    }

    #[test]
    fn a_refused_write_stops_there() {
        for refused in 0..4 {
            let mut game = game();
            game.refused = Some(refused);
            assert!(KNOWN.apply(&mut game).is_err());
            assert_eq!(refused + 1, game.writes.len());
        }
    }

    /// The routine itself, run as the machine code it is: an image of zeroes holds the game's globals, a flat ground and the jump back.
    #[cfg(all(windows, target_arch = "x86"))]
    mod run {
        use super::*;
        use windows_sys::Win32::System::Memory::{
            MEM_COMMIT, MEM_RELEASE, MEM_RESERVE, PAGE_EXECUTE_READWRITE, VirtualAlloc, VirtualFree,
        };

        const SPAN: usize = 0x00F9_0000;
        const THUNK: u32 = 0x1000;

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

        const ANIMAL_WORDS: usize = 0x1238 / 4;
        const PLAYER_WORDS: usize = 0x1A90 / 4;

        /// Puts the game's look for an entered item into the image: it answers with the word at 0x2008 and spoils what a call may.
        fn item_lookup(image: &Pages) {
            image.put(
                ITEM,
                &[
                    &h("A1")[..],
                    &d(image.address() + 0x2008),
                    &h("31 C9 31 D2 0F 57 C0 C3"),
                ]
                .concat(),
            );
        }

        /// What the player has entered: nothing, a stand, a rifle rest, a shooting mat, or a thing without an item; and whether that is a seat.
        fn entered(image: &Pages, items: &[[u32; 1]; 3], what: u32) -> (u32, bool) {
            let item = match what {
                1..=3 => address(&items[what as usize - 1]),
                _ => 0,
            };
            image.put(0x2008, &d(item));
            (if what == 0 { u32::MAX } else { 7 }, what == 1 || what == 4)
        }

        fn items(image: &Pages) -> [[u32; 1]; 3] {
            // a stand's class table is any other one
            [
                [image.address() + 0x3000],
                [image.address() + RIFLE_REST],
                [image.address() + SHOOTING_MAT],
            ]
        }

        #[test]
        fn the_huntermate_is_answered_by_the_record_on_foot_and_by_the_view_test_when_seated() {
            let image = Pages::new(SPAN);
            let page = Pages::new(TrackPick::SIZE);
            page.put(0, &KNOWN.page(image.address(), page.address()));
            // the view test: answers by the low bit of the record's first byte
            image.put(VIEW_TEST, &h("8A 00 24 01 C3"));
            item_lookup(&image);
            let items = items(&image);
            // (record): the question as the HunterMate's call finds it, the record in edi
            let thunk = [
                &h("57 8B 7C 24 08 B8")[..],
                &d(page.address() + CODE + MATE),
                &h("FF D0 0F B6 C0 5F C3"),
            ]
            .concat();
            image.put(THUNK, &thunk);
            let ask: extern "C" fn(*const u32) -> u32 =
                unsafe { std::mem::transmute(image.0.add(THUNK as usize)) };

            let mut characters = vec![0u32; 0x60 / 4];
            let mut players = vec![0u32; 1];
            let mut player = vec![0u32; PLAYER_WORDS];
            players[0] = address(&player);
            characters[0x58 / 4] = address(&players);
            characters[0x5C / 4] = address(&players) + 4;
            image.put(16311816, &d(address(&characters)));
            // each thing entered, without and with the tower mark
            for (what, mark) in (0..5).flat_map(|what| [(what, !2u32), (what, 2)]) {
                let (number, seat) = entered(&image, &items, what);
                player[0x1A88 / 4] = number;
                player[0x12D8 / 4] = mark;
                let seated = seat || mark & 2 != 0;
                for (drawn, spawned) in [(0u32, 0u32), (0, 4), (1, 0), (1, 4)] {
                    let record = [drawn, 0, spawned];
                    let want = if seated { drawn } else { spawned / 4 };
                    assert_eq!(want, u32::from(ask(record.as_ptr()) != 0), "{what} {mark}");
                }
            }
        }

        #[test]
        fn it_takes_what_the_rule_takes_in_3000_random_views() {
            let image = Pages::new(SPAN);
            let page = Pages::new(TrackPick::SIZE);
            page.put(0, &KNOWN.page(image.address(), page.address()));
            // the ground's height: (x + z) / 10000 of the point in eax; the other volatile registers spoiled
            image.put(0x2000, &1e-4f32.to_le_bytes());
            image.put(
                5355808,
                &[
                    &h("F3 0F 10 00 F3 0F 58 40 08 F3 0F 59 05")[..],
                    &d(image.address() + 0x2000),
                    &h("31 C9 31 D2 0F 57 C9 0F 57 D2 0F 57 DB 0F 57 E4 0F 57 ED 0F 57 F6 0F 57 FF C2 04 00"),
                ]
                .concat(),
            );
            image.put(2679504, &h("C3"));
            // the game's look whether a track is collected, as it is in the game; the view test: the record's byte at 144, xmm0 spoiled
            let known = KNOWN.checks.iter().find(|c| c.0 == IDENTIFIED).unwrap();
            image.put(IDENTIFIED, &h(known.1));
            image.put(VIEW_TEST, &h("0F 57 C0 8A 80 90 00 00 00 C3"));
            item_lookup(&image);
            let items = items(&image);
            image.put(10666088, &1.0f32.to_le_bytes());
            // the game's own loop: notes that it was reached and returns
            image.put(
                KNOWN.site + 6,
                &[
                    &h("C7 05")[..],
                    &d(image.address() + 0x2004),
                    &h("01 00 00 00 C3"),
                ]
                .concat(),
            );
            // (manager, old choice, out): the registers the hook finds, then ecx, edx and xmm0 as the routine leaves them
            let thunk = [
                &h("53 55 56 57 8B 54 24 14 8B 4C 24 18 8B BA 08 01 00 00 B8")[..],
                &d(page.address() + CODE + GATE),
                &h("FF D0 8B 44 24 1C 89 08 89 50 04 F3 0F 11 40 08 5F 5E 5D 5B C3"),
            ]
            .concat();
            image.put(THUNK, &thunk);
            let call: extern "C" fn(u32, u32, *mut u32) =
                unsafe { std::mem::transmute(image.0.add(THUNK as usize)) };

            let mut camera = vec![0u32; 0x270 / 4];
            let mut manager = vec![0u32; 0x130 / 4];
            let mut players = vec![0u32; 1];
            let mut characters = vec![0u32; 0x60 / 4];
            let mut player = vec![0u32; PLAYER_WORDS];
            // the player's way to his HunterMate, any step of which may be missing
            let mut holder = vec![0u32; 0x448 / 4];
            let mut slot = vec![0u32; 0x44 / 4];
            let mut mate = vec![0u32; 0x900 / 4];
            let animals = [
                vec![0u32; ANIMAL_WORDS],
                vec![0u32; ANIMAL_WORDS],
                vec![0u32; ANIMAL_WORDS],
            ];
            let mut wounded = animals[1].clone();
            wounded[0x1234 / 4] = 5.0f32.to_bits();
            let [followed, _, other] = &animals;
            let camera_manager = [0, 0, 0, 0, address(&camera)];
            image.put(16311804, &d(address(&camera_manager)));
            image.put(16311816, &d(address(&characters)));
            image.put(16311876, &d(1));
            players[0] = address(&player);
            characters[0x58 / 4] = address(&players);

            let mut dice = Dice(2401);
            let (mut none, mut cleared, mut gated, mut sat) = (0, 0, 0, 0);
            // collected tracks: out of the picture and passed over, nearer the middle than the new one taken, taken
            let (mut unseen, mut passed, mut again, mut passed_waiting) = (0, 0, 0, 0);
            // a clue's type: its kind (offset 36: 1 a model, 4 an effect, else marks) and, for water, 7 at offset 332
            let types: Vec<Vec<u32>> = [(1, 0), (1, 7), (4, 0), (4, 7), (2, 0)]
                .iter()
                .map(|&(kind, water)| {
                    let mut t = vec![0u32; 0x150 / 4];
                    t[0x24 / 4] = kind;
                    t[0x14C / 4] = water;
                    t
                })
                .collect();
            // a model's parts: the ends of a list, which the routine only compares
            let (parts, no_parts) = ([4u32, 8], [4u32, 4]);
            for view in 0..3000 {
                let eye = [
                    dice.between(5991.0, 6009.0),
                    [1.7, 1.0, 0.35, 201.0][dice.below(4) as usize],
                    dice.between(-4009.0, -3991.0),
                ];
                let (yaw, pitch) = (dice.between(0.0, 6.283), dice.between(-1.5, 0.1));
                let forward = [
                    yaw.sin() * pitch.cos(),
                    pitch.sin(),
                    yaw.cos() * pitch.cos(),
                ];
                for i in 0..3 {
                    camera[0x248 / 4 + i] = (-forward[i]).to_bits();
                    camera[0x258 / 4 + i] = eye[i].to_bits();
                }
                let follows = dice.below(2) == 1;
                player[0x19E4 / 4] = if follows { address(followed) } else { 0 };
                let has_player = dice.below(20) != 0;
                characters[0x5C / 4] = address(&players) + if has_player { 4 } else { 0 };
                // no character manager, or a list whose first player is missing
                let gone = dice.below(20);
                image.put(
                    16311816,
                    &d(if gone == 0 { 0 } else { address(&characters) }),
                );
                players[0] = if gone == 1 { 0 } else { address(&player) };
                let has_player = has_player && gone > 1;
                // something entered or nothing, with or without the tower mark; the mark's other bits are anything
                let what = if dice.below(4) == 0 {
                    1 + dice.below(4)
                } else {
                    0
                };
                let (number, seat) = entered(&image, &items, what);
                let marked = dice.below(8) == 0;
                player[0x1A88 / 4] = number;
                player[0x12D8 / 4] = (dice.below(1 << 16) & !2) | if marked { 2 } else { 0 };
                let seated = (seat || marked) && has_player;
                unsafe { image.0.add(0x2004).cast::<u32>().write(0) };

                let broken = dice.below(12);
                let calls = dice.below(2) == 1;
                player[0x15F4 / 4] = if broken == 0 { 0 } else { address(&holder) };
                holder[0x444 / 4] = if broken == 1 { 0 } else { address(&slot) };
                slot[0x40 / 4] = if broken == 2 { 0 } else { address(&mate) };
                mate[0x71C / 4] = u32::from(calls);
                let waiting = calls && broken > 2 && has_player;
                let has_mate = broken > 2 && has_player;
                let count = [0, 1, 2, 5, 40, 100][dice.below(6) as usize];
                // the HunterMate's list of the tracks this player has collected, by their numbers
                let mut listed = Vec::new();
                let mut records = vec![[0u32; 41]; count];
                let mut points = vec![[[0u32; 3]; 6]; count];
                let mut marks = vec![[0u32; 12]; count];
                // (the record's metres, its marks, drawn, owner, collected)
                let mut tracks = Vec::new();
                for i in 0..count {
                    let reach = if i < 10 { 3.4 } else { 14.0 };
                    let (far, round) = (
                        reach * dice.between(0.0, 1.0).sqrt(),
                        dice.between(0.0, 6.283),
                    );
                    let u = (eye[0] + far * round.sin() + 16384.0) / 32768.0;
                    let v = 1.0 - (eye[2] + far * round.cos() + 16384.0) / 32768.0;
                    let place = [u * 32768.0 - 16384.0, 0.0, (1.0 - v) * 32768.0 - 16384.0];
                    let owner = dice.below(4) as usize;
                    let collected = dice.below(5) == 0;
                    // spawned (flag 4), and for a model not still spawning (flag 2) and with its parts
                    let spawned = dice.below(8) != 0;
                    let spawning = dice.below(8) == 0;
                    let has_parts = dice.below(8) != 0;
                    let kind;
                    let has_marks = dice.below(8) != 0;
                    let mut at = Vec::new();
                    if has_marks {
                        // mostly prints, some of them all without a decal, and a model that has marks too
                        kind = if dice.below(6) == 0 { 1 } else { 2 };
                        let bare = dice.below(8) == 0;
                        records[i][0x3C / 4] = address(&types[if kind == 1 { 0 } else { 4 }]);
                        for k in 0..6 {
                            let point = [
                                place[0] + dice.between(-1.5, 1.5),
                                dice.between(-0.1, 0.1),
                                place[2] + dice.between(-1.5, 1.5),
                            ];
                            points[i][k] = point.map(f32::to_bits);
                            if !bare && dice.below(8) != 0 {
                                marks[i][2 * k] = address(&points[i][k]);
                                at.push(point);
                            }
                        }
                        records[i][0x58 / 4] = address(&marks[i]);
                        records[i][0x5C / 4] = address(&marks[i]) + 48;
                    } else {
                        // in water, raised, or on the ground; a clue of marks without any is not drawn
                        let lies = dice.below(3);
                        let shape = dice.below(5) as usize;
                        kind = [1, 1, 4, 4, 2][shape];
                        let lies = match shape {
                            1 | 3 => 0,
                            4 => 2,
                            _ => lies.max(1),
                        };
                        records[i][0x3C / 4] = address(&types[shape]);
                        let height = dice.between(0.5, 2.0);
                        records[i][0x84 / 4] = u32::from(lies == 1);
                        records[i][0x88 / 4] = height.to_bits();
                        let y = match lies {
                            0 => 200.0,
                            1 => height,
                            _ => (place[0] + place[2]) * 1e-4,
                        };
                        at.push([place[0], y, place[2]]);
                    }
                    records[i][2] = 0x1001 | u32::from(spawned) * 4 | u32::from(spawning) * 2;
                    records[i][0x48 / 4] = address(if has_parts { &parts } else { &no_parts });
                    let drawn = spawned
                        && match kind {
                            1 => !spawning && has_parts,
                            4 => true,
                            _ => !at.is_empty() && has_marks,
                        };
                    records[i][4] = u.to_bits();
                    records[i][5] = v.to_bits();
                    records[i][0x28 / 4] = u32::from(collected);
                    records[i][0x38 / 4] = match owner {
                        0 => 0,
                        1 => address(followed),
                        2 => address(&wounded),
                        _ => address(other),
                    };
                    let identified = dice.below(if view % 3 == 0 { 2 } else { 4 }) == 0;
                    let visible = dice.below(2) == 0;
                    records[i][0x0C / 4] = 100 + i as u32;
                    records[i][0x90 / 4] = u32::from(visible);
                    if identified {
                        listed.push(100 + i as u32);
                    }
                    tracks.push((place, at, drawn, owner, collected, identified, visible));
                }
                let list: Vec<u32> = records.iter().map(|r| address(r)).collect();
                // one of the first few, so that in a small view it often is one of the few in reach
                let old_at = (count > 0 && dice.below(2) == 0)
                    .then(|| dice.below(count.min(4) as u32) as usize);
                let old = old_at.map_or(0, |i| list[i]);
                // part of the views look just beside a track, at the amounts where the rule turns
                let mut forward = forward;
                let aimed = old_at.unwrap_or(0);
                if let Some(point) = tracks.get(aimed).and_then(|t| t.1.first())
                    && dice.below(2) == 0
                {
                    let to = [point[0] - eye[0], point[1] - eye[1], point[2] - eye[2]];
                    let up = to[1].atan2(to[0].hypot(to[2]));
                    let off =
                        [2.0, 10.0, 15.0, 17.0][dice.below(4) as usize] + dice.between(-0.7, 0.7);
                    let side = if dice.below(2) == 0 { 1.0 } else { -1.0 };
                    let turn = to[0].atan2(to[2]) + side * off.to_radians() / up.cos().max(0.2);
                    forward = [turn.sin() * up.cos(), up.sin(), turn.cos() * up.cos()];
                    for i in 0..3 {
                        camera[0x248 / 4 + i] = (-forward[i]).to_bits();
                    }
                }
                let none_listed = listed.as_ptr() as u32;
                mate[0x798 / 4] = none_listed;
                mate[0x79C / 4] = none_listed + 4 * listed.len() as u32;
                manager[0x108 / 4] = address(&list);
                manager[0x10C / 4] = address(&list) + 4 * count as u32;
                manager[0x120 / 4] = old;

                let mut ranks = Vec::new();
                let mut fresh = f32::MAX;
                let mut old_ones = f32::MAX;
                for (i, (place, at, drawn, owner, collected, identified, visible)) in
                    tracks.iter().enumerate()
                {
                    let (x, z) = (place[0] - eye[0], place[2] - eye[2]);
                    if x * x + z * z >= 9.0 || !drawn {
                        continue;
                    }
                    let cos = at.iter().fold(-1.0f32, |best, point| {
                        let to = [point[0] - eye[0], point[1] - eye[1], point[2] - eye[2]];
                        let along: f32 = (0..3).map(|k| to[k] * forward[k]).sum();
                        best.max(along / to.iter().map(|a| a * a).sum::<f32>().sqrt())
                    });
                    let mine = !collected && (*owner == 2 || *owner == 1 && follows && has_player);
                    let off = |degrees: f32| 2.0 * (degrees.to_radians() / 2.0).sin();
                    let angle = (2.0 - 2.0 * cos).max(0.0).sqrt()
                        - if list[i] == old { off(2.0) } else { 0.0 };
                    if waiting && angle > off(15.0) {
                        gated += 1;
                        continue;
                    }
                    let mut rank = angle - if mine { off(10.0) } else { 0.0 };
                    if *identified && has_mate {
                        if !visible {
                            unseen += u32::from(!seated);
                            continue;
                        }
                        old_ones = old_ones.min(rank);
                        rank += 10.0;
                    } else {
                        fresh = fresh.min(rank);
                    }
                    ranks.push((rank, list[i]));
                }
                ranks.sort_by(|a, b| a.0.total_cmp(&b.0));

                let flags = old_at.map_or(0, |i| records[i][2]);
                let mut out = [0u32; 3];
                call(address(&manager), old, out.as_mut_ptr());
                if seated {
                    // the game's loop, or its end with an empty list: the choice and its mark untouched
                    let looped = unsafe { image.0.add(0x2004).cast::<u32>().read() };
                    assert_eq!(u32::from(count != 0), looped, "view {view}");
                    assert_eq!([old, address(&manager), 1.0f32.to_bits()], out);
                    assert_eq!(old, manager[0x120 / 4]);
                    assert_eq!(flags, old_at.map_or(0, |i| records[i][2]));
                    sat += 1;
                    continue;
                }
                let got = manager[0x120 / 4];
                let want = ranks.first().map_or(0, |best| best.1);
                // two within a thousandth of a degree may come out either way
                let tie = ranks.iter().any(|r| r.1 == got && r.0 - ranks[0].0 < 2e-5);
                assert!(
                    got == want || tie,
                    "view {view}: {got:#x} instead of {want:#x} of {ranks:?}"
                );
                assert_eq!([old, address(&manager), 1.0f32.to_bits()], out);
                // the old choice's blink mark goes on a change only
                if old != 0 {
                    let left = old_at.map_or(0, |i| records[i][2]);
                    assert_eq!(if got == old { flags } else { flags & !0x1000 }, left);
                    cleared += u32::from(got != old);
                }
                none += u32::from(want == 0);
                passed += u32::from(old_ones < fresh && fresh < f32::MAX);
                passed_waiting += u32::from(waiting && old_ones < fresh && fresh < f32::MAX);
                again += u32::from(old_ones < f32::MAX && fresh == f32::MAX);
            }
            assert!(
                none > 300 && cleared > 300 && gated > 300 && sat > 300,
                "{none} {cleared} {gated} {sat}"
            );
            assert!(
                unseen > 300 && passed > 60 && again > 30 && passed_waiting > 5,
                "{unseen} {passed} {again} {passed_waiting}"
            );
        }
    }
}
