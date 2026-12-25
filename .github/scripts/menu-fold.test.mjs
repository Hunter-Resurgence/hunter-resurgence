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
  const nav = { querySelectorAll: s => s === 'details.fold[open]' && details.open ? [details] : [] };
  const details = { open: true, parentNode: nav, querySelector: () => summary };
  const list = { parentNode: nav };
  const link = { closest: s => s === 'a[href]' ? link : s === 'nav.menu ul.items, nav.menu div.entries' ? list : s === 'nav.menu' ? nav : null };
  const button = { closest: s => s === 'nav.menu' ? nav : null };
  const outside = { closest: () => null };
  const logo = { closest: s => s === 'a[href]' ? logo : null };
  const add = (type, f) => { listeners[type] = f; };
  // the first call looks for the folds that are there at the load, to carry them over the first render (the tests below)
  let loaded = false;
  vm.runInNewContext(code, { document: { addEventListener: add, querySelectorAll: s => loaded ? nav.querySelectorAll(s) : [] }, addEventListener: add });
  loaded = true;
  const from = { link, button, outside, logo };
  return { details, state, fire: (type, target, key) => listeners[type]({ target: from[target], key }) };
}

test('folds opened before the circuit connects stay open when the first render replaces them', () => {
  const prerendered = [{ open: false }, { open: false }], interactive = [{ open: false }, { open: false }];
  let shown = prerendered, changed, watching = false;
  class MutationObserver {
    constructor(f) { changed = () => { if (watching) f([], this); }; }
    observe() { watching = true; }
    disconnect() { watching = false; }
  }
  vm.runInNewContext(code, { document: { body: {}, addEventListener: () => {}, querySelectorAll: () => shown }, addEventListener: () => {}, MutationObserver });
  for (const d of prerendered) d.open = true;
  changed(); // another part of the page changed
  shown = interactive;
  changed();
  assert.deepEqual([interactive[0].open, interactive[1].open, watching], [true, true, false]);
});

/** The main menu and the store's categories, both open; `fire` sends an event from a chosen category or from outside. */
function twoFolds() {
  const listeners = {}, focused = [];
  const fold = name => {
    const nav = { querySelectorAll: () => d.open ? [d] : [] };
    const d = { open: true, parentNode: nav, querySelector: () => ({ focus: () => focused.push(name) }) };
    return { nav, d };
  };
  const menu = fold('menu'), store = fold('store');
  const add = (type, f) => { listeners[type] = f; };
  let loaded = false;
  const document = { addEventListener: add, querySelectorAll: () => loaded ? [menu.d, store.d].filter(d => d.open) : [] };
  vm.runInNewContext(code, { document, addEventListener: add });
  loaded = true;
  const category = { closest: s => s === 'a[href]' ? category : s === 'nav.menu' ? store.nav : { parentNode: store.nav } };
  return { menu: menu.d, store: store.d, focused, category, fire: (type, event) => listeners[type](event) };
}

test('a chosen category closes both folds and focuses the store\'s button', () => {
  const p = twoFolds();
  p.fire('click', { target: p.category });
  assert.deepEqual([p.menu.open, p.store.open, p.focused], [false, false, ['store']]);
});

test('the back button closes both folds', () => {
  const p = twoFolds();
  p.fire('popstate', {});
  assert.deepEqual([p.menu.open, p.store.open, p.focused], [false, false, []]);
});

test('Escape among the categories leaves the main menu open', () => {
  const p = twoFolds();
  p.fire('keydown', { target: p.category, key: 'Escape' });
  assert.deepEqual([p.menu.open, p.store.open, p.focused], [true, false, ['store']]);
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
