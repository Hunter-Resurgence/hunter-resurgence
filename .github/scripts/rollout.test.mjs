// node --test .github/scripts: deploy/rollout.sh run whole in a temporary folder against stub docker, curl, date, sleep and nohup (the stub clock moves only on sleep): which images a
// roll-out leaves on the host (docs/deploy.md, "Images on the VPS"), the order it recreates the containers in, the pages it waits for and what it records (docs/deploy.md, "The roll-out's
// record"; `docker run` runs the script's own python on a sample database), and what its alert posts. The health check and the automatic rollback are ci.yml's "Roll-out script with stubbed docker".
import assert from 'node:assert/strict';
import { spawn, spawnSync } from 'node:child_process';
import { once } from 'node:events';
import { chmodSync, existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { after, test } from 'node:test';
import { setTimeout as delay } from 'node:timers/promises';
import { fileURLToPath } from 'node:url';

const script = fileURLToPath(new URL('../../deploy/rollout.sh', import.meta.url)).replaceAll('\\', '/');
const parts = ['web', 'server', 'natpt'];
const repo = part => `ghcr.io/owner/repo-${part}`;
const PYTHON = process.env.PYTHON || (process.platform === 'win32' ? 'python' : 'python3');

// containers: "<container id> <image id> <image name>" a line; images-<part>: "<tag> <image id>" a line, newest image first
// answers-news, answers-online: "<status> <seconds taken>" a line, one a request of the ready check, the last one repeats
const stubs = {
  docker: `echo "docker $* [$(sed -n 's/^SERVER_TAG=//p' .env)]" >> log
# STUCK: the measurement's calls hang and ignore SIGTERM, as an attached client that only forwards it does
if [ -n "\${STUCK:-}" ]; then
  case "$*" in "compose ps -q server"|"run "*) trap '' TERM; exec /bin/sleep 90;; esac
fi
case "$*" in
  "compose pull") [ -z "\${CUT:-}" ] || { read -r pid _ < rollout.pid; kill -TERM "$pid"; exec /bin/sleep 20; }
    [ -z "\${PULLWAIT:-}" ] || { : > pulling; while [ ! -f pulled ]; do /bin/sleep 0.05; done; }
    [ -z "\${PULLFAIL:-}" ] || exit 1;;
  "compose logs "*) [ -z "\${LOGSTUCK:-}" ] || { trap '' TERM; exec /bin/sleep 20; }
    echo 'server-1 | 203.0.113.7 joined';;
  "image inspect "*) [ -z "\${GONE:-}" ] || exit 1;;
  "compose up -d --no-deps server") [ -z "\${FIRSTFAIL:-}" ] || exit 1
    # as compose: a progress line between the stop and the start, and dead when it cannot be written
    echo ' Container web-server-1  Recreate' >&2 || exit 141
    : > recreated;;
  "compose run "*) case "\${PROBE:-ok}" in
      ok) ;;
      refuse) echo 'System.InvalidOperationException: the database is from a newer server (schema 9, this one knows 8)'; exit 134;;
      *) echo "$PROBE"; exit 1;;
    esac;;
  "compose ps -q server") cat server-id 2> /dev/null;;
  "logs -f "*) cat old.log;;
  "logs -t "*) cat new.log;;
  "run "*)
    [ -z "\${RUNFAIL:-}" ] || exit 125
    folder=
    while [ "$1" != -c ]; do case $1 in *:/rec:ro) folder=\${1%:/rec:ro};; esac; shift; done
    code=$2; mode=$3; shift 4
    [ "$mode" != report ] || set -- "$folder"
    exec "$PYTHON" -c "$code" "$mode" state.db "$@";;
  "compose up -d") echo "\${SERVER_TAG:-$(sed -n 's/^SERVER_TAG=//p' .env)}" >> upenv; [ -z "\${UPFAIL:-}" ] || exit 1;;
  "compose ps -a"*)
    [ -z "\${LOADING:-}" ] || [ "$(cat now)" -ge "$LOADING" ] || { echo 'server running starting'; exit; }
    [ -z "\${AGAIN:-}" ] || [ "$(grep -c 'compose up -d \\[' log)" -lt 2 ] || PS=$AGAIN
    printf '%b' "\${PS:-web running healthy\\\\nserver running healthy\\\\ncaddy running\\\\n}";;
  "ps -aq") [ -z "\${PSFAIL:-}" ] || exit 1; awk '{print $1}' containers;;
  # the look before anything changes: file \`look\` ("<state> <health> <version of the image>" a line, one a look, the last one repeats), else the version of .env, healthy unless DOWN
  "inspect -f {{.State"*)
    if [ -f look ]; then read -r state health version < look; [ "$(wc -l < look)" -le 1 ] || sed -i 1d look
    else state=running health=healthy version=$(sed -n 's/^SERVER_TAG=//p' .env); [ -z "\${DOWN:-}" ] || { state=restarting health=unhealthy; }; fi
    echo "$state $health $(sed -n 's/^SERVER_IMAGE=//p' .env):$version";;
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
  // plan: "<from epoch second> <status> <seconds taken>" a line, the last one that has begun answers
  curl: `case "$*" in *--data-binary*) echo "$*" > curlargs; cat > curlconfig; for a; do case $a in @*) cp "\${a#@}" sent;; esac; done; printf '%s' "\${CURLCODE:-204}"; exit;; esac
[ ! -f plan ] || { awk -v now="$(cat now)" '$1 <= now {r = $2 " " $3} END {print r}' plan; exit; }
case "$*" in *time_total*) ;; *) echo 200; exit;; esac
for url; do :; done
echo "curl $url" >> log
f=answers-\${url##*/}
[ -f $f ] || { echo '200 0.010'; exit; }
# as curl: an answer slower than --max-time is cut off there, status 000
max=$(printf '%s\\n' "$*" | sed -n 's/.*--max-time \\([0-9]*\\).*/\\1/p')
head -n 1 $f | awk -v max="$max" 'max != "" && $2 + 0 > max + 0 {printf "000 %.3f\\n", max + 0.001; next} {print}'
[ "$(wc -l < $f)" -le 1 ] || sed -i 1d $f`,
  date: 'cat now',
  // FULL: a full disk, `sed -i` on .env fails: always, or once the log has a line matching it
  sed: `case "$*" in -i*" .env") case \${FULL:-} in '') ;; always) exit 1;; *) ! grep -q "$FULL" log || exit 1;; esac;; esac
PATH=/usr/bin:/bin exec sed "$@"`,
  // LOCKED: another roll-out holds rollout.lock
  flock: '[ -z "\${LOCKED:-}" ]',
  // KILL: the signal the caller (the measurement) gets while it sleeps
  // REAL: the sleep takes time too, so that something else can happen during it
  sleep: `[ -z "\${KILL:-}" ] || kill -$KILL $PPID
[ -z "\${REAL:-}" ] || /bin/sleep 0.1
echo $(($(cat now) + $1 * \${PACE:-1})) > now`,
  nohup: 'echo "nohup $*" >> log',
};

const folders = [];
after(() => { for (const f of folders) rmSync(f, { recursive: true, force: true }); });

const T = 1_800_000_000; // 2027-01-15T08:00:00Z, the stub clock's start

/** A host folder as ~/web: stubs in bin, the .env of the version that runs (`running`, with its rollback level `level`), and files of `files`. */
function host({ running = 'c', natpt = running, level, files = {} } = {}) {
  const dir = mkdtempSync(join(tmpdir(), 'rollout-'));
  folders.push(dir);
  mkdirSync(join(dir, 'bin'));
  for (const [name, body] of Object.entries(stubs)) {
    writeFileSync(join(dir, 'bin', name), `#!/bin/sh\n${body}\n`);
    chmodSync(join(dir, 'bin', name), 0o755);
  }
  const env = ['SITE_DOMAIN=site.test', ...parts.flatMap(p => [`${p.toUpperCase()}_IMAGE=${repo(p)}`, `${p.toUpperCase()}_TAG=${p === 'natpt' ? natpt : running}`])];
  if (level) env.push(`SERVER_LEVEL=${level}`);
  for (const [name, content] of Object.entries({ '.env': env.join('\n') + '\n', containers: '', now: `${T}\n`, log: '', upenv: '', ...files })) writeFileSync(join(dir, name), content);
  return dir;
}

const read = (dir, name) => readFileSync(join(dir, name), 'utf8');

/** `sh deploy/rollout.sh <args>` in `dir`, the stubs first in PATH (set inside sh: a Windows sh puts its own folders in front of an inherited PATH). */
function rollout(dir, args, env = {}) {
  const result = spawnSync('sh', ['-c', 'PATH="$PWD/bin:$PATH" exec sh "$0" "$@"', script, ...args], { cwd: dir, encoding: 'utf8', env: { ...process.env, PYTHON, ...env }, timeout: 120_000 });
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

// ---- the order of a roll-out ----

/** The `docker compose up` calls of the log, in order: "server" (the server alone) or "all", with the server tag of .env at that moment. */
const ups = dir => [...read(dir, 'log').matchAll(/^docker compose up -d( --no-deps server)? \[(\w*)\]$/gm)].map(m => `${m[1] ? 'server' : 'all'} ${m[2]}`);
const restarting = 'web running healthy\\nserver restarting \\ncaddy running\\n';
// a roll-out that finds the server of .env not running (by default it finds it healthy)
const down = { DOWN: '1' };

test('the server is recreated first, then the rest of the stack', () => {
  const dir = host({ files: images(['e', 'c']) });
  assert.equal(rollout(dir, ['e']).status, 0);
  assert.deepEqual(ups(dir), ['server e', 'all e']);
});

test('a rollback to the previous images recreates the server first too', () => {
  const dir = host({ files: images(['e', 'c']) });
  const r = rollout(dir, ['e'], { PS: restarting });
  assert.equal(r.status, 1, r.out);
  assert.deepEqual(ups(dir), ['server e', 'all e', 'server c', 'all c']);
});

test('a failed up -d does not judge a server that is still loading', () => {
  const dir = host({ files: images(['e', 'c']) });
  const r = rollout(dir, ['e'], { UPFAIL: '1', LOADING: String(T + 30) });
  assert.equal(r.status, 1, r.out);
  assert.match(r.out, /nothing rolled back/);
  assert.ok(!read(dir, 'log').includes('compose stop'), read(dir, 'log'));
  assert.match(read(dir, '.env'), /^SERVER_TAG=e$/m);
});

test('a failed server-only step changes nothing: the full up decides', () => {
  const dir = host({ files: images(['e', 'c']) });
  const r = rollout(dir, ['e'], { FIRSTFAIL: '1' });
  assert.equal(r.status, 0, r.out);
  assert.deepEqual(ups(dir), ['server e', 'all e']);
  assert.match(read(dir, '.env'), /^SERVER_TAG=e$/m);
});

test('a failed pull stops nothing and keeps the tags', () => {
  const dir = host({ files: images(['e', 'c']) });
  const before = read(dir, '.env');
  const r = rollout(dir, ['e'], { PULLFAIL: '1', ROLLOUT_ID: '12-1' });
  assert.equal(r.status, 1, r.out);
  assert.match(r.out, /cannot pull the images of e: nothing changed/);
  assert.equal(read(dir, '.env'), before);
  assert.doesNotMatch(read(dir, 'log'), /compose (up|stop)|nohup/);
});

// ---- ready for players ----

const asked = (dir, page) => [...read(dir, 'log').matchAll(new RegExp(`^curl https://site\\.test${page}$`, 'gm'))].length;
const good = '200 0.010\n', slow = '200 1.400\n';

/** A roll-out of e over c with these answers: the server's container is healthy, so a failed one keeps the release and rolls nothing back. */
function ready(files) {
  const dir = host({ files: { ...images(['e', 'd', 'c', 'b', 'a']), versions: history('a', 'b', 'c'), ...files } });
  return { dir, ...rollout(dir, ['e'], { PACE: '10' }) };
}

function assertNotReady({ dir, status, out }, page) {
  assert.equal(status, 1, out);
  assert.match(out, new RegExp(`what fails is https://site\\.test${page} \\(status `));
  assert.match(out, /::error::nothing rolled back: the server of e runs and is healthy/);
  assert.match(read(dir, '.env'), /^SERVER_TAG=e$/m);
  assert.doesNotMatch(read(dir, 'log'), /compose (stop|run)|docker rmi/);
  assert.equal(read(dir, 'versions'), history('a', 'b', 'c'));
  assert.ok(Number(read(dir, 'now')) - T >= 300, 'it asks for as long as the server may take to start');
}

test('two real pages answer three times in a row, 5 s apart, and the roll-out is healthy', () => {
  const dir = host({ files: images(['e', 'c']) });
  const r = rollout(dir, ['e']);
  assert.equal(r.status, 0, r.out);
  assert.equal(asked(dir, '/news'), 3);
  assert.equal(asked(dir, '/stats/online'), 3);
  assert.equal(Number(read(dir, 'now')) - T, 10);
});

test('a page that stays slow fails the roll-out, names it and rolls nothing back', () => {
  const r = ready({ 'answers-news': slow });
  assertNotReady(r, '/news');
  assert.match(r.out, /\/news \(status 200 after 1\.400 s\)/);
});

test('a page that answers 500 fails the roll-out', () => {
  assertNotReady(ready({ 'answers-online': '500 0.010\n' }), '/stats/online');
});

test('one good answer between slow ones does not pass', () => {
  assertNotReady(ready({ 'answers-news': slow + good + slow }), '/news');
});

test('a request that hangs is given up after 5 s and does not pass', () => {
  // the stub cuts it off at --max-time, as curl does; without the option the request would take 600 s
  const r = ready({ 'answers-news': '200 600.000\n' });
  assertNotReady(r, '/news');
  assert.match(r.out, /not ready yet: https:\/\/site\.test\/news \(status 000 after 5\.001 s\)/);
});

test('good rounds that began before the limit may finish after it', () => {
  // with PACE 10 a round every 50 s: the first good one at 250 s, the third at 350 s
  const dir = host({ files: { ...images(['e', 'c']), 'answers-news': slow.repeat(5) + good } });
  const r = rollout(dir, ['e'], { PACE: '10' });
  assert.equal(r.status, 0, r.out);
  assert.equal(Number(read(dir, 'now')) - T, 350);
});

test('two good rounds and a bad one start the count again', () => {
  const dir = host({ files: { ...images(['e', 'c']), 'answers-online': good + good + slow + good } });
  const r = rollout(dir, ['e']);
  assert.equal(r.status, 0, r.out);
  assert.equal(asked(dir, '/stats/online'), 6);
});

test('a slow server after the second start is reported as running, not as missing', () => {
  const dir = host({ files: { ...images(['e', 'c']), 'answers-news': slow } });
  const r = rollout(dir, ['e'], { PACE: '10', PS: restarting, AGAIN: 'web running healthy\\nserver running healthy\\ncaddy running\\n', PROBE: 'refuse' });
  assert.equal(r.status, 1, r.out);
  assert.match(r.out, /::error::the release e runs, and the previous images were not put back, but https:\/\/site\.test\/news \(status 200 after 1\.400 s\) still fails/);
  assert.match(read(dir, '.env'), /^SERVER_TAG=e$/m);
  // only a slow page is left: finish by hand, which restarts nothing
  assert.match(r.out, /do NOT re-run the deploy job[\s\S]*sh rollout\.sh e e/);
});

// ---- a lost connection ----

/** `rollout()` with a caller that is gone: the read ends of stdout and stderr are closed before the script starts. Resolves to the exit status. */
async function rolloutUnheard(dir, args, env = {}) {
  const wait = 'while [ ! -f gone ]; do /bin/sleep 0.05; done; PATH="$PWD/bin:$PATH" exec sh "$0" "$@"';
  const child = spawn('sh', ['-c', wait, script, ...args], { cwd: dir, env: { ...process.env, PYTHON, ...env }, stdio: ['ignore', 'pipe', 'pipe'], timeout: 120_000 });
  child.stdout.destroy();
  child.stderr.destroy();
  writeFileSync(join(dir, 'gone'), '');
  return (await once(child, 'exit'))[0];
}

test('a caller that is gone does not stop the roll-out: the server is recreated, and rollout.log holds what was printed', async () => {
  const dir = host();
  assert.equal(await rolloutUnheard(dir, ['e'], { ROLLOUT_ID: '7-1' }), 0);
  assert.ok(existsSync(join(dir, 'recreated')), 'the server was stopped and never started');
  // the first line says which run the log is of
  assert.match(read(dir, 'rollout.log'), /^== \d+ deploy e e ROLLOUT_ID=7-1\n[\s\S]*Container web-server-1 {2}Recreate/);
  assert.match(read(dir, '.env'), /^SERVER_TAG=e$/m);
});

test('a log that cannot be written and a caller that is gone do not stop the roll-out', async () => {
  const dir = host();
  mkdirSync(join(dir, 'rollout.log')); // tee cannot open it, as on a full disk: the caller is its only real output
  assert.equal(await rolloutUnheard(dir, ['e']), 0);
  assert.ok(existsSync(join(dir, 'recreated')), 'the server was stopped and never started');
});

test('`wait` goes on while the roll-out of its id is still downloading', async () => {
  const dir = host();
  const sh = (args, env) => spawn('sh', ['-c', 'PATH="$PWD/bin:$PATH" exec sh "$0" "$@"', script, ...args], { cwd: dir, env: { ...process.env, PYTHON, ...env }, stdio: ['ignore', 'pipe', 'ignore'], timeout: 120_000 });
  const rolling = sh(['e'], { ROLLOUT_ID: '7-1', PULLWAIT: '1' });
  rolling.stdout.resume();
  while (!existsSync(join(dir, 'pulling'))) await delay(20);
  const waiting = sh(['wait', '7-1'], { REAL: '1' });
  let record = '';
  waiting.stdout.on('data', d => record += d);
  await delay(1000);
  assert.equal(waiting.exitCode, null, record);
  writeFileSync(join(dir, 'pulled'), '');
  await once(rolling, 'exit');
  writeFileSync(join(dir, 'rollout-record/7-1/summary.md'), 'the record of 7-1\n');
  await once(waiting, 'close');
  assert.equal(record.replaceAll('\r', ''), 'the record of 7-1\n');
});

test('a lost terminal (HUP) does not stop a roll-out, Ctrl+C does', () => {
  const hung = rollout(host(), ['e'], { KILL: 'HUP' });
  assert.equal(hung.status, 0, hung.out);
  const interrupted = rollout(host(), ['e'], { KILL: 'INT' });
  assert.equal(interrupted.status, 1, interrupted.out);
});

test('a run refused by the lock, or a refused rollback, leaves the log of the roll-out before it', () => {
  const dir = host({ files: { 'rollout.log': 'the one before\n' } });
  assert.equal(rollout(dir, ['e'], { LOCKED: '1' }).status, 1);
  assert.match(rollout(dir, ['rollback']).out, /no rollback, nothing changed/);
  assert.equal(read(dir, 'rollout.log'), 'the one before\n');
});

test('what a container or the database check printed: by hand to the caller only, with ROLLOUT_ID nowhere; rollout.log names the command that shows it', () => {
  for (const job of [{}, { ROLLOUT_ID: '12-1' }]) {
    const dir = host();
    const r = rollout(dir, ['e'], { PS: restarting, PROBE: 'player 203.0.113.7', ...job });
    assert.match(r.out, /not healthy: server/); // what failed stays visible
    // with ROLLOUT_ID the caller is the workflow, whose run log is public
    for (const line of [/203\.0\.113\.7 joined/, /player 203\.0\.113\.7/]) (job.ROLLOUT_ID ? assert.doesNotMatch : assert.match)(r.out, line);
    const log = read(dir, 'rollout.log');
    assert.doesNotMatch(log, /203\.0\.113\.7/);
    assert.match(log, /journalctl --since '\d+' CONTAINER_NAME=web-server-1/);
    assert.match(log, /journalctl --since '\d+' CONTAINER_NAME=rollout-probe/);
  }
});

// dash writes "Killed" to the script's own stderr when a command it redirects itself dies of KILL: with that on a caller that is gone, the write would end the roll-out before the way back
test('a container-log command that has to be killed, with the caller gone, does not end the roll-out', async () => {
  const dir = host();
  // the script's own limit of 30 + 5 s, shortened for this one call
  writeFileSync(join(dir, 'bin', 'timeout'), '#!/bin/sh\ncase "$*" in *"compose logs"*) shift 3; exec /usr/bin/timeout -k 1 1 "$@";; esac\nexec /usr/bin/timeout "$@"\n', { mode: 0o755 });
  assert.equal(await rolloutUnheard(dir, ['e'], { PS: restarting, LOGSTUCK: '1' }), 1);
  assert.match(read(dir, 'log'), /compose stop server/);
});

// ---- the rollback level and `rollout.sh rollback` ----

/** `versions` lines of these [version, rollback level] pairs; no level: a version from before it was recorded. */
const levelled = (...versions) => versions.map(([v, level]) => `${v} ${v} ${v}${level ? ` ${level}` : ''}\n`).join('');
const runs = (dir, version, level) => {
  const env = read(dir, '.env');
  for (const p of parts) assert.match(env, new RegExp(`^${p.toUpperCase()}_TAG=${version}$`, 'm'), p);
  if (level) assert.match(env, new RegExp(`^SERVER_LEVEL=${level}$`, 'm'));
};

/** The host after healthy roll-outs of `versions`, running `running` at `level`. */
const released = (running, level, versions, files = {}) => {
  const before = versions.map(([v]) => v).findLast(v => v !== running);
  const replaced = before ? { replaced: `${running} ${before} ${before} ${level ?? '-'}\n` } : {};
  return host({ running, level, files: { ...images(['d', 'c', 'b', 'a']), versions: levelled(...versions), ...replaced, ...files } });
};

/** `rollout.sh rollback` refuses with `why`, having stopped, pulled and written nothing. */
function refused(dir, why, args = [], env = {}) {
  const before = [read(dir, '.env'), existsSync(join(dir, 'versions')) && read(dir, 'versions')];
  const r = rollout(dir, ['rollback', ...args], env);
  assert.equal(r.status, 1, r.out);
  assert.match(r.out, why);
  assert.deepEqual([read(dir, '.env'), existsSync(join(dir, 'versions')) && read(dir, 'versions')], before);
  assert.doesNotMatch(read(dir, 'log'), /compose (pull|up|stop|run)|nohup/);
}

test('a roll-out records its commit\'s rollback level, and the history of four fields keeps the same images', () => {
  const dir = released('d', 1, [['a'], ['b', 1], ['c', 1], ['d', 1]], { ...images(['e', 'd', 'c', 'b', 'a']), 'rollback-level': '2\n' });
  const r = rollout(dir, ['e'], { ROLLOUT_ID: '12-1' });
  assert.equal(r.status, 0, r.out);
  runs(dir, 'e', 2);
  assert.equal(read(dir, 'versions'), levelled(['a'], ['b', 1], ['c', 1], ['d', 1], ['e', 2]));
  for (const p of parts) assert.deepEqual(left(dir, p), ['c', 'd', 'e'], p);
});

test('by hand, the copied level file belongs to another commit: the level stays unrecorded', () => {
  const dir = released('c', 1, [['b', 1], ['c', 1]], { 'rollback-level': '2\n' });
  assert.equal(rollout(dir, ['d']).status, 0);
  assert.doesNotMatch(read(dir, '.env'), /SERVER_LEVEL/);
  assert.equal(read(dir, 'versions'), levelled(['b', 1], ['c', 1], ['d']));
});

/** The first deploy of `e` at rollback level `level` onto `c` at level `running` (none: from before levels were recorded), its server failing, then the same run again. */
function failedDeploys(running, level) {
  const dir = released('c', running, [['b', running], ['c', running]], { 'rollback-level': `${level}\n` });
  const deploy = found => {
    writeFileSync(join(dir, 'log'), '');
    const r = rollout(dir, ['e'], { ROLLOUT_ID: '12-1', PACE: '10', PS: restarting, ...found });
    assert.equal(r.status, 1, r.out);
    return { out: r.out, env: read(dir, '.env'), log: read(dir, 'log') };
  };
  const first = deploy();
  // the second run finds e down when it stayed
  return [first, deploy(/^SERVER_TAG=e$/m.test(first.env) ? down : {})];
}

test('a failed release at the running rollback level is put back with that level, on every run', () => {
  for (const [running, level] of [[1, 1], [2, 2], [undefined, 1]]) {
    for (const { out, env, log } of failedDeploys(running, level)) {
      assert.match(out, /::error::the previous server opens the database: back to the previous images/);
      assert.match(env, /^SERVER_TAG=c$/m);
      assert.equal(env.match(/^SERVER_LEVEL=(.*)$/m)?.[1], running?.toString());
      assert.match(log, /compose stop/);
    }
  }
});

test('a failed release with a higher rollback level is left as it is, on every run, and says why', () => {
  for (const [running, level, was] of [[1, 2, 1], [undefined, 2, '-']]) {
    const [first, second] = failedDeploys(running, level);
    assert.match(first.out, /nothing is put back[^\n]*rollback level of e \(2\) is higher than the one it ran at \(1\)/);
    assert.match(second.out, new RegExp(`nothing is put back[^\\n]*rollback level \\(${was}\\)[^\\n]*the one of e \\(2\\)`));
    for (const { out, env, log } of [first, second]) {
      assert.match(out, /do not start c on this data, even when the schema number is the same: go back only with the database copy/);
      assert.match(env, /^SERVER_TAG=e$/m);
      assert.match(env, /^SERVER_LEVEL=2$/m);
      assert.doesNotMatch(log, /compose (stop|run)/);
    }
  }
});

test('the record tells a release that nothing was put back for from an ordinary failure', () => {
  const dir = released('c', 1, [['b', 1], ['c', 1]]);
  job(dir, 'e', 2, restarting);
  assert.equal(read(dir, 'rollout-record/12-1/done'), 'failed, nothing put back (see the log of the deploy job)\n');
});

/** One deploy.yml run of `sha` at rollback level `level`; `ps` breaks it. */
function job(dir, sha, level, ps, found) {
  writeFileSync(join(dir, 'rollback-level'), `${level}\n`);
  writeFileSync(join(dir, 'log'), '');
  const r = rollout(dir, [sha], { ROLLOUT_ID: '12-1', PACE: '10', ...(ps && { PS: ps }), ...found });
  assert.equal(r.status, ps ? 1 : 0, r.out);
  return r.out;
}
const tag = dir => read(dir, '.env').match(/^SERVER_TAG=(.*)$/m)[1];

test('a SERVER_LEVEL line left behind does not stand for a listed version', () => {
  for (const listedAt of [1, undefined]) {
    const dir = released('c', 2, [['b', 1], ['c', listedAt]]);
    for (const run of ['first', 'second']) {
      assert.match(job(dir, 'e', 2, restarting, run === 'second' ? down : {}), /nothing is put back/, run);
      assert.equal(tag(dir), 'e', run);
    }
  }
  const equal = released('c', 2, [['b', 1], ['c', 1]]);
  for (const run of ['first', 'second']) {
    assert.match(job(equal, 'e', 1, restarting), /back to the previous images/, run);
    runs(equal, 'c', 1);
  }
});

test('a release that is down when the next one is rolled out is no way back, however it got there', () => {
  // e failed its checks or its run was cut off: nothing on the host tells the two apart
  const dir = released('e', 2, [['b', 1], ['c', 1]], { replaced: 'e c c 1\n' });
  for (const run of ['first', 'second']) {
    const out = job(dir, 'd', 2, restarting, down);
    assert.match(out, /nothing is put back[^\n]*e ran before it, but its server was not healthy/, run);
    assert.match(out, /e was not healthy when d was rolled out[^\n]*only with the database copy/, run);
    assert.doesNotMatch(out, /back to the previous images|previous server/, run);
    assert.equal(tag(dir), 'd', run);
    assert.doesNotMatch(read(dir, 'log'), /compose (stop|run)/, run);
  }
  // one level more: both versions that failed are still named
  assert.match(job(released('e', 2, [['c', 1]], { replaced: 'e c c 1\n' }), 'd', 3, restarting, down), /e was not healthy when d was rolled out/);
});

test('a release that got healthy later is the way back, and so is a good one after a failed one', () => {
  // e failed its checks and runs now: slow to start, or started by hand
  const late = released('c', 1, [['b', 1], ['c', 1]]);
  job(late, 'e', 2, restarting);
  assert.match(job(late, 'd', 2, restarting), /back to the previous images/);
  runs(late, 'e', 2);
  const between = released('c', 1, [['b', 1], ['c', 1]]);
  job(between, 'e', 2, restarting);
  job(between, 'd', 2, undefined, down);
  assert.match(job(between, 'a', 2, restarting), /back to the previous images/);
  runs(between, 'd', 2);
});

test('a healthy version run again that fails once gets the commands and stays a way back', () => {
  const dir = released('c', 1, [['b', 1], ['c', 1]]);
  assert.match(job(dir, 'c', 1, restarting), /c opens the database: starting it again[\s\S]*should it fail again[\s\S]*docker compose restart server/);
  assert.match(job(dir, 'e', 1, restarting), /back to the previous images/);
  runs(dir, 'c', 1);
  const manual = released('c', 1, [['b', 1], ['c', 1]]);
  job(manual, 'c', 1, restarting);
  assert.match(rollout(manual, ['rollback'], { PACE: '10', PS: restarting }).out, /back to the images of c/);
});

test('an unlisted version takes its level from .env only when the note is about it', () => {
  // the note says e replaced c, and the tags were put back to c by hand with the line of e left
  const stale = released('c', 2, [['b', 1]], { replaced: 'e c c 1\n' });
  for (const run of ['first', 'second']) {
    assert.match(job(stale, 'd', 2, restarting, run === 'second' ? down : {}), /nothing is put back/, run);
    assert.equal(tag(stale), 'd', run);
  }
  // e was only slow: its own line counts
  const slowOne = released('e', 2, [['c', 1]], { replaced: 'e c c 1\n' });
  assert.match(job(slowOne, 'd', 2, restarting), /back to the previous images/);
  runs(slowOne, 'e', 2);
});

test('the version that runs counts, not the one .env names', () => {
  // up -d failed, or the power went during the pull: .env names e, the container is still the one of c
  const stale = () => released('e', 1, [['c', 1]], { replaced: 'e c c 1\n', look: 'running healthy c\n' });
  assert.match(job(stale(), 'e', 1, restarting), /back to the previous images/);
  const next = stale();
  assert.match(job(next, 'd', 1, restarting), /nothing is put back[^\n]*e ran before it, but its server was not healthy[\s\S]*docker compose restart server/);
  assert.equal(tag(next), 'd');
});

test('a server that is just starting is waited for, a minute at most', () => {
  const look = lines => released('c', 1, [['b', 1], ['c', 1]], { look: lines });
  const soon = look('running starting c\nrunning starting c\nrunning healthy c\n');
  assert.match(job(soon, 'e', 1, restarting), /back to the previous images/);
  runs(soon, 'c', 1);
  const stuck = look('running starting c\n');
  assert.match(job(stuck, 'e', 1, restarting), /nothing is put back/);
  assert.equal((read(stuck, 'log').split('docker compose up -d')[0].match(/^docker inspect -f \{\{\.State/gm) ?? []).length, 13);
});

// as the live host is before the first roll-out with levels: two healthy lines of three fields, the punch-through image of an older commit, no `replaced` and no level
test('the first roll-out over the live state goes back to the running version with its punch-through image', () => {
  const live = () => host({ natpt: 'f', files: { ...images(['e', 'c', 'b']), versions: 'b b f\nc c f\n', 'rollback-level': '1\n' } });
  const run = (dir, ps) => rollout(dir, ['e', 'f'], { ROLLOUT_ID: '12-1', PACE: '10', ...(ps && { PS: ps }) });
  const healthy = live();
  assert.equal(run(healthy).status, 0);
  assert.match(read(healthy, '.env'), /^SERVER_LEVEL=1$/m);
  assert.equal(read(healthy, 'versions'), 'b b f\nc c f\ne e f 1\n');
  assert.equal(read(healthy, 'replaced'), 'e c f -\n');
  const failing = live();
  assert.match(run(failing, restarting).out, /back to the previous images/);
  assert.equal(tag(failing), 'c');
  assert.match(read(failing, '.env'), /^NATPT_TAG=f$/m);
});

test('a rollback from a release that is down does not put it back when the target fails', () => {
  const dir = released('d', 1, [['b', 1], ['c', 1]], { replaced: 'd c c 1\n' });
  for (const [run, found] of [['first', down], ['second', down]]) {
    writeFileSync(join(dir, 'log'), '');
    const r = rollout(dir, ['rollback'], { PACE: '10', PS: restarting, ...found });
    assert.match(r.out, /nothing is put back[^\n]*d ran before it, but its server was not healthy/, run);
    assert.equal(tag(dir), 'c', run);
    assert.doesNotMatch(read(dir, 'log'), /compose (stop|run)/, run);
  }
});

test('a higher level with only the website failing still asks for the database copy', () => {
  const dir = released('c', 1, [['b', 1], ['c', 1]]);
  const out = job(dir, 'e', 2, 'web restarting \\nserver running healthy\\ncaddy running\\n');
  assert.match(out, /do not start c on this data, even when the schema number is the same/);
  assert.doesNotMatch(out, /when the new server migrated it/);
});

test('a release is never told not to start itself', () => {
  const dir = released('c', undefined, [['b', 1], ['c']]);
  const out = job(dir, 'c', 2, restarting);
  assert.doesNotMatch(out, /do not start c|nothing is put back/);
});

test('a repeated cut-off run counts no recorded level as 1 too', () => {
  const dir = released('e', 1, [['c']], { replaced: 'e c c -\n' });
  assert.match(job(dir, 'e', 1, restarting, down), /back to the previous images/);
  runs(dir, 'c');
  assert.doesNotMatch(read(dir, '.env'), /SERVER_LEVEL/);
});

// The host as the script before levels left it: three tags and no SERVER_LEVEL in .env, three fields a line in `versions`, no `replaced`, `failed` or level file. A release that was
// only slow is not in `versions`.
test('the first roll-out over the state of the old script: recorded when healthy, put back when its server fails, unless its level is above 1', () => {
  for (const [state, versions, noRollback] of [
    ['listed', history('b', 'c'), /the rollback level of c is not recorded/],
    ['only slow', history('a', 'b'), /c ran directly before e but never passed its checks/],
  ]) {
    const old = () => host({ files: { ...images(['e', 'c', 'b']), versions } });

    const healthy = old();
    job(healthy, 'e', 1);
    runs(healthy, 'e', 1);
    assert.equal(read(healthy, 'versions'), `${versions}e e e 1\n`, state);
    assert.equal(read(healthy, 'replaced'), 'e c c -\n', state);
    writeFileSync(join(healthy, 'log'), '');
    refused(healthy, noRollback);

    const failing = old();
    for (const run of ['first', 'second']) {
      assert.match(job(failing, 'e', 1, restarting), /back to the previous images/, `${state}, ${run}`);
      runs(failing, 'c');
      assert.doesNotMatch(read(failing, '.env'), /SERVER_LEVEL/, `${state}, ${run}`);
    }

    const raised = old();
    assert.match(job(raised, 'e', 2, restarting), /nothing is put back[^\n]*rollback level of e \(2\) is higher than the one it ran at \(1\)/, state);
    assert.equal(tag(raised), 'e', state);
  }
});

test('a release run by hand with no recorded level counts as no higher', () => {
  const dir = released('c', 1, [['b', 1], ['c', 1]]);
  const r = rollout(dir, ['e'], { PACE: '10', PS: restarting });
  assert.match(r.out, /back to the previous images/);
  runs(dir, 'c', 1);
});

test('rollback goes to the healthy version before, with its level, from the images on the host', () => {
  // the level file on the host is the newer release's
  const dir = released('c', 1, [['a', 1], ['b', 1], ['c', 1]], { 'rollback-level': '9\n' });
  const r = rollout(dir, ['rollback']);
  assert.equal(r.status, 0, r.out);
  assert.match(r.out, /::notice::rolled back from c to b/);
  runs(dir, 'b', 1);
  assert.deepEqual(ups(dir), ['server b', 'all b']);
  assert.equal(asked(dir, '/news'), 3);
  assert.equal(read(dir, 'versions'), levelled(['a', 1], ['b', 1], ['c', 1], ['b', 1]));
  assert.doesNotMatch(read(dir, 'log'), /compose pull/);
});

test('rollback of a release that failed its checks and stayed goes to the last healthy version', () => {
  const dir = released('d', 1, [['b', 1], ['c', 1]]);
  assert.equal(rollout(dir, ['rollback']).status, 0);
  runs(dir, 'c', 1);
});

test('a second rollback neither brings the bad release back nor goes two versions back', () => {
  const dir = released('c', 1, [['a', 1], ['b', 1], ['c', 1]]);
  assert.equal(rollout(dir, ['rollback']).status, 0);
  writeFileSync(join(dir, 'log'), '');
  refused(dir, /no rollback, nothing changed: what ran before the running b is not noted/);
});

test('a rollback whose checks failed goes on to the same version when run again, never back', () => {
  const dir = released('c', 1, [['b', 1], ['c', 1]], { 'answers-news': slow });
  assert.equal(rollout(dir, ['rollback'], { PACE: '10' }).status, 1);
  runs(dir, 'b', 1);
  const r = rollout(dir, ['rollback'], { PACE: '10' });
  assert.match(r.out, /rolling back from c to b/);
  runs(dir, 'b', 1);
});

test('rollback named after a release acts only while that release runs', () => {
  const dir = released('c', 1, [['b', 1], ['c', 1]]);
  refused(dir, /the server runs c, not d/, ['d']);
  assert.equal(rollout(dir, ['rollback', 'c']).status, 0);
  runs(dir, 'b', 1);
});

test('rollback refuses a version whose level is lower than the running one', () => {
  refused(released('c', 2, [['b', 1], ['c', 2]]), /b \(rollback level 1\) must not run on the data of c \(level 2\)/);
});

test('rollback refuses a level nobody recorded, and a host with no earlier version', () => {
  refused(released('c', 1, [['b'], ['c', 1]]), /the rollback level of b is not recorded/);
  refused(released('c', undefined, [['b', 1], ['c']]), /the rollback level of the running c is not recorded/);
  refused(released('c', 1, [['c', 1]]), /it is not recorded what ran directly before c/);
  refused(host({ level: 1 }), /it is not recorded what ran directly before c/);
});

test('an earlier image that is gone is pulled; when it cannot be, nothing changes', () => {
  const gone = released('c', 1, [['b', 1], ['c', 1]]);
  const r = rollout(gone, ['rollback'], { GONE: '1', PULLFAIL: '1' });
  assert.equal(r.status, 1, r.out);
  assert.match(r.out, /cannot pull the images of b: nothing changed/);
  runs(gone, 'c', 1);
  assert.doesNotMatch(read(gone, 'log'), /compose (up|stop)/);

  const pulled = released('c', 1, [['b', 1], ['c', 1]]);
  assert.equal(rollout(pulled, ['rollback'], { GONE: '1' }).status, 0);
  assert.match(read(pulled, 'log'), /compose pull/);
});

test('a version to roll back to that does not start gives way to the one it came from', () => {
  // the probe runs the newer server's `admin news list`, which opens the database whether it was built before or after #2329
  const dir = released('c', 1, [['b', 1], ['c', 1]]);
  const r = rollout(dir, ['rollback'], { PACE: '10', PS: restarting });
  assert.equal(r.status, 1, r.out);
  runs(dir, 'c', 1);
  assert.deepEqual(ups(dir), ['server b', 'all b', 'server c', 'all c']);
  assert.match(read(dir, 'log'), /^docker compose run .* admin news list \[b\]$/m);
  assert.equal(read(dir, 'versions'), levelled(['b', 1], ['c', 1]));
});

test('rollback refuses what did not run directly before, or never passed its checks', () => {
  // b was only slow, so it is not listed: c must not go back to a
  refused(released('c', 1, [['a', 1], ['c', 1]], { replaced: 'c b b 1\n' }), /b ran directly before c but never passed its checks/);
  // the deploy of d was put back: c already is the version before
  refused(released('c', 1, [['b', 1], ['c', 1]], { replaced: 'd c c 1\n' }), /it is not recorded what ran directly before c[\s\S]*b c/);
});

test('rollback refuses a version that was already down when the running one was rolled out', () => {
  refused(released('c', 1, [['b', 1], ['c', 1]], { replaced: 'c b b 1 down\n' }), /b was not healthy when c was rolled out: go back only to an earlier version[^\n]*only with the database copy/);
  // the level says more: b must not run on the data at all
  refused(released('c', 2, [['b', 1], ['c', 2]], { replaced: 'c b b 1 down\n' }), /b \(rollback level 1\) must not run on the data of c \(level 2\)/);
});

test('rollback takes the higher of the two levels, when .env was left behind by hand', () => {
  refused(released('c', 1, [['b', 1], ['c', 2]]), /b \(rollback level 1\) must not run on the data of c \(level 2\)/);
});

test('a roll-out notes what it replaced; going back to a listed version leaves nothing before it', () => {
  const dir = released('c', 1, [['b', 1], ['c', 1]], { 'rollback-level': '1\n' });
  assert.equal(rollout(dir, ['e'], { ROLLOUT_ID: '12-1' }).status, 0);
  assert.equal(read(dir, 'replaced'), 'e c c 1\n');
  assert.equal(rollout(dir, ['b']).status, 0);
  assert.equal(read(dir, 'replaced'), 'b - - -\n');
});

test('a rollback that was cut off goes on with the same command', () => {
  // .env already names b; whether c still runs is unknown
  const dir = released('b', 1, [['b', 1], ['c', 1]], { replaced: 'b c c 1 rollback\n' });
  const r = rollout(dir, ['rollback', 'c']);
  assert.equal(r.status, 0, r.out);
  runs(dir, 'b', 1);
  assert.equal(read(dir, 'replaced'), 'b - - -\n');
});

test('rollback by hand ends the measurement of the release it leaves before it changes the server', () => {
  const dir = released('c', 1, [['b', 1], ['c', 1]]);
  mkdirSync(join(dir, 'rollout-record/1-1'), { recursive: true });
  assert.equal(rollout(dir, ['rollback']).status, 0);
  assert.ok(existsSync(join(dir, 'rollout-record/1-1/stop')));
});

test('a full disk stops a rollback with an error before anything is recreated', () => {
  const dir = released('c', 1, [['b', 1], ['c', 1]]);
  const r = rollout(dir, ['rollback'], { FULL: 'always' });
  assert.equal(r.status, 1, r.out);
  assert.match(r.out, /::error::cannot write \.env or replaced/);
  assert.doesNotMatch(r.out, /rolled back from/);
  assert.doesNotMatch(read(dir, 'log'), /compose (up|pull|stop)/);
  runs(dir, 'c', 1);
});

test('when .env cannot be written on the way back, compose gets the previous tags all the same', () => {
  const dir = released('c', 1, [['b', 1], ['c', 1]], { 'rollback-level': '1\n' });
  const r = rollout(dir, ['e'], { FULL: 'compose run', PS: 'web running healthy\\nserver restarting \\ncaddy running\\n' });
  assert.equal(r.status, 1, r.out);
  assert.match(r.out, /the previous images start with their tags given to compose[^\n]*SERVER_TAG=c/);
  assert.equal(read(dir, 'upenv').trim().split('\n').at(-1), 'c');
});

test('a deploy cut off during its pull leaves the state of what runs', () => {
  const dir = released('c', 1, [['b', 1], ['c', 1]]);
  // the order of the lines in .env does not matter
  const state = () => [read(dir, '.env').split('\n').sort(), read(dir, 'replaced')];
  const before = state();
  const began = Date.now();
  assert.notEqual(rollout(dir, ['e'], { CUT: '1' }).status, 0);
  assert.ok(Date.now() - began < 15_000, 'TERM waited for the download to end');
  assert.deepEqual(state(), before);
});

test('a deploy run again after it was cut off goes back to what ran before it, not to itself', () => {
  // .env already names d; c is what was healthy
  const dir = released('d', 1, [['c', 1]], { replaced: 'd c c 1\n' });
  const r = rollout(dir, ['d'], { PS: restarting, ...down });
  assert.equal(r.status, 1, r.out);
  assert.match(r.out, /back to the previous images/);
  runs(dir, 'c', 1);
});

test('a rollback that worked but is slow says so, and a second one names both versions', () => {
  const dir = released('c', 1, [['b', 1], ['c', 1]], { 'answers-news': slow });
  const r = rollout(dir, ['rollback'], { PACE: '10' });
  assert.match(r.out, /::error::rolled back to b and its server runs/);
  assert.doesNotMatch(r.out, /discord-release-threads|nothing rolled back/);
  writeFileSync(join(dir, 'log'), '');
  refused(dir, /the rollback from c to b is not finished[^\n]*sh rollout\.sh rollback c/, ['b']);
});

test('a rollback takes each image of the older version, the punch-through one too, and puts its own back', () => {
  const files = () => ({ ...images(['c', 'b']), 'images-natpt': 'f2 i2\nf1 i1\n', versions: 'b b f1 1\nc c f2 1\n', replaced: 'c b f1 1\n' });
  const back = host({ running: 'c', natpt: 'f2', level: 1, files: files() });
  assert.equal(rollout(back, ['rollback']).status, 0);
  assert.match(read(back, '.env'), /^SERVER_TAG=b\n(.*\n)*NATPT_TAG=f1$/m);
  const broken = host({ running: 'c', natpt: 'f2', level: 1, files: files() });
  assert.equal(rollout(broken, ['rollback'], { PS: 'web running healthy\\nserver restarting \\ncaddy running\\n' }).status, 1);
  assert.match(read(broken, '.env'), /^NATPT_TAG=f2$/m);
  assert.match(read(broken, '.env'), /^SERVER_TAG=c$/m);
});

test('while another roll-out runs, neither a deploy nor a rollback touches anything', () => {
  const dir = released('c', 1, [['b', 1], ['c', 1]]);
  refused(dir, /another roll-out is running in this folder: nothing changed/, [], { LOCKED: '1' });
  const before = read(dir, '.env');
  const r = rollout(dir, ['e'], { LOCKED: '1', ROLLOUT_ID: '12-1' });
  assert.equal(r.status, 1, r.out);
  assert.equal(read(dir, '.env'), before);
  assert.doesNotMatch(read(dir, 'log'), /compose (pull|up|stop)/);
});

// Every state a roll-out can start from, and where it can break. `b` and `c` are healthy versions at level 1. 'proven': `c` runs. 'd1', 'd2': `d`, at level 1 or 2, was deployed after `c`
// and stayed in place without passing its checks (only slow, or failing: nothing on the host tells the two apart). 'left': a rollback from `c` to `b` was left unfinished.
const note = (...words) => words.join(' ') + '\n';
const states = {
  proven: () => released('c', 1, [['b', 1], ['c', 1]]),
  d1: () => released('d', 1, [['b', 1], ['c', 1]]),
  d2: () => released('d', 2, [['b', 1], ['c', 1]], { replaced: note('d c c 1') }),
  left: () => released('b', 1, [['b', 1], ['c', 1]], { replaced: note('b c c 1 rollback') }),
  cut: () => released('d', 1, [['b', 1], ['c', 1]], { replaced: note('d c c') }), // an incomplete note: its level is missing
  'level of d unknown': () => released('d', undefined, [['b', 1], ['c', 1]], { replaced: note('d c c -') }),
  'level of c unknown': () => released('d', 2, [['b', 1], ['c', 1]], { replaced: note('d c c -') }),
  // as deploy.yml runs it (below: ROLLOUT_ID set), the release's level in the copied file
  job1: () => released('c', 1, [['b', 1], ['c', 1]], { 'rollback-level': '1\n' }),
  job2: () => released('c', 1, [['b', 1], ['c', 1]], { 'rollback-level': '2\n' }),
  // the first real deploy of this scheme: no level, no note, three fields in `versions`
  first: () => host({ files: { ...images(['e', 'c', 'b']), versions: history('b', 'c'), 'rollback-level': '1\n' } }),
};
const breaks = {
  'pull fails': { PULLFAIL: '1', GONE: '1' },
  'pull cut off': { CUT: '1', GONE: '1' },
  'disk full': { FULL: 'always' },
  'server fails': { PS: restarting },
  'pages slow': {},
  'probe refuses': { PS: restarting, PROBE: 'refuse' },
  'stopped after up': { KILL: 'TERM' },
};
// state, the command, where it breaks; then what must hold: the version .env names with its level (also the one compose last got), and what a bare `rollback` picks next ('-': refused)
const table = [
  ['proven', ['e'], 'pull fails', 'c 1', 'b'],
  ['proven', ['e'], 'pull cut off', 'c 1', 'b'],
  ['proven', ['e'], 'disk full', 'c 1', 'b'],
  ['proven', ['e'], 'server fails', 'c 1', '-'],
  ['proven', ['e'], 'pages slow', 'e', '-'], // no level by hand, so no rollback
  ['proven', ['c'], 'pull fails', 'c 1', 'b'],
  ['proven', ['c'], 'server fails', 'c 1', 'b'],
  ['proven', ['rollback'], 'pull fails', 'c 1', 'b'],
  ['proven', ['rollback'], 'pull cut off', 'c 1', 'b'],
  ['proven', ['rollback'], 'disk full', 'c 1', 'b'],
  ['proven', ['rollback'], 'server fails', 'c 1', 'b'],
  ['proven', ['rollback'], 'pages slow', 'b 1', 'b'], // goes on with the unfinished rollback
  ['d1', ['d'], 'pull fails', 'd 1', 'c'],
  ['d1', ['d'], 'pull cut off', 'd 1', 'c'],
  ['d1', ['d'], 'server fails', 'c 1', '-'],
  ['d1', ['d'], 'pages slow', 'd 1', 'c'],
  ['d1', ['e'], 'pull fails', 'd 1', 'c'],
  ['d1', ['e'], 'server fails', 'e', '-'], // d is down: no way back
  ['d2', ['d'], 'pull fails', 'd 2', '-'],
  ['d2', ['d'], 'pull cut off', 'd 2', '-'],
  ['d2', ['d'], 'server fails', 'd 2', '-'], // c must not run on what d wrote
  ['d2', ['d'], 'pages slow', 'd 2', '-'],
  ['d2', ['e'], 'pull fails', 'd 2', '-'],
  ['left', ['rollback'], 'pull fails', 'b 1', 'b'],
  ['left', ['rollback'], 'pull cut off', 'b 1', 'b'],
  ['cut', ['d'], 'server fails', 'd 1', '-'],
  ['level of d unknown', ['d'], 'server fails', 'd', '-'],
  ['level of c unknown', ['d'], 'server fails', 'd 2', '-'],
  ['job1', ['e'], 'pull fails', 'c 1', 'b'],
  ['job1', ['e'], 'server fails', 'c 1', '-'],
  ['job1', ['e'], 'pages slow', 'e 1', 'c'],
  ['job1', ['e'], 'stopped after up', 'e 1', 'c'],
  ['job2', ['e'], 'server fails', 'e 2', '-'], // c must not run on what e wrote
  ['job2', ['e'], 'pages slow', 'e 2', '-'],
  ['first', ['e'], 'pull fails', 'c', '-'],
  ['first', ['e'], 'server fails', 'c', '-'],
  ['first', ['e'], 'pages slow', 'e 1', '-'],
  ['left', ['b'], 'server fails', 'b 1', 'b'], // finished by hand
  ['left', ['rollback'], 'server fails', 'c 1', 'b'],
  ['left', ['e'], 'pull fails', 'b 1', 'b'],
  ['left', ['e'], 'server fails', 'b 1', '-'],
  ['proven', ['rollback'], 'probe refuses', 'b 1', 'b'],
  ['proven', ['rollback'], 'stopped after up', 'b 1', 'b'],
  ['d1', ['d'], 'probe refuses', 'd 1', 'c'],
];
test('each state a roll-out starts from, broken at each point, leaves .env on what runs and a way back that is right', () => {
  const wrong = [];
  for (const [state, args, where, want, pick] of table) {
    const row = `${state}, ${args[0]}, ${where}`;
    const dir = states[state]();
    if (where === 'pages slow') writeFileSync(join(dir, 'answers-news'), slow);
    const job = state.startsWith('job') || state === 'first' ? { ROLLOUT_ID: '1-1' } : {};
    const found = /^(d1|d2|cut|level)/.test(state) ? down : {};
    const r = rollout(dir, args, { PACE: '10', ...job, ...found, ...breaks[where] });
    const env = read(dir, '.env');
    const named = ['SERVER_TAG', 'SERVER_LEVEL'].map(k => env.match(new RegExp(`^${k}=(.*)$`, 'm'))?.[1]).filter(Boolean).join(' ');
    const last = read(dir, 'upenv').trim().split('\n').at(-1) || ups(dir).at(-1)?.split(' ')[1];
    if (r.status === 0) wrong.push(`${row}: exit 0`);
    if (named !== want) wrong.push(`${row}: .env names ${named}, want ${want}`);
    if (last && last !== want.split(' ')[0]) wrong.push(`${row}: compose last started ${last}`);
    rmSync(join(dir, 'answers-news'), { force: true });
    const back = rollout(dir, ['rollback']);
    const picked = back.status === 0 ? read(dir, '.env').match(/^SERVER_TAG=(.*)$/m)[1] : '-';
    if (picked !== pick) wrong.push(`${row}: then rollback picks ${picked}, want ${pick}\n${back.out}`);
  }
  assert.deepEqual(wrong, []);
});

test('a release run again that may not go back is left alone, and the operator is told what not to start', () => {
  const dir = states.d2();
  const r = rollout(dir, ['d'], { PS: restarting, ...down });
  assert.equal(r.status, 1, r.out);
  assert.match(r.out, /nothing is put back[^\n]*rollback level \(1\)[^\n]*the one of d \(2\)/);
  assert.match(r.out, /do not start c on this data, even when the schema number is the same/);
  assert.match(r.out, /docker compose restart server/);
  assert.doesNotMatch(read(dir, 'log'), /compose (stop|run)/);
});

test('the messages of a way back name what comes back', () => {
  const again = rollout(states.proven(), ['c'], { PS: restarting });
  assert.match(again.out, /::error::c opens the database: starting it again/);
  assert.doesNotMatch(again.out, /back to the previous images/);
  assert.match(rollout(states.proven(), ['rollback'], { PS: restarting }).out, /back to the images of c/);
  const refusedProbe = rollout(states.proven(), ['rollback'], { PS: restarting, PROBE: 'refuse' }).out;
  assert.match(refusedProbe, /the server of b migrated the database and the server of c refuses it/);
  assert.match(refusedProbe, /and the images of c were not put back/);
});

test('an unfinished rollback finished by hand is finished', () => {
  const dir = states.left();
  assert.equal(rollout(dir, ['b']).status, 0);
  assert.equal(read(dir, 'replaced'), 'b - - -\n');
  writeFileSync(join(dir, 'log'), '');
  refused(dir, /not noted/);
});

// ---- the roll-out's record ----

const at = seconds => new Date((T + seconds) * 1000).toISOString().replace('Z', '000000Z');
const request = (seconds, status = 200) => `${at(seconds)} state  ${status} POST play.site.test/heartbeat [account 7, DE]\n`;

const thrown = seconds => `${at(seconds)} fail: Microsoft.AspNetCore.Server.Kestrel[13] Connection id "0HN", Request id "0HN:1": An unhandled exception was thrown by the application. System.InvalidOperationException: boom\n`;

/** state.db with these expeditions: [id, end_ts, last_seen], times in seconds from T (null: NULL). */
function database(dir, hunts) {
  const code = 'import json, sqlite3, sys\ncon = sqlite3.connect(sys.argv[1])\ncon.execute("CREATE TABLE expeditions (id INTEGER PRIMARY KEY, end_ts REAL, last_seen REAL)")\n'
    + 'con.executemany("INSERT INTO expeditions VALUES (?, ?, ?)", json.loads(sys.argv[2]))\ncon.commit()';
  const r = spawnSync(PYTHON, ['-c', code, join(dir, 'state.db'), JSON.stringify(hunts.map(([id, ...times]) => [id, ...times.map(t => t === null ? null : T + t)]))], { encoding: 'utf8' });
  assert.equal(r.status, 0, r.stderr);
}

/** Runs the background measurement as record_start starts it, on a record folder that holds `record`, and returns the summary. */
function measure(record, files, hunts, old = 'old') {
  const dir = host({ files: { 'server-id': 'new\n', ...files } });
  const folder = 'rollout-record/1-1';
  mkdirSync(join(dir, folder), { recursive: true });
  for (const [name, content] of Object.entries(record)) writeFileSync(join(dir, folder, name), content);
  if (hunts) database(dir, hunts);
  const r = rollout(dir, ['measure', folder, old], { PACE: '10' });
  assert.equal(r.status, 0, r.out);
  // a Windows python ends the lines with \r\n
  return { dir, folder, summary: read(dir, `${folder}/summary.md`).replaceAll('\r', ''), ended: Number(read(dir, 'now')) - T };
}

test('the record: the gap between the servers, the hunts cut, and when /stats/online is back under 1 s', () => {
  const { summary, ended, dir, folder } = measure(
    { sha: 'e'.repeat(40) + '\n', done: 'healthy\n', hunts: '1\n2\n3\n4\n' },
    {
      // the old server's last answer at 5 s (a later warning line and a 502 are none), the new one's first at 55 s
      'old.log': request(1) + request(5) + `${at(30)} warning: in-game page opened 121 times\n` + request(31, 502),
      'new.log': `${at(50)} listening on http://0.0.0.0:8080\n` + request(55.2),
      plan: `0 200 0.010\n${T + 20} 000 5.000\n${T + 60} 200 3.200\n${T + 100} 200 0.050\n`,
    },
    // 1 heartbeats again, 2 never, 3 never and was closed by a new launch, 4 ended by its own game, 5 did not run before
    [[1, null, 200], [2, null, 1], [3, 2, 2], [4, 4, 3], [5, -900, -900]]);
  assert.match(summary, new RegExp(`^### Roll-out record of ${'e'.repeat(12)}: healthy\n`));
  assert.match(summary, /\| Gap: [^|]*\| 50 s \|/);
  assert.match(summary, /\| Hunts running before \/ cut \| 4 \/ 2 \|/);
  assert.match(summary, /\| `\/stats\/online` back under 1 s \| 95 s after the last answered request \|/);
  assert.ok(!summary.includes('account'), summary);
  assert.ok(ended >= 280 && ended < 400, `watched until 180 s of fast answers, ended at ${ended} s`);
  assert.equal(rollout(dir, ['wait', folder.split('/')[1]]).out.replaceAll('\r', ''), summary);
});

test('a server that never answers again: the watch ends after 25 minutes and says what it could not measure', () => {
  const { summary, ended } = measure({ sha: 'abc\n', done: 'failed\n', hunts: '1\n' },
    { 'old.log': request(5), 'new.log': '', plan: '0 000 5.000\n' });
  assert.ok(ended >= 1500 && ended < 1600, `ended at ${ended} s`);
  assert.match(summary, /: failed\n/);
  assert.match(summary, /\| Gap: [^|]*\| not measured: no request line of the new server \|/);
  assert.match(summary, /\| Hunts running before \/ cut \| 1 \/ not measured \|/);
  assert.match(summary, /\| `\/stats\/online` back under 1 s \| not measured \|/);
});

test('no log, no snapshot and no database: the record says so instead of showing zeros', () => {
  const { summary } = measure({ done: 'healthy\n' }, { 'old.log': '', 'new.log': '' });
  assert.match(summary, /\| Gap: [^|]*\| not measured: no request line of the old server \|/);
  assert.match(summary, /\| Hunts running before \/ cut \| not measured \/ not measured \|/);
});

test('a roll-out with ROLLOUT_ID notes the running hunts, starts the measurement in the background and records how it ended', () => {
  const dir = host({ files: { ...images(['e', 'c']), 'server-id': 'old\n' } });
  // 1 runs; 2 has been silent for longer than HEARTBEAT_TIMEOUT, 3 has ended, 4 never sent a heartbeat
  database(dir, [[1, null, -10], [2, null, -200], [3, -5, -5], [4, null, null]]);
  const r = rollout(dir, ['e'], { ROLLOUT_ID: '12-1' });
  assert.equal(r.status, 0, r.out);
  assert.equal(read(dir, 'rollout-record/12-1/hunts').trim(), '1');
  assert.equal(read(dir, 'rollout-record/12-1/done'), 'healthy\n');
  const log = read(dir, 'log').split('\n');
  const started = log.findIndex(l => l.startsWith('nohup sh rollout-record/12-1/rollout.sh measure rollout-record/12-1 old'));
  assert.ok(started >= 0 && started < log.findIndex(l => l.startsWith('docker compose up -d')), 'the measurement starts before the old server stops');
});

test('a host without the python image gets it before the old server stops, for the hunts of this roll-out', () => {
  const dir = host({ files: images(['e', 'c']) });
  assert.equal(rollout(dir, ['e'], { ROLLOUT_ID: '12-1', GONE: '1' }).status, 0);
  const log = read(dir, 'log').split('\n');
  const pulled = log.findIndex(l => l.startsWith('docker pull -q python:'));
  assert.ok(pulled >= 0 && pulled < log.findIndex(l => l.startsWith('docker compose up -d')), read(dir, 'log'));
});

test('a measurement that fails neither fails the roll-out nor stops its rollback', () => {
  // no server container found, no python image, no database
  const ok = host({ files: images(['e', 'c']) });
  const healthy = rollout(ok, ['e'], { ROLLOUT_ID: '12-1', RUNFAIL: '1' });
  assert.equal(healthy.status, 0, healthy.out);
  assert.ok(!existsSync(join(ok, 'rollout-record/12-1/hunts')));

  const bad = host({ files: images(['e', 'c']) });
  const rolled = rollout(bad, ['e'], { ROLLOUT_ID: '12-1', RUNFAIL: '1', PS: 'web running healthy\\nserver restarting \\ncaddy running\\n' });
  assert.equal(rolled.status, 1, rolled.out);
  assert.match(read(bad, '.env'), /^SERVER_TAG=c$/m);
  assert.equal(read(bad, 'rollout-record/12-1/done'), 'rolled back to the previous images\n');
});

test('a docker client that ignores SIGTERM does not hold the roll-out', () => {
  const dir = host({ files: images(['e', 'c']) });
  const before = Date.now();
  const r = rollout(dir, ['e'], { ROLLOUT_ID: '12-1', STUCK: '1' });
  const seconds = (Date.now() - before) / 1000;
  assert.equal(r.status, 0, r.out);
  assert.ok(seconds < 60, `the two calls are cut off after 15 s and 20 s, not left for 90 s: ${seconds} s`);
  assert.equal(read(dir, 'rollout-record/12-1/done'), 'healthy\n');
});

test('no server container before or after is not measured, not "not replaced"', () => {
  const { summary } = measure({ done: 'failed\n' }, { 'server-id': '', 'old.log': '', 'new.log': '' }, undefined, '');
  assert.match(summary, /\| Gap: [^|]*\| not measured: no request line of the old server \|/);
});

test('a killed measurement leaves no line of the server log with an account on the host', () => {
  for (const signal of ['TERM', 'KILL']) {
    const dir = host({ files: { 'old.log': request(1) + request(5), plan: '0 000 5.000\n' } });
    mkdirSync(join(dir, 'rollout-record/1-1'), { recursive: true });
    const r = rollout(dir, ['measure', 'rollout-record/1-1', 'old'], { KILL: signal });
    assert.notEqual(r.status, 0, signal);
    const copy = join(dir, 'rollout-record/1-1/old.log');
    // TERM: removed; KILL runs no handler, so what is left holds times only
    if (signal === 'TERM') assert.ok(!existsSync(copy), r.out);
    else assert.equal(read(dir, 'rollout-record/1-1/old.log').replaceAll('\r', ''), `${at(1)}\n${at(5)}\n`);
  }
});

test('the record counts the 5xx answers of the new server\'s first 5 minutes', () => {
  const { summary, dir, folder } = measure({ sha: 'abc\n', done: 'healthy\n' }, {
    'old.log': request(5) + request(6, 500),
    // real shapes: a request line, a handler that threw (Kestrel's line alone), a failed connect (both lines, one failure), and one after the 5 minutes
    'new.log': request(50) + request(60, 502) + thrown(70) + thrown(349) + thrown(80).replace('InvalidOperationException', 'BadHttpRequestException') + `${at(349)} error  500 POST play.site.test/Connect 0 bytes, no reply, 5 ms, InvalidOperationException: boom\n` + request(351, 503),
    plan: `0 000 5.000\n${T + 200} 200 0.050\n`,
  });
  assert.match(summary, /\| 5xx answers in the new server's first 5 minutes \| 3 \|/);
  for (const name of ['errors.log', 'new.start']) assert.ok(!existsSync(join(dir, folder, name)), name);
});

test('one slow answer between fast ones does not move the time to normal, two in a row do', () => {
  const back = slow => measure({ sha: 'abc\n', done: 'healthy\n' }, {
    'old.log': request(5), 'new.log': request(40) + request(330),
    plan: `0 000 5.000\n${T + 40} 200 0.050\n${T + 200} 200 1.200\n${T + slow} 200 0.050\n`,
  }).summary;
  assert.match(back(220), /back under 1 s \| 35 s after/);
  assert.match(back(220), /\| Single slow answers ignored \| 1, the slowest 1\.2 s \|/);
  assert.match(back(240), /back under 1 s \| 235 s after/);
});

test('a log that was read only in part is not measured, not a low count', () => {
  const { summary } = measure({ done: 'healthy\n' }, { 'old.log': request(5), 'new.log': request(50) + request(60, 502), plan: '0 200 0.010\n' });
  assert.match(summary, /first 5 minutes \| at least 1, log read in part \(covers only 10 s\) \|/);
  assert.match(alert(record({ errors: 'at least 21, log read in part (covers only 40 s)' })).sent.content, /at least 21[^\n]*\(limit 20\)/);
});

test('the alert offers no rollback after a roll-out that put nothing back', () => {
  const { content } = alert(record({ verdict: 'failed, nothing put back (see the log of the deploy job)' })).sent;
  assert.match(content, /roll-out failed, nothing put back/);
  assert.match(content, /was not put back, and `rollout\.sh rollback` is no way back here/);
  assert.doesNotMatch(content, /To go back to the version before/);
  for (const verdict of ['failed (see the log of the deploy job)', 'in place after a second start'])
    assert.match(alert(record({ verdict })).sent.content, /sh rollout\.sh rollback ffffffffffff`\. Read the end of the run's roll-out log first/);
});

test('a watch ended on purpose judges what it has, without what it could not measure and without the command', () => {
  const byHand = record({ verdict: 'failed (see the log of the deploy job)', normal: 'not measured', hunts: '3 / not measured: watched only 40 s of the new server', errors: '90' }) + '| Watch | ended by a rollback by hand |\n';
  const { sent } = alert(byHand);
  for (const part of ['roll-out failed', '90 5xx answers']) assert.ok(sent.content.includes(part), sent.content);
  assert.doesNotMatch(sent.content, /not measured|rollout\.sh rollback/);
  assert.equal(alert(record({ normal: 'not measured', errors: 'at least 3, log read in part (covers only 40 s)' }) + '| Watch | ended by a rollback by hand |\n').sent, null);
});

test('how a roll-out ended still alerts when the next roll-out ended its watch', () => {
  for (const [verdict, alerts] of [['failed (see the log of the deploy job)', true], ['healthy', false]]) {
    const dir = host({ files: images(['e', 'c']) });
    mkdirSync(join(dir, 'rollout-record/11-1'), { recursive: true });
    writeFileSync(join(dir, 'rollout-record/11-1/sha'), 'a'.repeat(40) + '\n');
    writeFileSync(join(dir, 'rollout-record/11-1/done'), `${verdict}\n`);
    assert.equal(rollout(dir, ['e'], { ROLLOUT_ID: '12-1' }).status, 0);
    const waited = rollout(dir, ['wait', '11-1']).out;
    assert.match(waited, /ended by the next roll-out/);
    const { sent } = alert(waited);
    assert.equal(sent !== null, alerts, waited);
    if (sent) assert.match(sent.content, /- roll-out failed/);
  }
});

// ---- the alert ----

const record = ({ verdict = 'healthy', gap = '40 s', hunts = '40 / 5', normal = '120 s after the last answered request', errors = '20' } = {}) =>
  `### Roll-out record of abc: ${verdict}\n\n| Measure | Value |\n|---|---|\n| Gap: last answered request to the new server's first | ${gap} |\n| Hunts running before / cut | ${hunts} |\n` +
  `| \`/stats/online\` back under 1 s | ${normal} |\n| 5xx answers in the new server's first 5 minutes | ${errors} |\n`;

/** `rollout.sh alert` on a record (null: none): the exit status, the output and the message posted to Discord (null: none). */
function alert(text, env = {}) {
  const dir = host({ files: text === null ? {} : { 'record.md': text } });
  const r = rollout(dir, ['alert', 'record.md'], { DEPLOY_ALERT_WEBHOOK: 'https://discord.test/secret-hook', TAG: 'server-9.9.9', SHA: 'f'.repeat(40), RUN_URL: 'https://run.test/1', ...env });
  return { ...r, sent: existsSync(join(dir, 'sent')) ? JSON.parse(read(dir, 'sent')) : null };
}

test('a record at its limits, or of a roll-out that replaced no server, sends nothing', () => {
  for (const text of [record(), record({ gap: 'none: the server container was not replaced', normal: 'not measured', errors: 'none: the server container was not replaced' })]) {
    const r = alert(text);
    assert.equal(r.status, 0, r.out);
    assert.equal(r.sent, null, r.out);
  }
});

test('each number over its limit is named in one message with the run and the rollback command', () => {
  const r = alert(record({ hunts: '40 / 6', normal: '121 s after the last answered request', errors: '21' }));
  assert.equal(r.status, 0, r.out);
  assert.deepEqual(r.sent.allowed_mentions, { parse: [] });
  for (const part of ['server-9.9.9 (ffffffffffff), roll-out healthy', 'only after 121 s (limit 120 s)', '6 hunts cut (limit 5)', '21 5xx answers', 'https://run.test/1', 'sh rollout.sh rollback ffffffffffff`'])
    assert.ok(r.sent.content.includes(part), `${part} in ${r.sent.content}`);
});

test('the repository variables move the limits; what is not a number leaves the default', () => {
  const over = record({ hunts: '40 / 6', normal: '121 s after the last answered request', errors: '21' });
  assert.equal(alert(over, { DEPLOY_ALERT_SECONDS: '121', DEPLOY_ALERT_ERRORS: '21', DEPLOY_ALERT_HUNTS_CUT: '6' }).sent, null);
  assert.match(alert(over, { DEPLOY_ALERT_SECONDS: 'x', DEPLOY_ALERT_ERRORS: '', DEPLOY_ALERT_HUNTS_CUT: '6' }).sent.content, /limit 120 s[\s\S]*limit 20/);
});

test('what was not measured alerts too', () => {
  const r = alert(record({ hunts: '3 / not measured: watched only 40 s of the new server', normal: 'not reached: still slow or unanswered 900 s after the last answered request', errors: 'at least 0, log read in part (covers only 40 s)' }));
  for (const part of ['not reached', 'hunts cut: not measured', 'covers only 40 s']) assert.ok(r.sent.content.includes(part), r.sent.content);
  for (const text of [null, 'No roll-out record: the report failed (~/web/rollout-record/1-1/measure.log).\n']) assert.match(alert(text).sent.content, /there is no roll-out record/);
});

test('a roll-out that did not end healthy alerts with good numbers, also when the server was not replaced', () => {
  for (const verdict of ['failed (see the log of the deploy job)', 'in place after a second start']) {
    for (const gap of ['40 s', 'none: the server container was not replaced']) assert.ok(alert(record({ verdict, gap })).sent.content.includes(`- roll-out ${verdict}`), `${verdict}, ${gap}`);
  }
});

test('the webhook is not on the command line of curl', () => {
  const dir = host({ files: { 'record.md': record({ errors: '99' }) } });
  assert.equal(rollout(dir, ['alert', 'record.md'], { DEPLOY_ALERT_WEBHOOK: 'https://discord.test/secret-hook' }).status, 0);
  assert.ok(!read(dir, 'curlargs').includes('secret-hook'), read(dir, 'curlargs'));
  assert.equal(read(dir, 'curlconfig'), 'url = "https://discord.test/secret-hook"\n');
});

test('a roll-out that was rolled back gets no rollback command', () => {
  const r = alert(record({ verdict: 'rolled back to the previous images', errors: '99' }));
  assert.ok(!r.sent.content.includes('rollout.sh'), r.sent.content);
});

test('a message that was not sent is a warning without the webhook, and fails only a test', () => {
  const over = record({ errors: '99' });
  for (const env of [{ CURLCODE: '000' }, { CURLCODE: '200' }, { CURLCODE: '301' }, { DEPLOY_ALERT_WEBHOOK: '' }]) {
    const r = alert(over, env);
    assert.equal(r.status, 0, r.out);
    assert.match(r.out, /::warning::the alert was not sent/);
    assert.ok(!r.out.includes('secret-hook'), r.out);
    assert.equal(alert(over, { ...env, DEPLOY_ALERT_TEST: '1' }).status, 1);
  }
  assert.match(alert(over, { DEPLOY_ALERT_TEST: '1' }).sent.content, /^TEST, nothing happened\. Deploy alert:/);
});

test('wait without a record says so', () => {
  const r = rollout(host(), ['wait', '99-1']);
  assert.equal(r.status, 0);
  assert.match(r.out, /^No roll-out record/);
});
