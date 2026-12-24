// node --test .github/scripts/*.test.mjs
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { check, filter, SHARDS } from './server-shards.mjs';

const shards = Array.from({ length: SHARDS }, (_, i) => i + 1);

// the runner's rule: --filter-class runs a class that matches one of the patterns, --filter-not-class one that matches none
function runs(shard, name) {
  const [option, ...patterns] = filter(shard);
  const matches = patterns.some((p) => name.startsWith(p.slice(0, -1)));
  return option === '--filter-class' ? matches : !matches;
}

test('every test class is in exactly one shard', () => {
  const names = [...'ABCDEFGHIJKLMNOPQRSTUVWXYZ_', 'Ω'].map((c) => `Resurgence.Server.Tests.${c}SomeTests`);
  names.push('Resurgence.Server.Tests.Deeper.SomeTests', 'Another.Namespace.SomeTests');
  for (const name of names) assert.equal(shards.filter((shard) => runs(shard, name)).length, 1, name);
});

test('the count check fails when a test or a shard is missing', () => {
  const ran = shards.map(() => 100);
  const all = 100 * SHARDS;
  assert.equal(check(all, ran), null);
  assert.match(check(all + 1, ran), /ran/);
  assert.match(check(all - 1, ran), /ran/);
  assert.match(check(all, ran.slice(1)), /expected/);
  assert.match(check(all, [...ran.slice(1), NaN]), /expected/);
});
