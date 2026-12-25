// The characters the game's fonts draw, as the server knows them for the in-game notices (server/Server/MissionTexts.cs, ToastCanDraw and ToastLetters; own-texts.test.mjs holds the two equal).
export const drawn = [[0x20, 0x7e], [0xa0, 0xbe], [0xc0, 0x119], [0x141, 0x17f], [0x401, 0x451]];

const to = (text, ...codes) => codes.map((c) => [String.fromCharCode(c), text]);
const span = (a, b) => Array.from({ length: b - a + 1 }, (_, i) => a + i);

// what is written instead of a character the fonts lack ('' : leave it out)
export const plain = new Map([
  ...to("'", 0x2018, 0x2019, 0x201a, 0x201b, 0x2032),
  ...to('"', 0x201c, 0x201d, 0x201e, 0x201f, 0x2033),
  ...to('-', ...span(0x2010, 0x2015), 0x2212),
  ...to('...', 0x2026),
  ...to('No', 0x2116),
  ...to(' ', ...span(0x2002, 0x200a), 0x202f, 0x205f, 0x3000),
  ...to('\u015e', 0x218),
  ...to('\u015f', 0x219),
  ...to('\u0162', 0x21a),
  ...to('\u0163', 0x21b),
  ...to('', 0x200b, 0xbf),
]);
