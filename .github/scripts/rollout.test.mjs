// node --test .github/scripts: deploy/rollout.sh run whole in a temporary folder against stub docker, curl, date and sleep (the stub clock moves only on sleep): which images a roll-out
// leaves on the host (docs/deploy.md, "Images on the VPS"). The health check and the rollback are ci.yml's "Roll-out script with stubbed docker".
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { chmodSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { after, test } from 'node:test';
import { fileURLToPath } from 'node:url';

const script = fileURLToPath(new URL('../../deploy/rollout.sh', import.meta.url)).replaceAll('\\', '/');
const parts = ['web', 'server', 'natpt'];
const repo = part => `ghcr.io/owner/repo-${part}`;

// containers: "<container id> <image id> <image name>" a line; images-<part>: "<tag> <image id>" a line, newest image first
const stubs = {
  docker: `echo "docker $*" >> log
case "$*" in
  "compose ps -a"*) printf '%b' "\${PS:-web running healthy\\\\nserver running healthy\\\\ncaddy running\\\\n}";;
  "ps -aq") [ -z "\${PSFAIL:-}" ] || exit 1; awk '{print $1}' containers;;
  "inspect "*) awk '{print $2, $3}' containers;;
  "images "*) for a; do last=$a; done; cat "images-\${last##*-}";;
  "rmi "*)
    shift; s=0
    for ref; do
      if [ "$ref" = "\${RMI_FAIL:-}" ]; then echo "conflict: unable to remove $ref" >&2; s=1; continue; fi
      r=\${ref%:*}; sed -i "/^\${ref##*:} /d" "images-\${r##*-}"
    done
    exit $s;;
esac`,
  curl: 'echo 200',
  date: 'cat now',
  sleep: 'echo $(($(cat now) + $1)) > now',
};

const folders = [];
after(() => { for (const f of folders) rmSync(f, { recursive: true, force: true }); });

/** A host folder as ~/web: stubs in bin, the .env of the version that runs (`running`), and files of `files`. */
function host({ running = 'c', natpt = running, files = {} } = {}) {
  const dir = mkdtempSync(join(tmpdir(), 'rollout-'));
  folders.push(dir);
  mkdirSync(join(dir, 'bin'));
  for (const [name, body] of Object.entries(stubs)) {
    writeFileSync(join(dir, 'bin', name), `#!/bin/sh\n${body}\n`);
    chmodSync(join(dir, 'bin', name), 0o755);
  }
  const env = ['SITE_DOMAIN=site.test', ...parts.flatMap(p => [`${p.toUpperCase()}_IMAGE=${repo(p)}`, `${p.toUpperCase()}_TAG=${p === 'natpt' ? natpt : running}`])];
  for (const [name, content] of Object.entries({ '.env': env.join('\n') + '\n', containers: '', now: '1800000000\n', log: '', ...files })) writeFileSync(join(dir, name), content);
  return dir;
}

const read = (dir, name) => readFileSync(join(dir, name), 'utf8');

/** `sh deploy/rollout.sh <args>` in `dir`, the stubs first in PATH (set inside sh: a Windows sh puts its own folders in front of an inherited PATH). */
function rollout(dir, args, env = {}) {
  const result = spawnSync('sh', ['-c', 'PATH="$PWD/bin:$PATH" exec sh "$0" "$@"', script, ...args], { cwd: dir, encoding: 'utf8', env: { ...process.env, ...env }, timeout: 60_000 });
  return { status: result.status, out: result.stdout + result.stderr };
}

// ---- the images a roll-out leaves ----

/** Every repository with these tags, newest image first; a tag's image id is `<part>-<tag>`, unless `ids` names it. */
const images = (tags, ids = {}) => Object.fromEntries(parts.map(p => [`images-${p}`, tags.map(t => `${t} ${ids[t] ?? `sha256:${p}-${t}`}\n`).join('')]));
const left = (dir, part) => read(dir, `images-${part}`).split('\n').filter(Boolean).map(l => l.split(' ')[0]).sort();
const history = (...versions) => versions.map(v => `${v} ${v} ${v}\n`).join('');

test('the running version and the two before it stay in each repository, and the history gains the roll-out', () => {
  const dir = host({ running: 'd', files: { ...images(['e', 'd', 'c', 'b', 'a']), versions: history('a', 'b', 'c', 'd') } });
  const r = rollout(dir, ['e']);
  assert.equal(r.status, 0, r.out);
  for (const p of parts) assert.deepEqual(left(dir, p), ['c', 'd', 'e'], p);
  assert.equal(read(dir, 'versions'), history('a', 'b', 'c', 'd', 'e'));
});

test('a rollback deploy keeps the older version it runs, the one it left and the one before, whatever the age of the images', () => {
  // d was deployed after b and c; rolling back to b: the newest images are not the ones that ran
  const dir = host({ running: 'd', files: { ...images(['bad', 'd', 'c', 'b', 'a']), versions: history('a', 'b', 'c', 'd') } });
  assert.equal(rollout(dir, ['b']).status, 0);
  for (const p of parts) assert.deepEqual(left(dir, p), ['b', 'c', 'd'], p);
});

test('the punch-through image keeps its own three versions when the last releases did not change it', () => {
  const dir = host({ running: 'd', natpt: 'f3', files: { ...images(['e', 'd', 'c', 'b']), 'images-natpt': 'f3 i3\nf2 i2\nf1 i1\nf0 i0\n', versions: 'a a f1\nb b f2\nc c f3\nd d f3\n' } });
  assert.equal(rollout(dir, ['e', 'f3']).status, 0);
  assert.deepEqual(left(dir, 'natpt'), ['f1', 'f2', 'f3']);
  assert.deepEqual(left(dir, 'server'), ['c', 'd', 'e']);
});

test('without a history the running, the replaced and the newest other image stay', () => {
  const dir = host({ running: 'b', files: images(['e', 'd', 'c', 'b', 'a']) });
  assert.equal(rollout(dir, ['e']).status, 0);
  for (const p of parts) assert.deepEqual(left(dir, p), ['b', 'd', 'e'], p);
});

test('fewer than three versions: nothing is removed', () => {
  const dir = host({ running: 'a', files: images(['b', 'a']) });
  assert.equal(rollout(dir, ['b']).status, 0);
  for (const p of parts) assert.deepEqual(left(dir, p), ['a', 'b'], p);
  assert.ok(!read(dir, 'log').includes('docker rmi'));
});

test('an image a container uses stays, by id or by name; a second name of a kept image goes; an untagged staging image is left alone', () => {
  const same = { e: 'sha256:same', a: 'sha256:same' };
  const files = images(['e', 'd', 'c', 'b', 'a'], same);
  files['images-server'] += '<none> sha256:staging-digest\n';
  files['images-web'] += 'z sha256:web-z\n';
  const containers = `c1 sha256:server-b ${repo('server')}@sha256:x\nc2 sha256:elsewhere ${repo('web')}:z\nc3 sha256:same ${repo('web')}:e\n`;
  const dir = host({ running: 'd', files: { ...files, containers, versions: history('a', 'b', 'c', 'd') } });
  assert.equal(rollout(dir, ['e']).status, 0);
  assert.deepEqual(left(dir, 'server'), ['<none>', 'b', 'c', 'd', 'e']);
  assert.deepEqual(left(dir, 'web'), ['c', 'd', 'e', 'z']);
});

test('a failed docker rmi warns, removes the rest and does not fail the roll-out', () => {
  const dir = host({ running: 'd', files: { ...images(['e', 'd', 'c', 'b', 'a']), versions: history('a', 'b', 'c', 'd') } });
  const r = rollout(dir, ['e'], { RMI_FAIL: `${repo('web')}:a` });
  assert.equal(r.status, 0, r.out);
  assert.match(r.out, /::warning::not every old image of ghcr\.io\/owner\/repo-web was removed/);
  assert.deepEqual(left(dir, 'web'), ['a', 'c', 'd', 'e']);
  assert.deepEqual(left(dir, 'server'), ['c', 'd', 'e']);
});

test('containers that cannot be listed: nothing is removed', () => {
  const dir = host({ running: 'd', files: images(['e', 'd', 'c', 'b', 'a']) });
  assert.equal(rollout(dir, ['e'], { PSFAIL: '1' }).status, 0);
  assert.ok(!read(dir, 'log').includes('docker rmi'));
});

test('a failed roll-out removes no image and records no version', () => {
  const dir = host({ running: 'd', files: { ...images(['e', 'd', 'c', 'b', 'a']), versions: history('a', 'b', 'c', 'd') } });
  assert.equal(rollout(dir, ['e'], { PS: 'web running healthy\\nserver restarting \\ncaddy running\\n' }).status, 1);
  assert.ok(!read(dir, 'log').includes('docker rmi'));
  assert.equal(read(dir, 'versions'), history('a', 'b', 'c', 'd'));
});
