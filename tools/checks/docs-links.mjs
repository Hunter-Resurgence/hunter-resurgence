// node tools/checks/docs-links.mjs: every relative link and image in the tracked .md files points to a tracked file or folder, and every
// #anchor exists there. It always reads all of them, whatever the arguments: a removed heading or file breaks links in pages nobody changed.
import { readFileSync } from 'node:fs';
import { posix } from 'node:path';
import { done, files } from './lib.mjs';

const tracked = new Set(files([]));
const folders = new Set(['.']);
for (const f of tracked) for (let d = posix.dirname(f); !folders.has(d); d = posix.dirname(d)) folders.add(d);

const named = { amp: '&', lt: '<', gt: '>', quot: '"', apos: "'", nbsp: '\u00a0' };
const entities = (s) =>
  s.replace(/&(?:#(\d{1,6})|#[xX]([0-9a-fA-F]{1,5})|(amp|lt|gt|quot|apos|nbsp));/g, (_, dec, hex, name) => (name ? named[name] : String.fromCodePoint(dec ? Number(dec) : parseInt(hex, 16))));

// GitHub's anchor for a heading: the text as it is shown, lowercased, only letters, numbers, _, - and spaces, spaces as -.
// Trimmed before anything is taken out: the space beside a removed image or tag becomes a - there.
function slug(heading) {
  const kept = [];
  const keep = (s) => `\0${kept.push(s) - 1}\0`;
  return entities(heading
    .trim()
    .replace(/(?<!`)(`+)(?!`)([\s\S]*?)(?<!`)\1(?!`)|\\([!-/:-@[-`{-~])/g, (_, ticks, code, escaped) => keep(escaped ?? code))
    .replace(/!\[[^\]]*\](\([^)]*\)|\[[^\]]*\])/g, '')
    .replace(/\[((?:[^[\]]|\[[^\]]*\])*)\](\([^()]*(?:\([^()]*\)[^()]*)*\)|\[[^\]]*\])/g, '$1')
    .replace(/<(https?:[^>]*)>/g, '$1')
    .replace(/<\/?[a-z][^>]*>|<!--.*?-->/gi, () => keep('')) // its place is held, so the text on both sides of it does not become a new tag
    .replace(/(?<![\p{L}\p{N}])(_{1,3})(?=\S)(.+?)(?<=\S)\1(?![\p{L}\p{N}])/gu, '$2')
  )
    .replace(/\0(\d+)\0/g, (_, i) => kept[i])
    .toLowerCase()
    .replace(/[^\p{L}\p{M}\p{N}\p{Pc} -]/gu, '')
    .replaceAll(' ', '-');
}

// the links (with their line) and the anchors of one page; code and comments hold neither
function parse(path) {
  const lines = readFileSync(path, 'utf8').replace(/^\uFEFF/, '').split(/\r?\n/);
  const links = [];
  const anchors = new Set();
  const used = new Map();
  const heading = (text) => {
    const base = slug(text);
    let anchor = base;
    while (used.has(anchor)) {
      used.set(base, used.get(base) + 1);
      anchor = `${base}-${used.get(base)}`;
    }
    used.set(anchor, 0);
    anchors.add(anchor);
  };

  // a block is what inline code can span: a paragraph, one list item, one table row or one heading
  let block = [];
  let start = 0;
  const flush = () => {
    if (!block.length) return;
    const text = block.join('\n').replace(/\\[\s\S]|(?<!`)(`+)(?!`)[\s\S]*?(?<!`)\1(?!`)|`+|<!--[\s\S]*?-->/g,
      (m) => (m[0] === '\\' || /^`+$/.test(m) ? m : m.replace(/[^\n]/g, ' ')));
    const link = (at, to) => links.push({ line: start + text.slice(0, at).split('\n').length, to: entities(to) });
    // a target as Markdown writes it: maybe in <>, with backslash escapes
    const written = (at, to) => link(at, to.replace(/^<(.*)>$/, '$1').replace(/\\([!-/:-@[-`{-~])/g, '$1'));
    // inline links and images; the text before "](" is not looked at, so a linked image gives both
    for (const m of text.matchAll(/(?<!\\)\]\(\s*(<[^<>\n]*>|(?:\\.|[^\s()\\]|\((?:\\.|[^\s()\\])*\))*)(?:\s+(?:"[^"]*"|'[^']*'|\([^()]*\)))?\s*\)/g)) written(m.index, m[1]);
    // reference definitions: only at the start of a block (they cannot interrupt a paragraph), only a title after the target
    const definition = /(?: {0,3}> ?)* {0,3}\[(?!\^)(?:\\.|[^\]\\\n])+\]:[ \t]*(<[^<>\n]*>|\S+)(?:[ \t]+(?:"[^"\n]*"|'[^'\n]*'|\([^()\n]*\)))?[ \t]*(?:\n|$)/y;
    for (let m; (m = definition.exec(text)); ) written(m.index, m[1]);
    for (const m of text.matchAll(/<(?:a|img|source)\b[^>]*?\s(?:href|src)\s*=\s*(["'])(.*?)\1/gi)) link(m.index, m[2]);
    for (const m of text.matchAll(/<(?:[a-z][a-z0-9-]*\b[^<>]*?\sid|a\b[^<>]*?\sname)\s*=\s*(["'])(.*?)\1/gi)) anchors.add(m[2]);
    for (const m of text.matchAll(/<h([1-6])\b[^>]*>([\s\S]*?)<\/h\1>/gi)) heading(m[2]);
    block = [];
  };
  const add = (line, i) => {
    if (!block.length) start = i;
    block.push(line);
  };

  let fence = null;
  let comment = false;
  const lists = []; // the text columns of the open list items: indented code starts four columns further in
  let i = 0;
  if (lines[0] === '---') i = lines.indexOf('---', 1) + 1; // front matter
  for (; i < lines.length; i++) {
    const line = lines[i];
    const bare = line.replace(/^(?: {0,3}> ?)+/, '');
    if (fence) {
      const end = bare.match(/^\s*(`{3,}|~{3,})\s*$/);
      if (end && end[1].startsWith(fence)) fence = null;
      continue;
    }
    if (comment) {
      comment = !line.includes('-->');
      continue;
    }
    if (/^\s*<!--/.test(bare) && !bare.includes('-->')) {
      flush();
      comment = true;
      continue;
    }
    if (bare.trim()) {
      const indent = bare.match(/^[ \t]*/)[0].replaceAll('\t', '    ').length;
      if (!block.length || /^\s*(#|```|~~~)/.test(bare)) while (lists.at(-1) > indent) lists.pop();
      if (!block.length && indent >= (lists.at(-1) ?? 0) + 4) continue; // indented code
      const item = bare.match(/^\s*([-*+]|\d+[.)])(\s+)/);
      if (item) {
        while (lists.at(-1) > indent) lists.pop();
        lists.push(indent + item[1].length + (item[2].length > 4 ? 1 : item[2].length));
      }
    }
    const open = bare.match(/^\s*(?:(?:[-*+]|\d+[.)])\s+)?(`{3,}(?=[^`]*$)|~{3,})/);
    if (open) {
      flush();
      fence = open[1];
      continue;
    }
    const atx = bare.match(/^ {0,3}(?:(?:[-*+]|\d+[.)])\s+)?#{1,6}(?:\s+|$)(.*)$/);
    if (atx) {
      flush();
      heading(atx[1].replace(/(^|\s)#+\s*$/, ''));
      add(line, i);
      flush();
    } else if (block.length && /^ {0,3}(=+|-+)\s*$/.test(bare) && !/^\s*([-*+>|<]|\d+[.)]\s)/.test(block[0])) {
      heading(block.map((l) => l.trim()).join(' '));
      flush();
    } else if (!bare.trim()) {
      flush();
    } else {
      if (/^\s*([-*+]\s|\d+[.)]\s|\|)/.test(bare)) flush();
      add(line, i);
    }
  }
  flush();
  return { links, anchors };
}

const pages = new Map();
const page = (path) => pages.get(path) ?? pages.set(path, parse(path)).get(path);
const decode = (s) => {
  try {
    return decodeURIComponent(s);
  } catch {
    return s;
  }
};

const problems = [];
for (const f of tracked) {
  if (!f.endsWith('.md')) continue;
  for (const { line, to } of page(f).links) {
    if (!to || /^([a-z][a-z0-9+.-]+:|\/\/)/i.test(to)) continue; // external
    const hash = to.indexOf('#');
    const [path, query] = (hash < 0 ? to : to.slice(0, hash)).split('?');
    const anchor = hash < 0 ? '' : decode(to.slice(hash + 1));
    // a leading / is the repository's root, as GitHub reads it
    let target = !path ? f : posix.normalize(path.startsWith('/') ? `.${decode(path)}` : posix.join(posix.dirname(f), decode(path))).replace(/(?<=.)\/$/, '');
    // two levels above the root are the repository's own site pages, as ../../issues from a page in the root
    if (/^\.\.\/\.\.\/(issues|pulls?|releases|discussions|actions|wiki)(\/|$)/.test(target)) continue;
    if (!tracked.has(target) && !folders.has(target)) {
      problems.push(`${f}:${line}: ${to}: no file or folder ${target}`);
      continue;
    }
    if (!anchor || query === 'plain=1') continue;
    if (folders.has(target)) target = posix.join(target, 'README.md');
    else if (!target.endsWith('.md')) continue; // line anchors of source files
    if (!tracked.has(target) || !page(target).anchors.has(anchor)) problems.push(`${f}:${line}: ${to}: no anchor #${anchor} in ${target}`);
  }
}
done('docs-links', problems);
