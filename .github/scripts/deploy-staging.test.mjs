// node --test .github/scripts: the roll-out step of deploy-staging.yml, run whole (ssh and flock run the remote script here, in a temporary HOME) against stub docker and curl:
// which compose files it uses without and with the host's JOIN_ANTICHEAT switch, and that a switch that cannot work changes and stops nothing (docs/deploy.md, "Staging").
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { test } from 'node:test';
import { fileURLToPath } from 'node:url';

const root = fileURLToPath(new URL('../../', import.meta.url));
const file = name => readFileSync(join(root, name), 'utf8');
// the `run: |` block of the step, ten spaces deep in the file
const step = /- name: Roll out\n[\s\S]*?\n        run: \|\n((?:(?: {10}.*)?\n)+)/.exec(file('.github/workflows/deploy-staging.yml'))[1].replace(/^ {10}/gm, '');

const stubs = {
  'ssh-keyscan': '',
  ssh: 'exec bash -c "$4"', // ssh -i <key> <user@host> <command>
  flock: 'shift 5; exec "$@"', // flock -w 600 -E 75 <lock> <command>
  sleep: '',
  curl: 'while [ $# -gt 0 ]; do [ "$1" != -o ] || echo ok > "$2"; shift; done; printf 200',
  docker: `echo "$*" >> "$LOG"
case "$*" in
  "network inspect anticheat") [ -n "$NETWORK" ];;
  "run --rm -i "*) cat > /dev/null;;
  "run "*) echo keep;;
  *"{{(index"*) echo 127.0.0.1;;
  "inspect "*|"image inspect "*) echo image;;
  *" ps -q "*) echo id;;
esac`,
};

/** Runs the step on a host whose ~/staging/.env ends with `lines` and that has (`network`) or has not the network anticheat. */
function rollOut({ lines = '', network = false } = {}) {
  const home = mkdtempSync(join(tmpdir(), 'staging-'));
  try {
    const staging = join(home, 'staging'), bin = join(home, 'bin'), log = join(home, 'log');
    mkdirSync(staging);
    mkdirSync(bin);
    for (const [name, body] of Object.entries(stubs)) {
      writeFileSync(join(bin, name), `#!/bin/sh\n${body}\n`);
      chmodSync(join(bin, name), 0o755);
    }
    const env = `SERVER_DIR=/srv\nSITE_DOMAIN=site.test\n${lines}`;
    writeFileSync(join(staging, '.env'), env);
    writeFileSync(join(staging, 'compose.yml'), 'old');
    writeFileSync(log, '');
    const image = part => `ghcr.io/owner/repo-${part}@sha256:${'0'.repeat(64)}`;
    const result = spawnSync('bash', ['-ec', step], {
      cwd: root,
      encoding: 'utf8',
      env: {
        ...process.env, HOME: home, PATH: `${bin}:${process.env.PATH}`, LOG: log, NETWORK: network ? '1' : '', GITHUB_STEP_SUMMARY: join(home, 'summary'),
        DEPLOY_HOST: 'host', DEPLOY_USER: 'user', DEPLOY_KEY: 'key', SHA: 'a'.repeat(40), WEB_IMAGE: image('web'), SERVER_IMAGE: image('server'),
      },
    });
    const files = Object.fromEntries(readdirSync(staging).sort().map(name => [name, readFileSync(join(staging, name), 'utf8')]));
    const calls = readFileSync(log, 'utf8').replaceAll(staging, '.').split('\n').filter(Boolean);
    return { status: result.status, out: result.stdout + result.stderr, env, files, names: Object.keys(files), calls, compose: calls.filter(c => c.startsWith('compose ')) };
  } finally {
    rmSync(home, { recursive: true, force: true });
  }
}

const options = { skip: process.platform === 'win32' && 'needs a POSIX shell' };
const staging = file('deploy/compose.staging.yml'), anticheat = file('deploy/compose.staging.anticheat.yml');

/** The compose calls of a whole roll-out, with `add(file)` after each compose file. */
const rollOutCalls = add => {
  const validate = `compose -p staging -f compose.new.yml ${add('compose.anticheat.new.yml')}--env-file .env.new config -q`;
  const pull = `compose -p staging -f ./compose.new.yml ${add('./compose.anticheat.new.yml')}--env-file .env.new pull`;
  const dc = `compose -p staging -f ./compose.yml ${add('./compose.anticheat.yml')}`;
  const ids = [`${dc}ps -q staging-web`, `${dc}ps -q staging-server`];
  return [validate, pull, `${dc}up -d --wait --wait-timeout 360`, ...ids, ...ids];
};

test('without the switch only compose.yml is used and the network is not looked for', options, () => {
  for (const lines of ['', 'JOIN_ANTICHEAT=0\n', 'JOIN_ANTICHEAT=\n', 'JOIN_ANTICHEAT=1\nJOIN_ANTICHEAT=0\n']) {
    const run = rollOut({ lines, network: true });
    assert.equal(run.status, 0, run.out);
    assert.deepEqual(run.compose, rollOutCalls(() => ''));
    assert.ok(!run.calls.some(c => c.includes('anticheat')), run.calls.join('\n'));
    assert.deepEqual(run.names, ['.env', 'compose.yml', 'deployed-sha']);
    assert.equal(run.files['compose.yml'], staging);
  }
});

test('with the switch every compose call adds the anti-cheat file, and the switch stays in .env', options, () => {
  const run = rollOut({ lines: 'JOIN_ANTICHEAT=1\n', network: true });
  assert.equal(run.status, 0, run.out);
  assert.deepEqual(run.compose, rollOutCalls(f => `-f ${f} `));
  assert.deepEqual(run.names, ['.env', 'compose.anticheat.yml', 'compose.yml', 'deployed-sha']);
  assert.equal(run.files['compose.yml'], staging);
  assert.equal(run.files['compose.anticheat.yml'], anticheat);
  assert.match(run.files['.env'], /^JOIN_ANTICHEAT=1$/m);
});

test('a switch without the network, or with another value, fails with its reason before anything is written or stopped', options, () => {
  for (const [lines, network, reason] of [
    ['JOIN_ANTICHEAT=1\n', false, /::error::.*no Docker network anticheat.*nothing changed/],
    ['JOIN_ANTICHEAT=yes\n', true, /::error::JOIN_ANTICHEAT .*neither 1 nor 0: nothing changed/],
  ]) {
    const run = rollOut({ lines, network });
    assert.notEqual(run.status, 0);
    assert.match(run.out, reason);
    assert.deepEqual(run.calls.filter(c => c !== 'network inspect anticheat'), []);
    assert.deepEqual(run.files, { '.env': run.env, 'compose.yml': 'old' });
  }
});
