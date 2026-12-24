// The split of server/Server.Tests over the jobs of ci.yml's `server-tests` matrix, by the first letter of the test class's name.
// Shard n runs the classes that start with one of LETTERS[n - 1]; the last shard runs every class the others do not, so a new class always lands in exactly one.
// node .github/scripts/server-shards.mjs filter <shard>          the test runner's arguments, one per line
// node .github/scripts/server-shards.mjs check <all> <ran>...    fails unless the shards together ran the <all> tests of the full listing
import { pathToFileURL } from 'node:url';

// to move time between shards, move letters: any choice runs every test
export const LETTERS = ['ABCDEFGHIJKL', 'MNOPQR'];
export const SHARDS = LETTERS.length + 1;

const classes = (letters) => [...letters].map((letter) => `Resurgence.Server.Tests.${letter}*`);

export function filter(shard) {
  if (!Number.isInteger(shard) || shard < 1 || shard > SHARDS) throw new Error(`no shard ${shard}: there are ${SHARDS}`);
  return shard < SHARDS ? ['--filter-class', ...classes(LETTERS[shard - 1])] : ['--filter-not-class', ...classes(LETTERS.join(''))];
}

export function check(all, ran) {
  if (ran.length !== SHARDS || [all, ...ran].some((n) => !Number.isInteger(n) || n < 1))
    return `expected the full count and ${SHARDS} shard counts, got ${all} and [${ran.join(', ')}]`;
  const sum = ran.reduce((a, b) => a + b);
  return sum === all ? null : `the shards ran ${sum} tests (${ran.join(' + ')}), the project lists ${all}`;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [command, ...args] = process.argv.slice(2);
  if (command === 'filter') console.log(filter(Number(args[0])).join('\n'));
  else if (command === 'check') {
    const [all, ...ran] = args.map(Number);
    const problem = check(all, ran);
    console.log(problem ?? `all ${all} tests ran (${ran.join(' + ')})`);
    if (problem) process.exitCode = 1;
  } else throw new Error('usage: server-shards.mjs filter <shard> | check <all> <ran>...');
}
