// node --test tools/checks/docs-links.test.mjs: made-up pages in a repository of their own.
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const script = fileURLToPath(new URL('docs-links.mjs', import.meta.url));
// without the variables a git hook sets, which would point git at this repository
const env = Object.fromEntries(Object.entries(process.env).filter(([k]) => !k.startsWith('GIT_')));

function check(pages, args = []) {
  const dir = mkdtempSync(join(tmpdir(), 'docs-links-'));
  try {
    for (const [name, text] of Object.entries(pages)) {
      mkdirSync(dirname(join(dir, name)), { recursive: true });
      writeFileSync(join(dir, name), text);
    }
    for (const git of [['init', '-q'], ['add', '-A']]) execFileSync('git', git, { cwd: dir, env });
    return spawnSync(process.execPath, [script, ...args], { cwd: dir, env, encoding: 'utf8' });
  } finally {
    rmSync(dir, { recursive: true, force: true });
  }
}
const lines = (...l) => l.join('\n') + '\n';

test("headings get GitHub's anchors", () => {
  const run = check({
    'docs/a.md': lines(
      '# Twice', '## Twice', '## Twice-1', '## Twice',
      '## `admin x [--apply]`: what it does?', '## The [linked](../b%20c.txt) *word* and _other_ snake_case', '## Ünïcode — Ärger & co. ##',
      'Setext title', '---', '> ### Quoted', '<a id="Explicit"></a><a name="named"></a>',
      '[1](#twice) [2](#twice-1) [3](#twice-1-1) [4](#twice-2)',
      '[5](#admin-x---apply-what-it-does) [6](#the-linked-word-and-other-snake_case) [7](#%C3%BCn%C3%AFcode--%C3%A4rger--co)',
      '[8](#setext-title) [9](#quoted) [10](#Explicit) [11](#named) [12](a.md#ünïcode--ärger--co) [13](../docs/#here) [14](..)',
    ),
    'docs/README.md': '# Here\n',
    'b c.txt': '',
  });
  assert.equal(run.stderr, '');
  assert.equal(run.status, 0);
});

test('the space beside a removed image or tag stays in the anchor', () => {
  const run = check({
    'a.md': lines(
      '## <a id="run"></a> Run it', '## <img src="a.md"> Install', '## ![](a.md) Logo',
      '[1](#-run-it) [2](#-install) [3](#-logo) [4](#run)',
      '[5](#install)',
    ),
  });
  assert.deepEqual(run.stderr.trim().split('\n'), ['docs-links: a.md:5: #install: no anchor #install in a.md']);
});

test('what is left beside a removed tag or comment is text, not a new tag', () => {
  const run = check({
    'a.md': lines(
      '## <<b>b> nested', '## <!<!-- x -->-- y --> twice', '## open <!-- comment', '## a<b>_bold_</b>',
      '[1](#b-nested) [2](#---y----twice) [3](#open----comment) [4](#abold)',
    ),
  });
  assert.equal(run.stderr, '');
});

test('an id on any tag is an anchor', () => {
  const run = check({
    'a.md': lines('<h2 id="setup">Setup</h2>', '<div id="ports"></div> <span id="keys"></span>', '<p id=\'p\'>x</p> <details id="more"></details>', '[1](#setup) [2](#ports) [3](#keys) [4](#p) [5](#more)'),
  });
  assert.equal(run.stderr, '');
});

test('indented code blocks hold no links, indented list text does', () => {
  const run = check({
    'a.md': lines(
      'text', '', '    [code](none.md)', '', '    ```', '    [code](none.md)', '## Title', '    [code](none.md)',
      '', '- item', '', '      [code in an item](none.md)', '', '    [text of the item](item.md)', '- outer', '  - inner', '', '    [text of the inner item](inner.md)',
      '', 'paragraph', '    [its continuation](more.md)', '', '    [code after the list](none.md)',
    ),
  });
  assert.deepEqual(run.stderr.trim().split('\n').map((l) => l.match(/: (\S+): no file/)[1]), ['item.md', 'inner.md', 'more.md']);
});

test('a definition needs a whole line at the start of a block', () => {
  const run = check({
    'a.md': lines('[Note]: this needs a restart.', '', 'A paragraph', '[x]: y', '', '[one]: one.md "title"', "> [two]: two.md", '[three]: <three.md> (title)'),
  });
  assert.deepEqual(run.stderr.trim().split('\n').map((l) => l.match(/: (\S+): no file/)[1]), ['one.md', 'two.md', 'three.md']);
});

test('escapes and entities in targets are read as GitHub reads them', () => {
  const run = check({
    'my_file.md': '# A & B\n',
    'a&b.md': '',
    'a.md': lines('[1](my\\_file.md) [2](a&amp;b.md) [3](a&#38;b.md) [4](<my\\_file.md#a--b>) <a href="a&#x26;b.md">5</a>', '', '[r]: my\\_file.md'),
  });
  assert.equal(run.stderr, '');
});

test('a missing file or anchor is reported with its file and line, whatever the arguments', () => {
  const run = check(
    {
      'README.md': '# Top\n',
      'docs/a.md': lines(
        'text', '![picture](img/none.png)', '[case](../readme.md)', '[x](../README.md#gone)', '', '[ref]: none.md', '<img src="none.svg">',
        '| `a` | [![i](../README.md)](gone/) |', '[site](../../../issues) [releases](../../../releases/latest) [one ../ too many](../../README.md)', '## Once', '[y](#once-1)',
      ),
    },
    ['README.md'],
  );
  assert.equal(run.status, 1);
  assert.deepEqual(run.stderr.trim().split('\n').map((l) => l.match(/^docs-links: docs\/a\.md:(\d+): (\S+):/).slice(1).join(' ')), [
    '2 img/none.png', '3 ../readme.md', '4 ../README.md#gone', '6 none.md', '7 none.svg', '8 gone/', '9 ../../README.md', '11 #once-1',
  ]);
});

test('code, comments and external links are not looked at', () => {
  const run = check({
    'a.md': lines(
      '```md', '# Not a heading', '[x](none.md)', '```', '- item:', '  ~~~~', '  ~~~', '  [x](none.md)', '  ~~~~',
      'inline `[x](none.md)` and ``a ` [x](none.md)`` and `over', 'two lines [x](none.md)`', '<!--', '[x](none.md)', '-->',
      '[web](https://example.invalid/x#y) [mail](mailto:a@example.invalid) [no scheme](//example.invalid)',
    ),
  });
  assert.equal(run.stderr, '');
  assert.equal(run.status, 0);
});

test('a heading in a fence gives no anchor, a lone backtick hides no link', () => {
  const run = check({ 'a.md': lines('```', '# Fenced', '```', '- a ` alone', '- [x](#fenced) `b`') });
  assert.equal(run.status, 1);
  assert.match(run.stderr, /a\.md:5: #fenced: no anchor/);
});
