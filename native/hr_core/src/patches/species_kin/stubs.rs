//! The stubs of `species_kin`, written as the game's code at an address: `Asm` appends bytes and relative jumps to absolute targets.

use super::{Record, Site, Tail};
use crate::game::{d, h};

pub struct Asm {
    pub base: u32,
    pub out: Vec<u8>,
}

pub const JE: u8 = 0x84;
pub const JNE: u8 = 0x85;

impl Asm {
    pub fn here(&self) -> u32 {
        self.base.wrapping_add(self.out.len() as u32)
    }

    pub fn raw(&mut self, hex: &str) {
        self.out.extend(h(hex));
    }

    pub fn jmp(&mut self, to: u32) {
        self.out.push(0xE9);
        self.out
            .extend(d(to.wrapping_sub(self.here().wrapping_add(4))));
    }

    pub fn jcc(&mut self, op: u8, to: u32) {
        self.out.extend([0x0F, op]);
        self.out
            .extend(d(to.wrapping_sub(self.here().wrapping_add(4))));
    }

    pub fn call(&mut self, to: u32) {
        self.out.push(0xE8);
        self.out
            .extend(d(to.wrapping_sub(self.here().wrapping_add(4))));
    }

    /// A short jump to a label set by `land`; returns the mark.
    pub fn short(&mut self, op: u8) -> usize {
        self.out.extend([op, 0]);
        self.out.len()
    }

    pub fn land(&mut self, mark: usize) {
        let n = self.out.len() - mark;
        assert!(n < 128, "a short jump too far");
        self.out[mark - 1] = n as u8;
    }
}

/// A place where the game compares ids from data: the shipped compare (`head`, without its jump), the compare opcodes of its two operands (an imm8 follows each),
/// whether the first holds the kin's id, whether the ids are R0 (id + 1), and the offsets of the equal and the other way.
pub struct Pair {
    pub at: u32,
    pub expect: &'static str,
    pub head: &'static str,
    pub first: &'static str,
    pub second: &'static str,
    pub kin_first: bool,
    pub plus: u8,
    pub equal: u32,
    pub other: u32,
}

/// The caller and scent areas (area, animal), the greeting call (animal, requested) and the dog's list of trackable animals (animal, entry).
pub const PAIRS: [Pair; 3] = [
    Pair {
        at: 2528151,
        expect: "8B 0A 3B 08 75 67",
        head: "8B 0A 3B 08",
        first: "83 F9",
        second: "83 38",
        kin_first: false,
        plus: 1,
        equal: 2528157,
        other: 2528260,
    },
    Pair {
        at: 2508753,
        expect: "8B 4D 10 3B 01 75 49",
        head: "8B 4D 10 3B 01",
        first: "83 F8",
        second: "83 39",
        kin_first: true,
        plus: 1,
        equal: 2508760,
        other: 2508833,
    },
    Pair {
        at: 2700852,
        expect: "3B 0C 82 74 0A",
        head: "3B 0C 82",
        first: "83 F9",
        second: "83 3C 82",
        kin_first: true,
        plus: 0,
        equal: 2700867,
        other: 2700857,
    },
];

/// The moose's antler colour: the place after the call that picks it, the instruction it replaces, where it goes on, and the three multipliers of the darkening
/// (the place of the disp32, the address it holds, the offset of the factor in the page's data: 0 the darkness, 4 the spots).
pub const WHITE_AT: u32 = 2354942;
pub const WHITE_EXPECT: &str = "8B B4 24 90 00 00 00";
pub const WHITE_BACK: u32 = 2354949;
pub const FACTORS: [(u32, u32, u32); 3] = [
    (2365049, 10755664, 0),
    (2365130, 10751388, 4),
    (2368250, 10751388, 4),
];
/// The shipped factors: 0.5 and 0.8, the first bytes of the page when a moose record is applied.
pub const FACTOR_DATA: &str = "0000003F CDCC4C3F";

/// The replace-texture flag of the antler build: the live animal's place and the trophy item's, each with the bytes it replaces, the shipped albino test and the done label.
pub struct Coat {
    pub at: u32,
    pub expect: &'static str,
    pub shipped: u32,
    pub done: u32,
    pub live: bool,
}

pub const COATS: [Coat; 2] = [
    Coat {
        at: 2253174,
        expect: "38 98 58 76 02 00 74 0F",
        shipped: 2253182,
        done: 2253197,
        live: true,
    },
    Coat {
        at: 314485,
        expect: "38 98 58 76 02 00 74 0E",
        shipped: 314493,
        done: 314507,
        live: false,
    },
];
/// The game's coat id the roe's replace-texture flag follows, and the function that gives a live animal's coat.
pub const COAT: u8 = 94;
pub const GET_COAT: u32 = 2465760;

/// `compare own; je way; (compare kin; je way)*; jmp other`, the way being the own one, or after the jump: the pin (every id) or the look (the kin ids only), then `jmp own`.
pub fn compare(a: &mut Asm, image: u32, s: &Site, r: &Record) {
    let compare = h(s.compare);
    let (tail, look) = match s.tail {
        Tail::None => (Vec::new(), false),
        Tail::Pin(t) => (h(t), false),
        Tail::Look(t) => (h(t), true),
    };
    let way = a
        .here()
        .wrapping_add(((compare.len() + 7) * (1 + r.kin.len()) + 5) as u32);
    for id in std::iter::once(&r.own).chain(r.kin) {
        a.out.extend(&compare);
        a.out.push(*id);
        let to = if tail.is_empty() || (look && *id == r.own) {
            image.wrapping_add(s.own)
        } else {
            way
        };
        a.jcc(JE, to);
    }
    a.jmp(image.wrapping_add(s.other));
    if !tail.is_empty() {
        a.out.extend(&tail);
        a.jmp(image.wrapping_add(s.own));
    }
}

/// `IsSpecies(animal, own)` as the animal's R0 against own + 1 and every kin id + 1: al = 0 or 1, then back to `test al,al`.
pub fn call(a: &mut Asm, image: u32, r: &Record, back: u32) {
    a.raw("8B C2 8B 80 1C 12 00 00 8B 40 04 8B 00");
    let ids: Vec<u8> = std::iter::once(r.own)
        .chain(r.kin.iter().copied())
        .map(|i| i + 1)
        .collect();
    let mut marks = Vec::new();
    for id in &ids[..ids.len() - 1] {
        a.raw("83 F8");
        a.out.push(*id);
        marks.push(a.short(0x74));
    }
    a.raw("83 F8");
    a.out.push(ids[ids.len() - 1]);
    for m in marks {
        a.land(m);
    }
    a.raw("0F 94 C0 0F B6 C0");
    a.jmp(image.wrapping_add(back));
}

/// `head; je equal; (compare first; jne next; compare second; je equal)*; jmp other` for the (base, kin) pairs.
pub fn pair(a: &mut Asm, image: u32, p: &Pair, pairs: &[(u8, u8)]) {
    a.raw(p.head);
    a.jcc(JE, image.wrapping_add(p.equal));
    for (base, kin) in pairs {
        let (x, y) = if p.kin_first {
            (kin, base)
        } else {
            (base, kin)
        };
        a.raw(p.first);
        a.out.push(x + p.plus);
        let mark = a.short(0x75);
        a.raw(p.second);
        a.out.push(y + p.plus);
        a.jcc(JE, image.wrapping_add(p.equal));
        a.land(mark);
    }
    a.jmp(image.wrapping_add(p.other));
}

/// The name compare: equal when the type is the named species' (`[eax]`) or a kin's (R0 = id + 1); `bl` is the result, as the shipped `sete` leaves it.
pub fn named(a: &mut Asm, image: u32, kin: &[u8], back: u32) {
    a.raw("3B 10");
    let mut marks = vec![a.short(0x74)];
    for k in kin {
        a.raw("83 FA");
        a.out.push(k + 1);
        marks.push(a.short(0x74));
    }
    for m in marks {
        a.land(m);
    }
    a.raw("0F 94 C3");
    a.jmp(image.wrapping_add(back));
}

/// For the kin's templates (the id and the skull's 1000 + id): the darkening factors 0 and the colour white; for every other moose the shipped factors.
pub fn white(a: &mut Asm, image: u32, kin: &[u8], data: u32) {
    let mut marks = Vec::new();
    for k in kin {
        a.raw("83 7D 08");
        a.out.push(*k);
        marks.push(a.short(0x74));
        a.raw("81 7D 08");
        a.out.extend(d(1000 + *k as u32));
        marks.push(a.short(0x74));
    }
    a.raw("C7 05");
    a.out.extend(d(data));
    a.raw("0000003F C7 05");
    a.out.extend(d(data + 4));
    a.raw("CDCC4C3F");
    let over = a.short(0xEB);
    for m in marks {
        a.land(m);
    }
    a.raw("C7 05");
    a.out.extend(d(data));
    a.raw("00000000 C7 05");
    a.out.extend(d(data + 4));
    a.raw("00000000");
    a.raw("C7 44 24 7C 0000803F C7 84 24 80 00 00 00 0000803F C7 84 24 84 00 00 00 0000803F");
    a.land(over);
    a.raw(WHITE_EXPECT);
    a.jmp(image.wrapping_add(WHITE_BACK));
}

/// The shipped albino test is kept (it runs when the species' own flag is on); with the flag off, the kin's type (m_id = id + 1) and the coat set the replace-texture flag.
pub fn coat(a: &mut Asm, image: u32, c: &Coat, kin: &[u8]) {
    a.raw("38 98 58 76 02 00");
    a.jcc(JNE, image.wrapping_add(c.shipped));
    let mut marks = Vec::new();
    for k in &kin[..kin.len() - 1] {
        a.raw("83 38");
        a.out.push(k + 1);
        marks.push(a.short(0x74));
    }
    a.raw("83 38");
    a.out.push(kin[kin.len() - 1] + 1);
    a.jcc(JNE, image.wrapping_add(c.done));
    for m in marks {
        a.land(m);
    }
    if c.live {
        a.call(image.wrapping_add(GET_COAT));
        a.raw("83 F8");
    } else {
        a.raw("83 BF 5C 02 00 00");
    }
    a.out.push(COAT);
    a.jcc(JNE, image.wrapping_add(c.done));
    a.raw(if c.live {
        "C6 44 24 24 01"
    } else {
        "C6 44 24 14 01"
    });
    a.jmp(image.wrapping_add(c.done));
}
