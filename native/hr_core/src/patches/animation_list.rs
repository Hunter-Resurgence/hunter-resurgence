use crate::game::{Game, Outcome, check_all, d, h};

/// Each frame the game queues one animation job per animated animal or object into one of two lists of 256 places (one for the ones drawn at another size than their model, one for the others), with no bound: the place is the
/// list's count, raised by one with an atomic increment. With more than 256 of one kind in a frame the game wrote past the list, over other data of the game, and then closed with an access violation.
/// Each list's increment is pointed at a routine in one page of the game's memory that raises the count only while it is below 256, atomically (a compare and exchange that tries again when another thread moved the count),
/// and returns the new count as the increment did; at 256 the function leaves through its own exit without queueing the job. The count the game's animation work reads so never passes 256.
/// The routines change the registers and flags the increment's call changed, and nothing on the stack; they hold the counts' addresses (which follow the image base) and relative jumps, so they are built for any base.
/// Every place is checked before anything is written; on any other exe or any other value nothing is written.
#[derive(Debug, Clone, Copy)]
pub struct AnimationList {
    pub sites: [Site; 2],
    pub checks: &'static [(u32, &'static str)],
}

/// One list's increment: offsets from the image base.
#[derive(Debug, Clone, Copy)]
pub struct Site {
    /// The 11 replaced bytes: the push of the count's address and the call of the atomic increment; the routine goes back after them.
    pub at: u32,
    /// The list's count.
    pub count: u32,
    /// The function's exit (the pop of the register it saved and its return), where the routine leaves when the list is full.
    pub exit: u32,
}

impl AnimationList {
    pub const KNOWN: Self = Self {
        sites: [
            Site {
                at: 5014042,
                count: 14208828,
                exit: 5014100,
            },
            Site {
                at: 5014113,
                count: 14208832,
                exit: 5014228,
            },
        ],
        checks: &[
            // the function that queues a job in the first list, whole: the saved register, the site (push of the count, call of the increment), the four stores at the new place and the exit
            (
                5014016,
                "8B 4E 28 8B 41 1C F6 00 02 57 75 05 8B 79 10 EB 09 6A 00 E8 C8 36 1F 00 8B F8 68 @14208828 FF 15 @9806184 8B 4E 14 8B 49 04 8B 51 14 8B 4A 10 8B 54 24 08 48 C1 E0 04 89 88 @13798332 8B 4E 4C 89 B8 @13798328 89 88 @13798324 89 90 @13798320 5F C2 04 00",
            ),
            // the function that queues a job in the second list, whole, the same way
            (
                5014112,
                "56 68 @14208832 FF 15 @9806184 8B 4F 14 8B 49 04 8B 49 14 8B 54 24 08 8D 70 FF C1 E6 05 89 96 @13803440 8B 47 14 8B 40 04 8B 50 14 8B 42 10 89 86 @13803444 8B 41 08 89 86 @13803448 8B 49 04 89 8E @13803452 8B 57 1C 89 96 @13803456 8B 47 4C 89 86 @13803460 8B 4F 30 89 8E @13803464 8B 4F 28 E8 94 3B 1F 00 8B 10 89 96 @13803468 5E C2 04 00",
            ),
        ],
    };

    /// The places of each list.
    /// About 270 to 290 animals alive near the player fill a list: ordinary hunts are far from it, a large herd can come close.
    pub const PLACES: u32 = 256;
    /// The bytes replaced at each site.
    pub const REPLACED: u32 = 11;
    /// The size of one routine.
    pub const ROUTINE: usize = 37;
    /// The second routine starts this many bytes into the page.
    pub const SECOND_AT: usize = 40;
    /// The size of both routines.
    pub const SIZE: usize = Self::SECOND_AT + Self::ROUTINE;

    /// The routine of `site` for an image loaded at `image`, written at `at`.
    fn routine(site: &Site, image: u32, at: u32) -> Vec<u8> {
        let count = d(image.wrapping_add(site.count));
        let to = |target: u32, end: u32| {
            d(image
                .wrapping_add(target)
                .wrapping_sub(at.wrapping_add(end)))
        };
        let mut c = Vec::with_capacity(Self::ROUTINE);
        // mov eax, [count]; cmp eax, 256; jae to the exit jump
        c.extend(h("A1"));
        c.extend(count);
        c.extend(h("3D"));
        c.extend(d(Self::PLACES));
        c.extend(h("7314"));
        // lea edx, [eax+1]; lock cmpxchg [count], edx; jnz back to the cmp (eax holds the count another thread wrote)
        c.extend(h("8D5001 F00FB115"));
        c.extend(count);
        c.extend(h("75EC"));
        // mov eax, edx (the new count, as the increment returns it); jmp back after the site
        c.extend(h("8BC2 E9"));
        c.extend(to(site.at + Self::REPLACED, 32));
        // the list is full: jmp to the function's exit, with no job queued
        // harmless to look at: the game keeps each one's last animation result, so it shows its last pose for this frame
        c.extend(h("E9"));
        c.extend(to(site.exit, 37));
        c
    }

    /// Both routines for an image loaded at `image`, written at `page`: the first list's, then the second's at `SECOND_AT`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let mut c = Self::routine(&self.sites[0], image, page);
        c.resize(Self::SECOND_AT, 0xCC);
        c.extend(Self::routine(
            &self.sites[1],
            image,
            page.wrapping_add(Self::SECOND_AT as u32),
        ));
        c
    }

    /// Checks every place, then writes the routines and points the two sites at them, each in one write; nothing is written unless every check passed.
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
            return Err("the routines could not be written".into());
        }
        // each site in one write: jmp to its routine, then six filler bytes. Each routine guards its own list, so the first site written alone is consistent
        for (n, (site, to)) in self
            .sites
            .iter()
            .zip([page, page.wrapping_add(Self::SECOND_AT as u32)])
            .enumerate()
        {
            let at = image.wrapping_add(site.at);
            let mut jump = h("E9");
            jump.extend(d(to.wrapping_sub(at.wrapping_add(5))));
            jump.extend(h("909090909090"));
            if !game.write(at, &jump) {
                return Err(format!(
                    "the jump of list {} could not be written, so that list is not guarded",
                    n + 1
                ));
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
    use iced_x86::{Decoder, DecoderOptions, Instruction, Mnemonic, OpKind, Register};

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 5_100_000];
        for (at, expected) in AnimationList::KNOWN.checks {
            let e = expect(expected, image);
            memory[*at as usize..][..e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    fn decode(code: &[u8], ip: u32) -> Vec<Instruction> {
        let mut decoder = Decoder::with_ip(32, code, ip as u64, DecoderOptions::NONE);
        let mut out = Vec::new();
        while decoder.can_decode() {
            let i = decoder.decode();
            assert!(!i.is_invalid());
            out.push(i);
        }
        out
    }

    /// The checked bytes of the function that holds `site`, with its offset.
    fn function(site: &Site, image: u32) -> (u32, Vec<u8>) {
        AnimationList::KNOWN
            .checks
            .iter()
            .map(|(at, e)| (*at, expect(e, image)))
            .find(|(at, e)| *at <= site.at && site.at < at + e.len() as u32)
            .unwrap()
    }

    #[test]
    fn the_routines_are_the_expected_bytes_at_any_base() {
        for (image, page, expected) in [
            (
                4194304,
                67108864,
                "A13CCF18013D0001000073148D5001F00FB1153CCF180175EC8BC2E905828CFCE92F828CFCCCCCCCA140CF18013D0001000073148D5001F00FB11540CF180175EC8BC2E924828CFCE987828CFC",
            ),
            (
                134217728,
                67108864,
                "A13CCFD8083D0001000073148D5001F00FB1153CCFD80875EC8BC2E905824C04E92F824C04CCCCCCA140CFD8083D0001000073148D5001F00FB11540CFD80875EC8BC2E924824C04E987824C04",
            ),
            (
                4194304,
                268435456,
                "A13CCF18013D0001000073148D5001F00FB1153CCF180175EC8BC2E905828CF0E92F828CF0CCCCCCA140CF18013D0001000073148D5001F00FB11540CF180175EC8BC2E924828CF0E987828CF0",
            ),
        ] {
            let code = AnimationList::KNOWN.code(image, page);
            assert_eq!(AnimationList::SIZE, code.len());
            assert_eq!(expected, hex(&code));
        }
    }

    /// Each routine, decoded at two bases: the count it reads and the one it exchanges are the site's count, the bound is 256, the retry goes back to the test, and the two jumps land after the site and on the function's exit.
    #[test]
    fn each_routine_tests_and_raises_its_own_count_and_leaves_to_the_checked_places() {
        for (image, page) in [(IMAGE, PAGE), (134217728, 67108864), (IMAGE, 268435456)] {
            let code = AnimationList::KNOWN.code(image, page);
            assert_eq!(
                h("CCCCCC"),
                code[AnimationList::ROUTINE..AnimationList::SECOND_AT]
            );
            for (n, site) in AnimationList::KNOWN.sites.iter().enumerate() {
                let start = n * AnimationList::SECOND_AT;
                let at = page + start as u32;
                let i = decode(&code[start..start + AnimationList::ROUTINE], at);
                let m: Vec<Mnemonic> = i.iter().map(|x| x.mnemonic()).collect();
                assert_eq!(
                    vec![
                        Mnemonic::Mov,
                        Mnemonic::Cmp,
                        Mnemonic::Jae,
                        Mnemonic::Lea,
                        Mnemonic::Cmpxchg,
                        Mnemonic::Jne,
                        Mnemonic::Mov,
                        Mnemonic::Jmp,
                        Mnemonic::Jmp
                    ],
                    m
                );
                let count = image + site.count;
                assert_eq!(count as u64, i[0].memory_displacement64());
                assert_eq!(Register::EAX, i[0].op0_register());
                assert_eq!(AnimationList::PLACES, i[1].immediate32());
                assert_eq!(i[8].ip(), i[2].near_branch_target());
                assert!(i[4].has_lock_prefix());
                assert_eq!(count as u64, i[4].memory_displacement64());
                assert_eq!(Register::EDX, i[4].op1_register());
                assert_eq!(i[1].ip(), i[5].near_branch_target());
                assert_eq!(
                    (Register::EAX, Register::EDX),
                    (i[6].op0_register(), i[6].op1_register())
                );
                assert_eq!(OpKind::NearBranch32, i[7].op0_kind());
                assert_eq!(
                    (image + site.at + AnimationList::REPLACED) as u64,
                    i[7].near_branch_target()
                );
                assert_eq!((image + site.exit) as u64, i[8].near_branch_target());
                assert_eq!(at as u64 + AnimationList::ROUTINE as u64, i[8].next_ip());
            }
        }
    }

    /// The sites, counts and exits are where the checked functions show them: the push of the count and the call through the increment's import at each site, the pop of the register the function saved and its return at the exit.
    #[test]
    fn the_real_offsets_are_where_the_checked_bytes_show_them() {
        for site in AnimationList::KNOWN.sites {
            let (start, bytes) = function(&site, IMAGE);
            let s = (site.at - start) as usize;
            assert_eq!(h("68"), bytes[s..s + 1]);
            assert_eq!(d(IMAGE + site.count), bytes[s + 1..s + 5]);
            assert_eq!(h("FF 15"), bytes[s + 5..s + 7]);
            let e = (site.exit - start) as usize;
            assert_eq!(bytes.len(), e + 4);
            assert_eq!(h("C2 04 00"), bytes[e + 1..]);
            // the register the function pushed before the site is the one its exit pops
            let pushed = decode(&bytes[..s], start)
                .iter()
                .filter(|i| i.mnemonic() == Mnemonic::Push && i.op0_kind() == OpKind::Register)
                .map(|i| i.op0_register())
                .collect::<Vec<_>>();
            let popped = decode(&bytes[e..e + 1], 0)[0].op0_register();
            assert_eq!(vec![popped], pushed);
            // the site's replaced bytes are two whole instructions, and the instruction after them reads the new count in eax
            let after = decode(&bytes[s..], site.at);
            assert_eq!(
                AnimationList::REPLACED as usize,
                after[0].len() + after[1].len()
            );
            assert!(after[2..].iter().take(8).any(|i| matches!(
                (i.mnemonic(), i.op0_register(), i.memory_base()),
                (Mnemonic::Dec, Register::EAX, _) | (Mnemonic::Lea, _, Register::EAX)
            )));
        }
    }

    #[test]
    fn on_the_expected_bytes_the_routines_are_written_first_and_then_each_site_in_one_write() {
        for image in [IMAGE, 134217728] {
            let known = AnimationList::KNOWN;
            let mut game = game(image);
            let before = game.memory.clone();
            assert_eq!(Ok(()), known.apply(&mut game));
            let sites: Vec<u32> = known.sites.iter().map(|s| image + s.at).collect();
            assert_eq!(
                vec![PAGE, sites[0], sites[1]],
                game.writes.iter().map(|w| w.0).collect::<Vec<_>>()
            );
            assert_eq!(AnimationList::SIZE, game.allocated);
            assert!(!game.last_writable);
            assert_eq!(known.code(image, PAGE), game.writes[0].1);
            for (n, to) in [PAGE, PAGE + AnimationList::SECOND_AT as u32]
                .into_iter()
                .enumerate()
            {
                let jump = &game.writes[n + 1].1;
                assert_eq!(AnimationList::REPLACED as usize, jump.len());
                let i = decode(&jump[..5], sites[n]);
                assert_eq!(Mnemonic::Jmp, i[0].mnemonic());
                assert_eq!(to as u64, i[0].near_branch_target());
                assert_eq!(h("909090909090"), jump[5..]);
            }
            for (i, b) in before.iter().enumerate() {
                let i = i as u32;
                if known
                    .sites
                    .iter()
                    .all(|s| i < s.at || i >= s.at + AnimationList::REPLACED)
                {
                    assert_eq!(*b, game.memory[i as usize]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_the_first_or_last_byte_of_any_checked_place_writes_nothing_at_all() {
        for n in 1..=AnimationList::KNOWN.checks.len() {
            for last in [false, true] {
                let mut game = game(IMAGE);
                let (at, expected) = AnimationList::KNOWN.checks[n - 1];
                let i = at as usize
                    + if last {
                        expect(expected, IMAGE).len() - 1
                    } else {
                        0
                    };
                game.memory[i] = game.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    AnimationList::KNOWN.apply(&mut game)
                );
                assert!(game.writes.is_empty());
                assert_eq!(0, game.allocated);
            }
        }
    }

    #[test]
    fn another_exe_and_an_unreadable_image_write_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; 5_100_000]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            AnimationList::KNOWN.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        assert_eq!(0, other.allocated);
        let mut too_short = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 could not be read".into()),
            AnimationList::KNOWN.apply(&mut too_short)
        );
        let mut unknown_image = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            AnimationList::KNOWN.apply(&mut unknown_image)
        );
        assert!(unknown_image.writes.is_empty());
    }

    #[test]
    fn no_memory_and_failed_writes_are_reported_and_the_sites_not_written_keep_their_bytes() {
        let sites = AnimationList::KNOWN.sites.map(|s| IMAGE + s.at);
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routines = game(IMAGE);
        no_routines.writes_allowed = 0;
        let mut no_first = game(IMAGE);
        no_first.writes_allowed = 1;
        let mut no_second = game(IMAGE);
        no_second.writes_allowed = 2;
        for (game, why, kept) in [
            (&mut no_page, "no memory could be allocated in the game", 2),
            (&mut no_routines, "the routines could not be written", 2),
            (
                &mut no_first,
                "the jump of list 1 could not be written, so that list is not guarded",
                2,
            ),
            (
                &mut no_second,
                "the jump of list 2 could not be written, so that list is not guarded",
                1,
            ),
        ] {
            let before = sites.map(|at| game.at(at, 11));
            assert_eq!(Err(why.to_string()), AnimationList::KNOWN.apply(game));
            for n in 2 - kept..2 {
                assert_eq!(before[n], game.at(sites[n], 11));
            }
        }
        assert!(no_page.writes.is_empty());
        assert!(no_routines.writes.is_empty());
        // a failed jump write leaves the routines present: the first one unused, or (when the second fails) the first list guarded on its own
        assert_eq!(
            AnimationList::KNOWN.code(IMAGE, PAGE),
            no_first.page_memory[..AnimationList::SIZE]
        );
        assert_eq!(
            vec![PAGE, sites[0]],
            no_second.writes.iter().map(|w| w.0).collect::<Vec<_>>()
        );
        assert_ne!(game(IMAGE).at(sites[0], 11), no_second.at(sites[0], 11));
    }
}
