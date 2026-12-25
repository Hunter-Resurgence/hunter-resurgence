// node --test tools/checks/own-texts.test.mjs: made-up rows only, never the game's text.
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { after, test } from 'node:test';
import { fileURLToPath } from 'node:url';

const script = fileURLToPath(new URL('own-texts.mjs', import.meta.url));
const dir = mkdtempSync(join(tmpdir(), 'own-texts-'));
after(() => rmSync(dir, { recursive: true, force: true }));

// 22 cells: the given ones by column (0 English, 4 French, 7 Dutch), the others `fill`
const row = (key, cells = {}, fill = '') =>
  [key, ...Array.from({ length: 22 }, (_, i) => cells[i] ?? fill), 'XXXX'].map((c) => `#D#${c}#D#`).join(',') + '\n';

const english = 'Shot %d of %.1f m\\nby {name}';
const theirs = join(dir, 'client.csv');
writeFileSync(theirs, row('[made_up_menu]', { 0: 'Open box', 4: 'Ouvrir' }) + row('[made_up_score]', { 0: english }) + row('[hun_toggle_help]', { 0: 'Help' }) + row('[made_up_share]', { 0: '%d%% of it' }) + row('[made_up_long]', { 0: 'Long', 4: 'é'.repeat(130) }) + row('[hun_unit_sec]', { 0: 'sec' }) + row('[hun_species_made_up]', { 0: 'x'.repeat(40) })
  + row('[made_up_tags]', { 0: '<b>Go</b> {a} {b}' })
  // the game's table is far longer than our file
  + Array.from({ length: 40 }, (_, i) => row(`[made_up_filler_${i}]`, {}, 'filler')).join(''));

function check(ours) {
  const path = join(dir, 'hr_texts.csv');
  writeFileSync(path, ours);
  return spawnSync(process.execPath, [script, path, theirs], { encoding: 'utf8' });
}

test('changed and added texts that keep the values, names and line breaks are accepted', () => {
  // a literal %%; as long as the game's own longest of the key in any language; 32 bytes where that is very short; a backslash before an n beside the line break
  const good = row('[Made_Up_Menu]', { 4: 'Ouvrir la boîte', 7: 'é'.repeat(16) }) + row('[made_up_score]', { 7: '{name}: %d op %.1f m\\n\\\\n' }) + row('[made_up_new]', {}, 'é'.repeat(100))
    + row('[made_up_share]', { 4: '%d%% en tout' }) + row('[made_up_long]', { 7: 'x'.repeat(260) }) + row('[hun_species_made_up_2]', {}, 'x'.repeat(40))
    + row('[made_up_tags]', { 4: '<b>Va</b> {b} {a}' });
  const run = check(good);
  assert.equal(run.stderr, '');
  assert.equal(run.status, 0);
});

const refused = {
  'a changed key': [row('[made_up_menus]', { 4: 'Boîte' }), /not a key of the game's table/],
  'a new key without every language': [row('[made_up_new]', { 0: 'New' }), /a new key needs every language/],
  'a changed English cell': [row('[made_up_menu]', { 0: 'Open the box' }), /English text of the game's key is not changed/],
  'a missing value': [row('[made_up_score]', { 4: '%.1f m\\n{name}' }), /fr_FR: every %/],
  'values in another order': [row('[made_up_score]', { 4: '%.1f %d\\n{name}' }), /fr_FR: every %/],
  ...Object.fromEntries(['% d', '%n', '%ld', '%S', '%1$s', '%', '%%'].map((v) => [`a stray ${v}`, [row('[made_up_menu]', { 4: `a ${v} b` }), /fr_FR: every %/]])),
  'a lost %%': [row('[made_up_share]', { 4: '%d en tout' }), /fr_FR: every %/],
  'a text over the floor of a short key, counted in bytes': [row('[made_up_menu]', { 4: 'é'.repeat(17) }), /34 bytes, at most 32/],
  "a text over the game's own long one": [row('[made_up_long]', { 7: 'x'.repeat(261) }), /261 bytes, at most 260/],
  'a long unit of seconds, which gets no floor': [row('[hun_unit_sec]', { 4: 'xxxx' }), /4 bytes, at most 3/],
  'a new key over 200 bytes': [row('[made_up_new]', {}, 'é'.repeat(101)), /202 bytes, at most 200/],
  'a new species name longer than any': [row('[hun_species_made_up_2]', {}, 'x'.repeat(41)), /41 bytes, at most 40/],
  'a cell of spaces': [row('[made_up_menu]', { 4: '  ' }), /only spaces/],
  'a tab': [row('[made_up_menu]', { 4: 'a\tb' }), /control byte/],
  'the hair key': [row('[hun_gui_hair]', {}, 'x'), /must stay the game's own/],
  'a changed name in braces': [row('[made_up_score]', { 4: '%d %.1f\\n{nom}' }), /fr_FR: the names in/],
  'tags in another order': [row('[made_up_tags]', { 4: '</b>Va<b> {a} {b}' }), /fr_FR: the <tags>/],
  'a name twice': [row('[made_up_tags]', { 4: '<b>Va</b> {a} {a}' }), /fr_FR: the names in/],
  'a lost tag': [row('[made_up_tags]', { 4: '<b>Va {a} {b}' }), /fr_FR: the <tags>/],
  'an added tag': [row('[made_up_menu]', { 4: '<i>Va' }), /fr_FR: the <tags>/],
  'an unfinished tag': [row('[made_up_menu]', { 4: 'a <b' }), /fr_FR: the <tags>/],
  'a lone brace': [row('[made_up_menu]', { 4: 'a { b' }), /fr_FR: the names in/],
  'UTF-16': [Buffer.from('\uFEFF' + row('[made_up_menu]', { 4: 'A' }), 'utf16le'), /not UTF-8/],
  'a NUL byte': [row('[made_up_menu]', { 4: 'a\0b' }), /control byte/],
  'a control byte in a key': [row('[made_up\x01menu]', {}, 'x'), /control byte/],
  'mixed line ends': [row('[made_up_menu]', { 4: 'A' }).replaceAll('\n', '\r\n') + row('[made_up_score]', { 4: '%d %.1f\\n{name}' }), /CR line ends/],
  'CR alone as the line end': [row('[made_up_menu]', { 4: 'A' }).replaceAll('\n', '\r'), /CR line ends/],
  'a short line': [row('[made_up_menu]', { 4: 'A' }) + '#D#\n', /line 2: not a row/],
  'another separator': [row('[made_up_menu]', { 4: 'A' }).replaceAll(',', ';'), /not a row/],
  'plain comma columns': ['[made_up_menu]' + ',x'.repeat(23) + '\n', /not a row/],
  'a column too many': [row('[made_up_menu]', { 4: 'A' }).replaceAll('\n', ',#D##D#\n'), /not a row/],
  'an empty key': [row('', {}, 'x'), /the key is empty/],
  'a cell that ends in #D': [row('[made_up_menu]', { 4: 'a#D' }), /ends in #D/],
  "a backslash at a cell's end": [row('[made_up_menu]', { 4: 'a\\\\' }), /a backslash at the end/],
  'a file larger than the table': [row('[made_up_menu]', { 4: 'A' }).repeat(2000), /more than the game's whole table/],
  'a lost line break': [row('[made_up_score]', { 4: '%d %.1f {name}' }), /fr_FR: not as many line breaks/],
  'a backslash and n for a line break': [row('[made_up_score]', { 4: '%d %.1f\\\\n{name}' }), /fr_FR: not as many line breaks/],
  'another escape': [row('[made_up_menu]', { 4: 'a\\tb' }), /a backslash/],
  "a copy of the game's text": [row('[made_up_menu]', { 4: 'Ouvrir' }), /the game's own text/],
  'the help hint key': [row('[HUN_TOGGLE_HELP]', { 4: 'Aide' }), /must stay the game's own/],
  'a body part key': [row('[hun_gui_body_part_made_up]', {}, 'x'), /must stay the game's own/],
  'a key twice': [row('[made_up_menu]', { 4: 'A' }) + row('[MADE_UP_MENU]', { 7: 'B' }), /there twice/],
  'a row without a text': [row('[made_up_menu]'), /has no text/],
  'a key without brackets': [row('made_up', {}, 'x'), /is not in \[ \]/],
  'a missing cell': [row('[made_up_menu]', { 4: 'A' }).replace(',#D##D#', ''), /not a row/],
  'a blank line': [row('[made_up_menu]', { 4: 'A' }) + '\n' + row('[made_up_score]', { 4: '%d %.1f\\n{name}' }), /line 2: not a row/],
  'no last line end': [row('[made_up_menu]', { 4: 'A' }).slice(0, -1), /no line end/],
  'CR line ends': [row('[made_up_menu]', { 4: 'A' }).replaceAll('\n', '\r\n'), /CR line ends/],
  'a byte order mark': ['\uFEFF' + row('[made_up_menu]', { 4: 'A' }), /byte order mark/],
  'bytes that are not UTF-8': [Buffer.from(row('[made_up_menu]', { 4: 'é' }), 'latin1'), /not UTF-8/],
};

for (const [name, [ours, why]] of Object.entries(refused)) {
  test(`refused: ${name}`, () => {
    const run = check(ours);
    assert.equal(run.status, 1);
    assert.match(run.stderr, why);
  });
}

test('a file that is not the game table is not taken for one', () => {
  const path = join(dir, 'empty.csv');
  writeFileSync(path, 'no rows\n');
  const run = spawnSync(process.execPath, [script, path, path], { encoding: 'utf8' });
  assert.equal(run.status, 1);
  assert.match(run.stderr, /holds no rows/);
});
