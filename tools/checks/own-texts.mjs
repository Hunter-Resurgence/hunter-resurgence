// node tools/checks/own-texts.mjs <hr_texts.csv> <client.csv>: our text file (the `texts` content package, docs/deploy.md) against the game's own table, extracted from the operator's own install.
// A file the game would read wrong, one that changes what must not change, or one that repeats the game's text is refused: one line per problem, exit 1.
// Run it before every publish and again when the game's table changes (a damaged row hides the game's own text for its key); a table a listed package brings is checked against instead of the install's.
import { readFileSync } from 'node:fs';
import { done } from './lib.mjs';
import { drawn, plain } from './toast-letters.mjs';

// the game's column order: a row is the key, these 22 cells and the end column, each between #D#, separated by commas
const languages = ['en_US', 'de_DE', 'es_ES', 'et_EE', 'fr_FR', 'hr_HR', 'hu_HU', 'nl_NL', 'pl_PL', 'pt_BR', 'pt_PT', 'ru_RU', 'se_SV', 'da_DK', 'cs_CZ', 'no_NO', 'it_IT', 'fi_FI', 'tr_TR', 'si_SI', 'ka_KA', 'ro_RO'];

// the launcher's help hint patch knows the language by the first text's first letter; the game finds the body part a shot hit by comparing these texts with English names
// (one of those is not named body_part)
const own = new Set([
  '[hun_toggle_help]',
  '[hun_gui_hair]',
  ...['head', 'neck', 'body', 'left_leg', 'left_front_leg', 'right_leg', 'right_front_leg'].map((p) => `[hun_gui_body_part_${p}]`),
]);

// The game prints texts, several of them together, into fixed buffers, and an overrun ends the game. A text of the game's key is proven to fit up to the longest one the game has for it
// in any language (and up to `floor` where that is very short). The unit of seconds goes with a number into a small buffer. A key of our own gets `longest`, or, for the names the game
// prints beside other texts, the longest of its kind.
const floor = 32;
const longest = 200;
const seconds = '[hun_unit_sec]';
const kinds = ['[hun_species_', '[hun_texture_', '[hun_reserve_'];

// more that people and translation tools put in, with what to write instead
const more = new Map([['\u20ac', 'EUR'], ['\u00ad', ''], ['\u200c', ''], ['\u200d', ''], ['\u2060', ''], ['\ufeff', '']]);
// letters of a language that has no other spelling for them: the game's own texts use them, so they only warn
const lacking = { cs_CZ: '\u011a\u011b', tr_TR: '\u011e\u011f\u0130\u0131' };
const warnings = [];
// the game's own Georgian texts are in Georgian letters
const draws = (c, language) => {
  const n = c.codePointAt(0);
  return drawn.some(([a, b]) => n >= a && n <= b) || (language === 'ka_KA' && n >= 0x10d0 && n <= 0x10ff);
};

const [ours, theirs, ...rest] = process.argv.slice(2);
if (!ours || !theirs || rest.length) {
  console.error('usage: node tools/checks/own-texts.mjs <hr_texts.csv> <client.csv>');
  process.exit(2);
}

// the cells of a row without the key and the end column, or null
function row(line) {
  if (!line.startsWith('#D#') || !line.endsWith('#D#')) return null;
  const cells = line.slice(3, -3).split('#D#,#D#');
  if (cells.length !== languages.length + 2 || cells.at(-1) !== 'XXXX' || cells.some((c) => c.includes('#D#'))) return null;
  return { key: cells[0], cells: cells.slice(1, -1) };
}

// the game finds a key whatever its case
const original = new Map();
for (const line of readFileSync(theirs, 'utf8').split('\n')) {
  const r = row(line.replace(/\r$/, ''));
  if (r && !original.has(r.key.toLowerCase())) original.set(r.key.toLowerCase(), r.cells);
}
if (!original.size) done('own-texts', [`${theirs} holds no rows: not the game's text table`]);

// only the form of the game's own table goes: UTF-8 without a byte order mark, LF line ends, no control bytes, every cell between #D#, commas between, and no more bytes than the table itself
const bytes = readFileSync(ours);
const problems = [];
if (bytes.length > readFileSync(theirs).length) done('own-texts', [`the file has ${bytes.length} bytes, more than the game's whole table`]);
let text = '';
try {
  text = new TextDecoder('utf-8', { fatal: true, ignoreBOM: true }).decode(bytes);
} catch {
  done('own-texts', ['the file is not UTF-8 (saved in another encoding?)']);
}
if (text.startsWith('\uFEFF')) problems.push('the file starts with a byte order mark: the game would not read the first key');
if (text.includes('\r')) problems.push('the file has CR line ends: the game ends a line with LF only');
if (/[\x00-\x09\x0b\x0c\x0e-\x1f\x7f-\x9f]/.test(text)) problems.push('the file holds a control byte (NUL, a tab, ...)');
if (!text.endsWith('\n')) problems.push('the last line has no line end');

// what a translation has to keep from the English text: the values the game puts in, in their order; the names in braces; the tags; the line breaks
const value = /%(?:%|[-+#0]*\d*(?:\.\d+)?[diouxXeEfFgGcs])/g;
const values = (s) => (s.match(value) ?? []).join(' ');
const stray = (s) => s.replace(value, '').includes('%');
// the bytes the game holds: an escape becomes one
const size = (s) => Buffer.byteLength(s.replace(/\\[n"\\]/g, ' '), 'utf8');
// the game finds a name in braces by the name, so these (and lone braces) may stand in any order; tags keep theirs
const names = (s) => (s.match(/\{[^{}]*\}|[{}]/g) ?? []).sort().join(' ');
const tags = (s) => (s.match(/<\/?[A-Za-z][^<>]*>?/g) ?? []).join(' ');
// escapes are read from the left: in \\n the n is a letter after a backslash
const breaks = (s) => (s.match(/\\./g) ?? []).filter((e) => e === '\\n').length;
const widest = (cells) => Math.max(...cells.map(size));
// the most bytes a cell of this key may have
function room(key) {
  const cells = original.get(key);
  if (cells) return key === seconds ? Math.min(widest(cells), 40) : Math.max(widest(cells), floor);
  const kind = kinds.find((k) => key.startsWith(k));
  const same = kind ? [...original].filter(([k]) => k.startsWith(kind)).flatMap(([, c]) => c) : [];
  return same.length ? Math.max(widest(same), floor) : longest;
}

const seen = new Set();
const lines = text.replace(/^\uFEFF/, '').replace(/\r/g, '').replace(/\n$/, '').split('\n');
for (const [i, line] of lines.entries()) {
  const bad = (what) => problems.push(`line ${i + 1}: ${what}`);
  const r = row(line);
  if (!r) {
    bad(`not a row of a key, ${languages.length} cells and XXXX, each between #D# (the game stops reading at a blank line)`);
    continue;
  }
  const key = r.key.toLowerCase();
  if (!r.key) bad('the key is empty');
  else if (!/^\[[^\]]+\]$/.test(r.key)) bad(`the key ${r.key} is not in [ ]`);
  // the game ends a cell at the first #D#: a cell that ends in #D would be cut there
  if ([r.key, ...r.cells].some((c) => `${c}#D#`.indexOf('#D#') !== c.length)) bad(`${r.key}: a cell that ends in #D`);
  if (seen.has(key)) bad(`the key ${r.key} is there twice`);
  seen.add(key);
  // the other body part keys (ears, hind legs, tail) stay the game's own too
  if (own.has(key) || key.startsWith('[hun_gui_body_part_')) bad(`${r.key} must stay the game's own`);
  if (r.cells.every((c) => !c)) bad(`${r.key} has no text`);
  const theirCells = original.get(key);
  if (!theirCells) {
    const empty = languages.filter((_, j) => !r.cells[j]);
    if (empty.length) bad(`${r.key} is not a key of the game's table (mistyped?); a new key needs every language: ${empty.join(', ')} empty`);
  } else if (r.cells[0]) bad(`${r.key}: the English text of the game's key is not changed; leave its cell empty`);
  const english = theirCells ? theirCells[0] : r.cells[0];
  for (const [j, cell] of r.cells.entries()) {
    if (!cell) continue;
    const at = `${r.key} ${languages[j]}`;
    if (theirCells && j > 0 && cell === theirCells[j]) bad(`${at}: the game's own text; only added or changed texts go in`);
    if (cell.replace(/\\[n"\\]/g, '').includes('\\')) bad(`${at}: a backslash that is not \\n, \\" or \\\\`);
    if (cell.endsWith('\\') && !theirCells?.[j].endsWith('\\')) bad(`${at}: a backslash at the end of the cell`);
    if (!cell.trim()) bad(`${at}: only spaces; leave the cell empty for the game's own text`);
    if (values(cell) !== values(english) || stray(cell)) bad(`${at}: every % must belong to one of the English text's values (%d, %.1f, %%), all of them, in the same order`);
    for (const c of new Set(cell)) {
      if (/[\x00-\x1f\x7f-\x9f]/.test(c)) continue;
      const other = more.get(c) ?? plain.get(c);
      if (other === undefined && draws(c, languages[j])) continue;
      const name = `U+${c.codePointAt(0).toString(16).toUpperCase().padStart(4, '0')}`;
      if (other !== undefined) bad(`${at}: the game cannot draw ${name} ${c}: ${other ? `write ${other === ' ' ? 'a plain space' : other} instead` : 'leave it out'}`);
      else if (lacking[languages[j]]?.includes(c)) warnings.push(`warning: line ${i + 1}: ${at}: the game may not draw ${name} ${c}`);
      else bad(`${at}: the game cannot draw ${name} ${c}`);
    }
    const limit = room(key);
    if (size(cell) > limit) bad(`${at}: ${size(cell)} bytes, at most ${limit}`);
    if (names(cell) !== names(english)) bad(`${at}: the names in { } are not the English ones`);
    if (tags(cell) !== tags(english)) bad(`${at}: the <tags> are not the English ones in the same order`);
    if (breaks(cell) !== breaks(english)) bad(`${at}: not as many line breaks (\\n) as the English text`);
  }
}
for (const w of warnings) console.error(`own-texts: ${w}`);
done('own-texts', problems);
