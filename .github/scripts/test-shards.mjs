// The split of a test project over the jobs of one of ci.yml's matrices, by the test class's full name: suite `server` is server/Server.Tests
// (`server-tests`), suite `launcher` is tests/Resurgence.Tests (`launcher-tests`).
// Shard n of a suite runs the classes that match one of its patterns[n - 1]; its last shard runs every class the others do not, so a new class always lands in exactly one.
// node .github/scripts/test-shards.mjs filter <suite> <shard>          the test runner's arguments, one per line
// node .github/scripts/test-shards.mjs check <suite> <all> <ran>...    fails unless the shards together ran the <all> tests of the full listing
import { pathToFileURL } from 'node:url';

const classes = (namespace, letters) => [...letters].map((letter) => `${namespace}.${letter}*`);

// to move time between shards, move letters or namespaces: any choice runs every test
export const SUITES = {
  server: [classes('Resurgence.Server.Tests', 'ACDEFGHIJKL'), classes('Resurgence.Server.Tests', 'MNOPQR')],
  // launcher shard 1 also builds the whole solution, so it gets the shorter part of the tests: no LauncherApp, BackupTool or WebTests.G* (the game pages)
  launcher: [['Resurgence.Tests.RestoreTests.*', 'Resurgence.Tests.ServicesTests.*', ...classes('Resurgence.Tests.WebTests', 'ABCDEFHIJKLMNOPQRSTUVWXYZ')]],
};

export function shards(suite) {
  if (!Object.hasOwn(SUITES, suite)) throw new Error(`no suite ${suite}: there are ${Object.keys(SUITES).join(', ')}`);
  return SUITES[suite].length + 1;
}

export function filter(suite, shard) {
  const last = shards(suite);
  if (!Number.isInteger(shard) || shard < 1 || shard > last) throw new Error(`no shard ${shard}: ${suite} has ${last}`);
  return shard < last ? ['--filter-class', ...SUITES[suite][shard - 1]] : ['--filter-not-class', ...SUITES[suite].flat()];
}

export function check(suite, all, ran) {
  const count = shards(suite);
  if (ran.length !== count || [all, ...ran].some((n) => !Number.isInteger(n) || n < 1))
    return `expected the full count and ${count} shard counts, got ${all} and [${ran.join(', ')}]`;
  const sum = ran.reduce((a, b) => a + b);
  return sum === all ? null : `the shards ran ${sum} tests (${ran.join(' + ')}), the project lists ${all}`;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [command, suite, ...args] = process.argv.slice(2);
  if (command === 'filter') console.log(filter(suite, Number(args[0])).join('\n'));
  else if (command === 'check') {
    const [all, ...ran] = args.map(Number);
    const problem = check(suite, all, ran);
    console.log(problem ?? `all ${all} tests ran (${ran.join(' + ')})`);
    if (problem) process.exitCode = 1;
  } else throw new Error('usage: test-shards.mjs filter <suite> <shard> | check <suite> <all> <ran>...');
}
