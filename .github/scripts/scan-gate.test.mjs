// node --test .github/scripts: what a server deploy's code scan check accepts and refuses, against stubbed answers of GitHub's API (the fields the script reads).
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { check, github, languages } from './scan-gate.mjs';

const workflow = readFileSync(new URL('../workflows/codeql.yml', import.meta.url), 'utf8');
const sha = 'a'.repeat(40), other = 'b'.repeat(40);
const ALL = ['actions', 'c-cpp', 'csharp', 'javascript-typescript', 'python', 'rust'];
const analysis = (language, over = {}) => ({ id: ALL.indexOf(language) + 1, commit_sha: sha, category: `/language:${language}`, error: '', results_count: 0, created_at: '2030-01-02T00:00:00Z', ...over });
const clean = ALL.map(l => analysis(l));
const withFinding = clean.map(a => (a.category === '/language:csharp' ? { ...a, results_count: 1 } : a));
const sarif = { runs: [{ results: [{ properties: { 'github/alertNumber': 7 } }] }] };
const alert = over => ({ state: 'open', dismissed_reason: null, rule: { id: 'cs/log-forging' }, html_url: 'https://example.test/alerts/7', ...over });

// answers: (path, the n-th call of that kind) => the body, or a Response; the result: the log, or a rejection
async function deploy(answers, over = {}) {
  const log = [], calls = [], seen = {};
  const fetch = async url => {
    const path = url.replace('https://api.github.com/repos/o/r/', '');
    calls.push(path);
    const kind = path.split('?')[0];
    const body = answers(path, (seen[kind] = (seen[kind] ?? 0) + 1));
    return body instanceof Response ? body : Response.json(body);
  };
  await check({ api: github('o/r', 't', fetch), repo: 'o/r', sha, since: '2030-01-01T00:00:00Z', runId: '5', workflow, log: line => log.push(line), sleep: async () => {}, ...over });
  return { log, calls };
}
const table = ({ analyses = clean, runs = [], alerts = alert() }) => path => {
  if (path.startsWith('code-scanning/analyses?')) return analyses;
  if (path.startsWith('actions/workflows/codeql.yml/runs')) return { workflow_runs: runs };
  if (path.startsWith('code-scanning/analyses/')) return sarif;
  if (path === 'code-scanning/alerts/7') return alerts;
  throw new Error(`unexpected request ${path}`);
};

test('the languages are those of the matrix in codeql.yml', () => {
  assert.deepEqual(languages(workflow), ALL);
  assert.throws(() => languages('matrix:\n  language:\n    - rust\n'), /no "language: \[\.\.\.\]" line/);
});

test('a commit with every analysis and no finding passes', async () => {
  const { log } = await deploy(table({}));
  assert.match(log.at(-1), /no finding left open/);
});

test('a missing language refuses with the commands to scan the commit and re-run', async () => {
  const analyses = [...clean.filter(a => a.category !== '/language:rust'), analysis('rust', { commit_sha: other })];
  await assert.rejects(deploy(table({ analyses })), e => {
    assert.match(e.message, /\/language:rust: no analysis/);
    assert.doesNotMatch(e.message, /\/language:python/);
    assert.ok(e.message.includes(`gh workflow run codeql.yml -R o/r --ref main -f sha=${sha}\n`));
    assert.ok(e.message.includes('gh run rerun 5 -R o/r --failed'));
    return true;
  });
});

test('an analysis with an error is missing, until another of the same commit has none', async () => {
  const broken = analysis('rust', { error: 'unsuccessful execution' });
  const rest = clean.filter(a => a.category !== '/language:rust');
  await assert.rejects(deploy(table({ analyses: [...rest, broken] })), /\/language:rust: its analysis ended in an error \(unsuccessful execution\)/);
  await deploy(table({ analyses: [broken, ...rest, analysis('rust')] }));
});

test('an older commit is found on a later page', async () => {
  const newer = Array(100).fill(analysis('rust', { commit_sha: other }));
  const { calls } = await deploy(path => (path.endsWith('&page=1') ? newer : clean));
  assert.equal(calls.length, 2);
});

test('an open finding refuses and is named, also one fixed on main since', async () => {
  await assert.rejects(deploy(table({ analyses: withFinding })), /#7 cs\/log-forging, open on main: https:\/\/example\.test\/alerts\/7/);
  await assert.rejects(deploy(table({ analyses: withFinding, alerts: alert({ state: 'fixed' }) })), /#7 cs\/log-forging, fixed on main/);
});

test('a finding dismissed with a reason passes', async () => {
  const { log } = await deploy(table({ analyses: withFinding, alerts: alert({ state: 'dismissed', dismissed_reason: 'false positive' }) }));
  assert.match(log.at(-1), /dismissed: #7 \(false positive\)/);
});

test('a finding the SARIF does not name refuses', async () => {
  const analyses = clean.map(a => (a.category === '/language:csharp' ? { ...a, results_count: 2 } : a));
  await assert.rejects(deploy(table({ analyses })), /counts 2 findings and names 1/);
});

test('a running scan is waited for, then refused as still running', async () => {
  const runs = [{ status: 'in_progress', head_sha: sha, event: 'push' }];
  const partial = clean.slice(1);
  const done = table({ runs });
  await deploy((path, n) => (path.startsWith('code-scanning/analyses?') && n === 1 ? partial : done(path)));
  await assert.rejects(deploy(table({ analyses: partial, runs })), /still running/);
  // neither a finished run nor another commit's push run is a reason to wait
  for (const run of [{ status: 'completed', head_sha: sha, event: 'push' }, { status: 'in_progress', head_sha: other, event: 'push' }]) {
    await assert.rejects(deploy(table({ analyses: partial, runs: [run] }), { sleep: () => assert.fail('waited') }), e => !/still running/.test(e.message) && /no analysis/.test(e.message));
  }
});

test('an API error or an unexpected answer refuses with the reason', async () => {
  await assert.rejects(deploy(() => new Response('{"message":"Resource not accessible by integration"}', { status: 403 })), /answered 403 to code-scanning\/analyses: .*not accessible/);
  await assert.rejects(deploy(() => ({ message: 'odd' })), /is no list/);
  await assert.rejects(deploy(() => new Response('<html>', { status: 200 })));
});

test('the override skips the check of exactly the commit it names, without a request', async () => {
  const down = () => new Response('', { status: 500 });
  const { log, calls } = await deploy(down, { override: ` ${sha.toUpperCase()}\n` });
  assert.equal(calls.length, 0);
  assert.match(log[0], /^::warning::.*NOT checked/);
});

test('an override for another commit changes nothing', async () => {
  await assert.rejects(deploy(table({ analyses: [] }), { override: other }), /no complete code scan/);
  const { log } = await deploy(table({}), { override: other });
  assert.match(log[0], /^::notice::.*ignored/);
});
