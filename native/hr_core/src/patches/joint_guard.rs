use crate::game::{Game, Outcome, check_all, d, h};

/// In a multiplayer game the game can add a joint of a character's ragdoll for a body that is not yet in the physics world, because another thread held the world at that moment, and then closes with an access violation.
/// Two places of the game are pointed at two routines in one page. The add routine, at the "add it now" branch of the function that adds a joint, leaves through the function's exit for a queued add, without queueing one,
/// when a body of the joint is present and not in this world; otherwise it runs the two replaced instructions and jumps back. The remove routine, at the "remove it now" branch of the function that removes a joint,
/// leaves through the exit for a queued remove when the joint has no owner (a joint that was not added); otherwise it runs the two replaced instructions and jumps back.
/// It narrows the race between the game's threads, it does not close it. Every value of both is checked before anything is written; on any other value nothing is written.
/// Seen as crashes in a host's game as his dog carried a bird into a ground blind, and in a guest's as another player fainted.
#[derive(Debug, Clone, Copy)]
pub struct JointGuard {
    /// Offset from the image base of the start of the "add it now" branch: its 7 bytes (two instructions) are replaced by a jump to the add routine and two filler bytes.
    pub site: u32,
    /// Offset of the instruction after the two replaced ones, where the add routine jumps back.
    pub back: u32,
    /// Offset of the function's exit for a queued add, which the add routine jumps to for a body that is not in this world.
    pub skip: u32,
    /// Offset of the start of the "remove it now" branch: its 5 bytes (two instructions) are replaced by a jump to the remove routine.
    pub remove_site: u32,
    /// Offset of the instruction after the two replaced ones, where the remove routine jumps back.
    pub remove_back: u32,
    /// Offset of the function's exit for a queued remove, which the remove routine jumps to for a joint without an owner.
    pub remove_skip: u32,
    /// The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex.
    pub checks: &'static [(u32, &'static str)],
}

impl JointGuard {
    pub const KNOWN: Self = Self {
        site: 7499078,
        back: 7499085,
        skip: 7499067,
        remove_site: 7499414,
        remove_back: 7499419,
        remove_skip: 7499400,
        checks: &[
            // the function: the world's lock test, the queued add (its exit at 7499067: xor eax, eax and the pops), then the site (the joint to esi, its second body's world to ecx) and the call that follows
            (
                7499024,
                "83 EC 08 53 8B D9 8B 83 84 00 00 00 85 C0 56 57 74 24 8B 44 24 18 8D 4C 24 0C 51 8B CB C6 44 24 10 08 89 44 24 14 E8 A5 A2 FF FF 33 C0 5F 5E 5B 83 C4 08 C2 04 00 8B 74 24 18 8B 4E 0C 8B 11 8B 42 10 FF D0 83 F8",
            ),
            // the place that crashes: the body's island, and the joint's owner written at +8
            (7644461, "8B 83 B8 00 00 00 89 46 08 83 40 1C 01"),
            // the remove function: the world's lock test, the queued remove (its exit at 7499400: the answer false and the pops), then the site (the joint to edi, whose owner the routine reads) and the instructions after it
            (
                7499360,
                "83 EC 08 56 8B F1 83 BE 84 00 00 00 00 74 27 8B 44 24 14 8D 4C 24 04 51 8B CE C6 44 24 08 09 89 44 24 0C E8 58 A1 FF FF 8B 44 24 10 C6 00 00 5E 83 C4 08 C2 08 00 57 8B 7C 24 18 C7 86 84 00 00 00 01 00 00 00",
            ),
            // the place that reads the joint's two bodies, at +20 and +24
            (7644336, "8B 46 14 8B 56 18"),
            // the place that reads a body's world, at +8
            (7644423, "52 8B 50 08 50 52"),
        ],
    };

    /// The remove routine starts this many bytes into the page, after the add routine (41 bytes) and a filler.
    pub const REMOVE_AT: usize = 64;
    /// The whole of both routines.
    pub const SIZE: usize = 86;

    /// The two routines for an image loaded at `image`, written at `page`: the add routine, then the remove routine at `REMOVE_AT`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let to = |target: u32, end: usize| {
            d(image
                .wrapping_add(target)
                .wrapping_sub(page.wrapping_add(end as u32)))
        };
        let mut c = Vec::with_capacity(Self::SIZE);
        // mov esi, [esp+24] (the joint); mov eax, [esi+20] (body A); test eax, eax; jz to body B; cmp [eax+8], ebx (its world against this one, in ebx); jne to the skip jump
        c.extend(h("8B742418 8B4614 85C0 7405 395808 7514"));
        // mov eax, [esi+24] (body B); test eax, eax; jz to the instruction replaced; cmp [eax+8], ebx; jne to the skip jump
        c.extend(h("8B4618 85C0 7405 395808 7508"));
        // mov ecx, [esi+12] (the second replaced instruction); jmp back after the site
        c.extend(h("8B4E0C E9"));
        c.extend(to(self.back, 36));
        // the skip jump: jmp the function's exit for a queued add (nothing is queued)
        // safe for a ragdoll, whose joint is also queued behind its bodies and still comes in. A joint added at once with nothing queued behind it (the dog's carry of a bird) is dropped: that bird does not hang from the dog for that one carry
        c.extend(h("E9"));
        c.extend(to(self.skip, 41));
        c.resize(Self::REMOVE_AT, 0xCC);
        // push edi; mov edi, [esp+24] (the joint; the two replaced instructions); cmp dword [edi+8], 0 (its owner); je to the pop (no owner)
        c.extend(h("57 8B7C2418 837F0800 7405"));
        // an owner: jmp back after the replaced instructions
        c.extend(h("E9"));
        c.extend(to(self.remove_back, Self::REMOVE_AT + 16));
        // no owner: pop edi (what the exit expects); jmp the function's exit for a queued remove (nothing is queued)
        // needed because of the add routine: the game's remove crashes on a joint that was left out, for example when the dog drops the bird
        c.extend(h("5F E9"));
        c.extend(to(self.remove_skip, Self::SIZE));
        c
    }

    /// Checks every place, then writes the routines and points the two sites at them; nothing is written unless every check passed.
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
        // each site in one write, after the routines: until a write lands no code points at them. The remove site first: it alone changes nothing that works today (a joint without an owner is only there once the add site skips one), and the add site is never there without it
        let remove = image.wrapping_add(self.remove_site);
        let mut jump = h("E9");
        jump.extend(d(page
            .wrapping_add(Self::REMOVE_AT as u32)
            .wrapping_sub(remove.wrapping_add(5))));
        if !game.write(remove, &jump) {
            return Err("the remove jump could not be written".into());
        }
        let site = image.wrapping_add(self.site);
        let mut jump = h("E9");
        jump.extend(d(page.wrapping_sub(site.wrapping_add(5))));
        jump.extend(h("9090"));
        if game.write(site, &jump) {
            Ok(())
        } else {
            Err("the add jump could not be written, so the guard is not in force; the remove jump is written and changes nothing".into())
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::fake::{FakeGame, IMAGE, PAGE};

    fn hex(b: &[u8]) -> String {
        b.iter().map(|x| format!("{x:02X}")).collect()
    }

    fn u32_at(b: &[u8], at: usize) -> u32 {
        u32::from_le_bytes(b[at..at + 4].try_into().unwrap())
    }

    const GUARD: JointGuard = JointGuard {
        site: 6054,
        back: 6061,
        skip: 6043,
        remove_site: 6454,
        remove_back: 6459,
        remove_skip: 6440,
        checks: &[
            (6000, JointGuard::KNOWN.checks[0].1),
            (7000, JointGuard::KNOWN.checks[1].1),
            (6400, JointGuard::KNOWN.checks[2].1),
            (6500, JointGuard::KNOWN.checks[3].1),
            (6600, JointGuard::KNOWN.checks[4].1),
        ],
    };

    fn place(memory: &mut [u8], checks: &[(u32, &str)]) {
        for (at, e) in checks {
            let b = h(e);
            memory[*at as usize..*at as usize + b.len()].copy_from_slice(&b);
        }
    }

    fn game(image: u32) -> FakeGame {
        let mut g = FakeGame::new(image, vec![0; 8192]);
        place(&mut g.memory, GUARD.checks);
        g
    }

    fn addresses(g: &FakeGame) -> Vec<u32> {
        g.writes.iter().map(|w| w.0).collect()
    }

    #[test]
    fn the_routines_are_the_expected_bytes_at_any_base() {
        let filler = "C".repeat(46);
        assert_eq!(
            format!(
                "8B7424188B461485C0740539580875148B461885C0740539580875088B4E0CE9296DB2FCE9126DB2FC{filler}578B7C2418837F08007405E94B6EB2FC5FE9326EB2FC"
            ),
            hex(&JointGuard::KNOWN.code(4194304, 67108864))
        );
        assert_eq!(
            format!(
                "8B7424188B461485C0740539580875148B461885C0740539580875088B4E0CE9296D7204E9126D7204{filler}578B7C2418837F08007405E94B6E72045FE9326E7204"
            ),
            hex(&JointGuard::KNOWN.code(134217728, 67108864))
        );
        assert_eq!(JointGuard::SIZE, JointGuard::KNOWN.code(0, 0).len());
    }

    #[test]
    fn the_routines_decode_whole() {
        for (image, page) in [(IMAGE, PAGE), (134217728, PAGE)] {
            let code = JointGuard::KNOWN.code(image, page);
            let mut dec =
                iced_x86::Decoder::with_ip(32, &code, page as u64, iced_x86::DecoderOptions::NONE);
            while dec.can_decode() {
                assert!(!dec.decode().is_invalid());
            }
            assert_eq!(code.len(), dec.position());
        }
    }

    #[test]
    fn the_real_offsets_are_where_the_checked_bytes_show_them() {
        let k = JointGuard::KNOWN;
        let routines = k.code(0, 0);
        let (at, e) = k.checks[0];
        let b = h(e);
        assert_eq!(k.site, at + 54);
        assert_eq!(b[54..58], routines[..4]);
        assert_eq!(b[58..61], routines[28..31]);
        let skip = (k.skip - at) as usize;
        assert_eq!(h("33 C0 5F 5E 5B 83 C4 08 C2 04 00"), b[skip..skip + 11]);

        let (at, e) = k.checks[2];
        let b = h(e);
        assert_eq!(k.remove_site, at + 54);
        assert_eq!(
            b[54..59],
            routines[JointGuard::REMOVE_AT..JointGuard::REMOVE_AT + 5]
        );
        let skip = (k.remove_skip - at) as usize;
        assert_eq!(
            h("8B 44 24 10 C6 00 00 5E 83 C4 08 C2 08 00"),
            b[skip..skip + 14]
        );
    }

    #[test]
    fn the_real_patch_runs_on_an_image_built_from_its_own_checks() {
        let k = JointGuard::KNOWN;
        let mut memory = vec![0; 7_700_000];
        place(&mut memory, k.checks);
        let mut g = FakeGame::new(IMAGE, memory);
        assert_eq!(Ok(()), k.apply(&mut g));
        assert_eq!(
            vec![PAGE, IMAGE + k.remove_site, IMAGE + k.site],
            addresses(&g)
        );
        assert_eq!(k.code(IMAGE, PAGE), g.writes[0].1);
        assert_eq!("E9A5914D03", hex(&g.writes[1].1));
        assert_eq!("E9B5924D039090", hex(&g.writes[2].1));
    }

    #[test]
    fn on_the_expected_bytes_the_sites_jump_to_the_routines_and_back() {
        for image in [IMAGE, 134217728] {
            let mut g = game(image);
            let before = g.memory.clone();
            assert_eq!(Ok(()), GUARD.apply(&mut g));
            assert_eq!(vec![PAGE, image + 6454, image + 6054], addresses(&g));
            assert_eq!(JointGuard::SIZE, g.allocated);
            assert!(!g.last_writable);
            let code = g.writes[0].1.clone();
            assert_eq!(GUARD.code(image, PAGE), code);
            assert_eq!(JointGuard::SIZE, code.len());

            let site = g.at(image + 6054, 7);
            assert_eq!(g.writes[2].1, site);
            assert_eq!(233, site[0]);
            assert_eq!(PAGE, (image + 6059).wrapping_add(u32_at(&site, 1)));
            assert_eq!(h("9090"), site[5..]);
            assert_eq!(233, code[31]);
            assert_eq!(image + 6061, (PAGE + 36).wrapping_add(u32_at(&code, 32)));
            assert_eq!(233, code[36]);
            assert_eq!(image + 6043, (PAGE + 41).wrapping_add(u32_at(&code, 37)));

            let remove = g.at(image + 6454, 5);
            assert_eq!(g.writes[1].1, remove);
            assert_eq!(233, remove[0]);
            assert_eq!(PAGE + 64, (image + 6459).wrapping_add(u32_at(&remove, 1)));
            assert_eq!(233, code[75]);
            assert_eq!(image + 6459, (PAGE + 80).wrapping_add(u32_at(&code, 76)));
            assert_eq!(233, code[81]);
            assert_eq!(image + 6440, (PAGE + 86).wrapping_add(u32_at(&code, 82)));

            for i in 0..before.len() {
                if !(6054..=6060).contains(&i) && !(6454..=6458).contains(&i) {
                    assert_eq!(before[i], g.memory[i]);
                }
            }
        }
    }

    #[test]
    fn any_other_value_in_any_checked_place_writes_nothing_at_all() {
        for n in 1..=5 {
            for last in [false, true] {
                let mut g = game(IMAGE);
                let (at, e) = GUARD.checks[n - 1];
                let i = at as usize + if last { h(e).len() - 1 } else { 0 };
                g.memory[i] = g.memory[i].wrapping_add(1);
                assert_eq!(
                    Err(format!("check {n} holds other values")),
                    GUARD.apply(&mut g)
                );
                assert!(g.writes.is_empty());
                assert_eq!(0, g.allocated);
            }
        }
    }

    #[test]
    fn any_other_byte_at_a_site_or_an_exit_writes_nothing() {
        for (at, n) in [
            (6054, 1),
            (6060, 1),
            (6043, 1),
            (6454, 3),
            (6458, 3),
            (6440, 3),
        ] {
            let mut g = game(IMAGE);
            g.memory[at] = g.memory[at].wrapping_add(1);
            assert_eq!(
                Err(format!("check {n} holds other values")),
                GUARD.apply(&mut g)
            );
            assert!(g.writes.is_empty());
            assert_eq!(0, g.allocated);
        }
    }

    #[test]
    fn another_exe_writes_nothing() {
        let mut other = FakeGame::new(IMAGE, vec![0; 8192]);
        assert_eq!(
            Err("check 1 holds other values".into()),
            GUARD.apply(&mut other)
        );
        assert!(other.writes.is_empty());
        assert_eq!(0, other.allocated);
    }

    #[test]
    fn an_unreadable_place_is_reported_and_writes_nothing() {
        for n in 1..=5 {
            let mut checks = GUARD.checks.to_vec();
            checks[n - 1] = (8190, "00 00 00 00");
            let patch = JointGuard {
                checks: checks.leak(),
                ..GUARD
            };
            let mut g = game(IMAGE);
            assert_eq!(
                Err(format!("check {n} could not be read")),
                patch.apply(&mut g)
            );
            assert!(g.writes.is_empty());
            assert_eq!(0, g.allocated);
        }
        let mut unknown = FakeGame::new(0, vec![0; 8192]);
        assert_eq!(
            Err("the game's memory could not be read".into()),
            GUARD.apply(&mut unknown)
        );
        assert!(unknown.writes.is_empty());
    }

    #[test]
    fn a_second_application_changes_nothing() {
        let mut g = game(IMAGE);
        assert_eq!(Ok(()), GUARD.apply(&mut g));
        let memory = g.memory.clone();
        assert_eq!(
            Err("check 1 holds other values".into()),
            GUARD.apply(&mut g)
        );
        assert_eq!(3, g.writes.len());
        assert_eq!(JointGuard::SIZE, g.allocated);
        assert_eq!(memory, g.memory);
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_sites_keep_their_bytes_before_the_failure()
    {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routines = game(IMAGE);
        no_routines.writes_allowed = 0;
        let mut no_remove = game(IMAGE);
        no_remove.writes_allowed = 1;
        let mut no_add = game(IMAGE);
        no_add.writes_allowed = 2;
        for (g, why, add_fails) in [
            (
                &mut no_page,
                "no memory could be allocated in the game",
                false,
            ),
            (&mut no_routines, "the routines could not be written", false),
            (
                &mut no_remove,
                "the remove jump could not be written",
                false,
            ),
            (
                &mut no_add,
                "the add jump could not be written, so the guard is not in force; the remove jump is written and changes nothing",
                true,
            ),
        ] {
            let (add, remove) = (g.at(IMAGE + 6054, 7), g.at(IMAGE + 6454, 5));
            assert_eq!(Err(why.to_string()), GUARD.apply(g));
            assert_eq!(add, g.at(IMAGE + 6054, 7));
            if !add_fails {
                assert_eq!(remove, g.at(IMAGE + 6454, 5));
            }
        }
        assert!(no_page.writes.is_empty());
        assert!(no_routines.writes.is_empty());
        assert_eq!(vec![PAGE], addresses(&no_remove));
        assert_eq!(vec![PAGE, IMAGE + 6454], addresses(&no_add));
        assert_eq!(233, no_add.at(IMAGE + 6454, 1)[0]);
    }
}
