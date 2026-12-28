// node --test .github/scripts/*.test.mjs
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { check, filter, shards, SUITES } from './test-shards.mjs';

const numbers = (suite) => Array.from({ length: shards(suite) }, (_, i) => i + 1);

// the runner's rule: --filter-class runs a class that matches one of the patterns, --filter-not-class one that matches none
function runs(suite, shard, name) {
  const [option, ...patterns] = filter(suite, shard);
  const matches = patterns.some((pattern) => (pattern.endsWith('*') ? name.startsWith(pattern.slice(0, -1)) : name === pattern));
  return option === '--filter-class' ? matches : !matches;
}

// existing and future names: every first letter, every namespace of the launcher's tests, new ones and deeper ones
const classes = [...'ABCDEFGHIJKLMNOPQRSTUVWXYZ_', 'Ω'].map((c) => `${c}SomeTests`);
const names = {
  server: ['', 'Deeper.'].flatMap((namespace) => classes.map((name) => `Resurgence.Server.Tests.${namespace}${name}`)),
  launcher: ['', 'BackupTool.', 'LauncherApp.', 'RestoreTests.', 'ServicesTests.', 'WebTests.', 'WebTests.Deeper.', 'NewTests.', 'WebTestsToo.'].flatMap(
    (namespace) => classes.map((name) => `Resurgence.Tests.${namespace}${name}`),
  ),
};

test('every test class is in exactly one shard', () => {
  assert.deepEqual(Object.keys(names), Object.keys(SUITES));
  for (const [suite, list] of Object.entries(names))
    for (const name of [...list, 'Another.Namespace.SomeTests'])
      assert.equal(numbers(suite).filter((shard) => runs(suite, shard, name)).length, 1, `${suite}: ${name}`);
});

test('the count check fails when a test or a shard is missing', () => {
  for (const suite of Object.keys(SUITES)) {
    const ran = numbers(suite).map(() => 100);
    const all = 100 * ran.length;
    assert.equal(check(suite, all, ran), null);
    assert.match(check(suite, all, [99, ...ran.slice(1)]), /the project lists/);
    assert.match(check(suite, all, [101, ...ran.slice(1)]), /the project lists/);
    assert.match(check(suite, all, ran.slice(1)), /expected/);
    assert.match(check(suite, all, [...ran.slice(1), NaN]), /expected/);
  }
});

test('an unknown suite or shard is an error', () => {
  assert.throws(() => filter('nothing', 1), /no suite/);
  assert.throws(() => filter('launcher', shards('launcher') + 1), /no shard/);
});
