// node --test .github/scripts: the body script of src/Web/Components/App.razor that closes the folded menu of a narrow window (MenuBar.razor's details element).
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import vm from 'node:vm';

const code = /<script>(\(function\(\)\{function shut.*?)<\/script>/s.exec(readFileSync(new URL('../../src/Web/Components/App.razor', import.meta.url), 'utf8'))[1];

/** A page with one menu whose details element is open; `fire` sends an event from the button, an entry's link or a place outside the menu. */
function page() {
  const listeners = {};
  const state = { focused: false };
  const summary = { focus: () => { state.focused = true; } };
  const details = { open: true, querySelector: () => summary };
  const nav = { querySelector: s => s === 'details.fold[open]' && details.open ? details : null };
  const link = { closest: s => s === 'a[href]' || s === 'nav.menu ul.items' ? link : s === 'nav.menu' ? nav : null };
  const button = { closest: s => s === 'nav.menu' ? nav : null };
  const outside = { closest: () => null };
  const logo = { closest: s => s === 'a[href]' ? logo : null };
  const add = (type, f) => { listeners[type] = f; };
  vm.runInNewContext(code, { document: { addEventListener: add, querySelector: nav.querySelector, querySelectorAll: () => [] }, addEventListener: add });
  const from = { link, button, outside, logo };
  return { details, state, fire: (type, target, key) => listeners[type]({ target: from[target], key }) };
}

test('a menu opened before the circuit connects stays open when the first render replaces it', () => {
  const prerendered = { open: false }, interactive = { open: false };
  let shown = prerendered, changed, watching = false;
  class MutationObserver {
    constructor(f) { changed = () => { if (watching) f([], this); }; }
    observe() { watching = true; }
    disconnect() { watching = false; }
  }
  vm.runInNewContext(code, { document: { body: {}, addEventListener: () => {}, querySelectorAll: () => [shown] }, addEventListener: () => {}, MutationObserver });
  prerendered.open = true;
  changed(); // another part of the page changed
  shown = interactive;
  changed();
  assert.deepEqual([interactive.open, watching], [true, false]);
});

test('Escape inside the menu closes it and focuses the button', () => {
  const p = page();
  p.fire('keydown', 'link', 'Escape');
  assert.deepEqual([p.details.open, p.state.focused], [false, true]);
});

test('another key, or Escape elsewhere on the page, leaves it open', () => {
  const p = page();
  p.fire('keydown', 'link', 'Tab');
  p.fire('keydown', 'outside', 'Escape');
  assert.equal(p.details.open, true);
});

test('a chosen entry closes it; a click on anything else does not', () => {
  const p = page();
  p.fire('click', 'button');
  p.fire('click', 'outside');
  assert.equal(p.details.open, true);
  p.fire('click', 'link');
  assert.deepEqual([p.details.open, p.state.focused], [false, true]);
});

test('a link elsewhere on the page closes it and leaves the focus alone', () => {
  const p = page();
  p.fire('click', 'logo');
  assert.deepEqual([p.details.open, p.state.focused], [false, false]);
});

test('the back button closes it and leaves the focus alone', () => {
  const p = page();
  p.fire('popstate', 'outside');
  assert.deepEqual([p.details.open, p.state.focused], [false, false]);
});
