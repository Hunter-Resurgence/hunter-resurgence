use crate::game::{Game, Outcome, check_all, d, h};

/// A dog that carries a bird holds it by a small physics body of its own, and takes that body out of the physics world when it drops the bird. When the body is no longer in the world, the game takes it out a second time and closes with an access violation (#1755).
/// The "remove it now" branch of the game's function that takes a body out of the world is pointed at a routine in a page of the game's memory: for a body that is not in this world it leaves through the function's exit for a queued remove (the answer false), without queueing one;
/// otherwise it runs the three replaced instructions and jumps back. The game's own queue of removes makes the same test before it calls the function, so only calls that close the game change.
/// Every place is checked before anything is written; on any other value nothing is written.
/// The world removes every body that crosses its border, without the dog noticing. Seen with a fast travel of about 5 km while the dog carries a bird, and after a wrong seat list of a blind (see `blind_seat`), when the dog can be put outside the world.
#[derive(Debug, Clone, Copy)]
pub struct BodyRemove {
    /// Offset from the image base of the start of the "remove it now" branch: its 6 bytes (three instructions) are replaced by a jump to the routine and a filler byte.
    pub site: u32,
    /// Offset of the instruction after the three replaced ones, where the routine jumps back.
    pub back: u32,
    /// Offset of the function's exit for a queued remove, which the routine jumps to for a body that is not in this world.
    pub skip: u32,
    /// The places checked before anything is written, in order: the offset from the image base and the expected bytes as hex.
    pub checks: &'static [(u32, &'static str)],
}

impl BodyRemove {
    pub const KNOWN: Self = Self {
        site: 7479894,
        back: 7479900,
        skip: 7479880,
        checks: &[
            // the function: the world (to edi) and its lock test, the queued remove (its exit at 7479880: the answer false and the pops), then the site (ebx and esi saved, the body to esi) and the instructions after it, up to the lock taken
            (
                7479840,
                "83 EC 08 57 8B F9 83 BF 84 00 00 00 00 74 27 8B 44 24 14 8D 4C 24 04 51 8B CF C6 44 24 08 02 89 44 24 0C E8 98 ED FF FF 8B 44 24 10 C6 00 00 5F 83 C4 08 C2 08 00 53 56 8B 74 24 1C 56 57 C7 87 84 00 00 00 01 00 00 00",
            ),
            // the step that takes the body out of its island: the island read at +184, the body's world cleared at +8
            (
                7566880,
                "8B 44 24 08 56 8B B0 B8 00 00 00 50 8B CE C7 40 08 00 00 00 00",
            ),
            // the place that crashes: the first read of the island
            (7612608, "8B 51 48 8B 44 24 04 56 8B 71 4C"),
        ],
    };

    /// The whole of the routine.
    pub const SIZE: usize = 23;

    /// The routine for an image loaded at `image`, written at `page`.
    pub fn code(&self, image: u32, page: u32) -> Vec<u8> {
        let to = |target: u32, end: u32| {
            d(image
                .wrapping_add(target)
                .wrapping_sub(page.wrapping_add(end)))
        };
        // push ebx; push esi; mov esi, [esp+28] (the replaced instructions; esi is the body); cmp [esi+8], edi (its world against this one); jne to the pops
        let mut c = h("53 56 8B74241C 397E08 7505");
        // in this world: jmp back after the site
        c.extend(h("E9"));
        c.extend(to(self.back, 16));
        // not in it: pop esi; pop ebx (what the exit expects); jmp the function's exit for a queued remove (nothing is queued)
        c.extend(h("5E 5B E9"));
        c.extend(to(self.skip, Self::SIZE as u32));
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
        // the site in one write, after the routine: until it lands no code points at the routine
        let site = image.wrapping_add(self.site);
        let mut jump = h("E9");
        jump.extend(d(page.wrapping_sub(site.wrapping_add(5))));
        jump.extend(h("90"));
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
    use iced_x86::{Decoder, DecoderOptions, Mnemonic};

    const K: BodyRemove = BodyRemove::KNOWN;

    fn game(image: u32) -> FakeGame {
        let mut memory = vec![0; 7_700_000];
        for (at, expected) in K.checks {
            let e = h(expected);
            memory[*at as usize..*at as usize + e.len()].copy_from_slice(&e);
        }
        FakeGame::new(image, memory)
    }

    /// Follows the patched function from its "remove it now" branch for a body whose world is `world`, in the function's world `this`; the offset where the routine leaves and the words it pushed that are still on the stack.
    fn leaves_at(g: &mut FakeGame, image: u32, world: u32, this: u32) -> (u32, i32) {
        let site = g.at(image + K.site, 6);
        let mut at = Decoder::with_ip(32, &site, (image + K.site) as u64, DecoderOptions::NONE)
            .decode()
            .near_branch32();
        let (mut pushed, mut equal) = (0, false);
        while (PAGE..PAGE + BodyRemove::SIZE as u32).contains(&at) {
            let code = &g.writes[0].1[(at - PAGE) as usize..];
            let i = Decoder::with_ip(32, code, at as u64, DecoderOptions::NONE).decode();
            at = i.next_ip32();
            match i.mnemonic() {
                Mnemonic::Push => pushed += 1,
                Mnemonic::Pop => pushed -= 1,
                Mnemonic::Mov => {}
                Mnemonic::Cmp => {
                    assert_eq!("cmp [esi+8],edi", i.to_string());
                    equal = world == this;
                }
                Mnemonic::Jne if equal => {}
                Mnemonic::Jne | Mnemonic::Jmp => at = i.near_branch32(),
                other => panic!("{other:?}"),
            }
        }
        (at.wrapping_sub(image), pushed)
    }

    #[test]
    fn a_body_out_of_the_world_is_skipped_and_one_in_it_is_removed_as_before() {
        for image in [IMAGE, 134217728] {
            let mut g = game(image);
            assert_eq!(Ok(()), K.apply(&mut g));
            // ebx and esi are saved on the way back, as the replaced instructions left them; on the way out they are restored
            assert_eq!((K.back, 2), leaves_at(&mut g, image, 70000, 70000));
            assert_eq!((K.skip, 0), leaves_at(&mut g, image, 0, 70000));
        }
    }

    #[test]
    fn the_offsets_are_where_the_checked_bytes_show_them() {
        let (at, e) = K.checks[0];
        let b = h(e);
        let (site, back) = ((K.site - at) as usize, (K.back - at) as usize);
        assert_eq!(K.code(0, 0)[..6], b[site..back]);
        // the lock test's jump lands on the site
        assert_eq!(b[13], 0x74);
        assert_eq!(site, 15 + b[14] as usize);
        assert_eq!(
            h("8B 44 24 10 C6 00 00 5F 83 C4 08 C2 08 00"),
            b[(K.skip - at) as usize..site]
        );
    }

    #[test]
    fn only_the_six_site_bytes_change_and_after_the_routine() {
        let mut g = game(IMAGE);
        let mut expected = g.memory.clone();
        assert_eq!(Ok(()), K.apply(&mut g));
        assert_eq!(2, g.writes.len());
        assert_eq!((PAGE, K.code(IMAGE, PAGE)), g.writes[0]);
        assert_eq!(BodyRemove::SIZE, g.writes[0].1.len());
        assert_eq!(BodyRemove::SIZE, g.allocated);
        assert_eq!((IMAGE + K.site, 6), (g.writes[1].0, g.writes[1].1.len()));
        expected[K.site as usize..K.back as usize].copy_from_slice(&g.writes[1].1);
        assert!(expected == g.memory);
        // a second application finds the jump and changes nothing
        assert_eq!(Err("check 1 holds other values".into()), K.apply(&mut g));
        assert_eq!(2, g.writes.len());
    }

    #[test]
    fn any_other_value_in_a_checked_place_writes_nothing() {
        for (n, (at, e)) in K.checks.iter().enumerate() {
            for i in [0, h(e).len() - 1] {
                let mut g = game(IMAGE);
                g.memory[*at as usize + i] ^= 1;
                assert_eq!(
                    Err(format!("check {} holds other values", n + 1)),
                    K.apply(&mut g)
                );
                assert!(g.writes.is_empty());
                assert_eq!(0, g.allocated);
            }
        }
    }

    #[test]
    fn no_memory_and_a_failed_write_are_reported_and_the_site_keeps_its_bytes() {
        let mut no_page = game(IMAGE);
        no_page.can_allocate = false;
        let mut no_routine = game(IMAGE);
        no_routine.writes_allowed = 0;
        let mut no_jump = game(IMAGE);
        no_jump.writes_allowed = 1;
        for (mut g, why) in [
            (no_page, "no memory could be allocated in the game"),
            (no_routine, "the routine could not be written"),
            (no_jump, "the jump to the routine could not be written"),
        ] {
            let site = g.at(IMAGE + K.site, 6);
            assert_eq!(Err(why.to_string()), K.apply(&mut g));
            assert_eq!(site, g.at(IMAGE + K.site, 6));
        }
    }
}
