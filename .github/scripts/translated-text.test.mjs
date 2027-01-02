// node --test .github/scripts: src/Web/wwwroot/translated-text.js, which keeps the texts Blazor drew in the page while the browser translates it (#2399), against a small stand-in for the page.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

const code = readFileSync(new URL('../../src/Web/wwwroot/translated-text.js', import.meta.url), 'utf8');

/** A page whose changes are reported to the script's observer by turn(), as the browser does after each task. */
function page() {
  let records = [], report;
  class Node {
    static TEXT_NODE = 3; static ELEMENT_NODE = 1;
    childNodes = []; parentNode = null;
    constructor(name, text) { this.nodeName = name; this.nodeType = text === undefined ? 1 : 3; this.text = text; }
    get data() { return this.text; }
    set data(value) { this.text = value; records.push({ type: 'characterData', target: this, addedNodes: [], removedNodes: [] }); }
    get isConnected() { return this === body || !!this.parentNode?.isConnected; }
    get shown() { return this.nodeType === 3 ? this.text : this.childNodes.map(n => n.shown).join(''); }
    insertBefore(node, next) {
      if (node.parentNode) node.parentNode.removeChild(node);
      const at = next ? this.childNodes.indexOf(next) : this.childNodes.length;
      records.push({ type: 'childList', target: this, addedNodes: [node], removedNodes: [], previousSibling: this.childNodes[at - 1] ?? null, nextSibling: next ?? null });
      this.childNodes.splice(at, 0, node); node.parentNode = this;
      return node;
    }
    append(node) { return this.insertBefore(node, null); }
    before(node) { this.parentNode.insertBefore(node, this); }
    remove() { this.parentNode?.removeChild(this); }
    removeChild(node) {
      const at = this.childNodes.indexOf(node);
      this.childNodes.splice(at, 1); node.parentNode = null;
      records.push({ type: 'childList', target: this, addedNodes: [], removedNodes: [node], previousSibling: this.childNodes[at - 1] ?? null, nextSibling: this.childNodes[at] ?? null });
    }
    querySelectorAll() { return this.childNodes.flatMap(n => [...(n.nodeName === 'FONT' ? [n] : []), ...n.querySelectorAll()]); }
  }
  const body = new Node('BODY');
  vm.runInNewContext(code, { Node, document: { body }, MutationObserver: class { constructor(f) { report = f; } observe() { } takeRecords() { const r = records; records = []; return r; } } });
  const turn = () => { for (let i = 0; records.length; i++) { assert.ok(i < 10, 'the script answers its own changes without end'); const r = records; records = []; report(r); } };
  const text = (parent, value) => parent.append(new Node('#text', value));
  const translate = (node, value) => { const font = new Node('FONT'); font.append(new Node('#text', value)); node.parentNode.insertBefore(font, node); node.remove(); turn(); return font; };
  const paragraph = body.append(new Node('P'));
  return { Node, body, paragraph, text, translate, turn };
}

test('a translated text stays in the page, unseen, and can be removed with its translation', () => {
  const { paragraph, text, translate, turn } = page();
  const a = text(paragraph, 'Hello'); turn();
  translate(a, 'Hola');
  assert.equal(paragraph.shown, 'Hola');
  a.parentNode.removeChild(a); turn();  // what Blazor does: fails when the text has no parent
  assert.equal(paragraph.shown, '');
});

test('something drawn before a translated text comes before its translation', () => {
  const { paragraph, text, translate, turn, Node } = page();
  const a = text(paragraph, 'Hello'); turn();
  translate(a, 'Hola');
  a.parentNode.insertBefore(new Node('#text', '1. '), a); turn();
  assert.equal(paragraph.shown, '1. Hola');
});

test('a text the website changes is shown in place of the old translation', () => {
  const { paragraph, text, translate, turn } = page();
  const a = text(paragraph, '1 hunt'); turn();
  translate(a, '1 caza');
  a.data = '2 hunts'; turn();
  assert.equal(paragraph.shown, '2 hunts');
});

test('a text the website empties takes its translation with it', () => {
  const { paragraph, text, translate, turn } = page();
  const a = text(paragraph, 'Saved'); turn();
  translate(a, 'Guardado');
  a.data = ''; turn();
  assert.equal(paragraph.shown, '');
});

test('a part of the page that is removed and put back shows its own texts, not the translation', () => {
  const { body, paragraph, text, translate, turn } = page();
  const a = text(paragraph, 'Hello'); turn();
  translate(a, 'Hola');
  paragraph.remove(); turn();
  body.append(paragraph); turn();
  assert.equal(paragraph.shown, 'Hello');
});

test('taking the translation back shows the text again', () => {
  const { paragraph, text, translate, turn } = page();
  const a = text(paragraph, 'Hello'); turn();
  const font = translate(a, 'Hola');
  font.remove(); turn();
  assert.equal(paragraph.shown, 'Hello');
});

test('a text that Blazor removes beside an older translation stays away', () => {
  const { paragraph, text, translate, turn } = page();
  const a = text(paragraph, 'Hello'), b = text(paragraph, ' world'); turn();
  translate(a, 'Hola');
  b.remove(); turn();
  assert.equal(b.isConnected, false);
  assert.equal(paragraph.shown, 'Hola');
});
