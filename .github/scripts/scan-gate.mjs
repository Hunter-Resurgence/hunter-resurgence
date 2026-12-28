// A server deploy's check of the tagged commit's code scan, before anything is built (deploy.yml; docs/deploy.md, "Code scan before a tag").
// Refuses when a language of codeql.yml's matrix has no analysis of exactly this commit without an error, when such an analysis holds a finding whose alert is not dismissed, or when the API cannot say.
// Findings come from the commit's own analyses (their SARIF names each result's alert), not from main's open alerts, which show main's newest scan: another commit's.
// Usage: node scan-gate.mjs. Env: GH_TOKEN (security-events: read, actions: read), GITHUB_REPOSITORY, GITHUB_RUN_ID, SHA, SINCE (SHA's commit date), DEPLOY_SCAN_OVERRIDE (optional).
// Needs Node 20+, no packages.
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { setTimeout as delay } from 'node:timers/promises';

const WAITS = 20, WAIT_MS = 30_000; // a scan still running: 10 minutes, then the run is refused and re-run by hand

export function languages(workflow) {
  const list = /^\s+language: \[([^\]\n]+)\]\s*$/m.exec(workflow);
  if (!list) throw new Error('codeql.yml has no "language: [...]" line in its matrix');
  return list[1].split(',').map(name => name.trim());
}

export const github = (repo, token, fetch = globalThis.fetch) => async (path, accept = 'application/vnd.github+json') => {
  const res = await fetch(`https://api.github.com/repos/${repo}/${path}`, {
    headers: { accept, authorization: `Bearer ${token}`, 'x-github-api-version': '2022-11-28' },
    signal: AbortSignal.timeout(30_000),
  });
  if (!res.ok) throw new Error(`GitHub's API answered ${res.status} to ${path.split('?')[0]}: ${(await res.text()).slice(0, 200)}`);
  return res.json();
};

// the newest analysis without an error of each wanted language of `sha`, and the errors of the others
async function analyses(api, sha, wanted, since) {
  const good = new Map(), errors = new Map();
  for (let page = 1; ; page++) {
    const list = await api(`code-scanning/analyses?ref=refs/heads/main&tool_name=CodeQL&sort=created&direction=desc&per_page=100&page=${page}`);
    if (!Array.isArray(list)) throw new Error('GitHub\'s list of analyses is no list');
    for (const a of list) {
      const language = a.commit_sha === sha && wanted.find(l => a.category === `/language:${l}`);
      if (!language) continue;
      if (a.error !== '') errors.set(language, a.error);
      else if (!good.has(language)) good.set(language, a);
    }
    // newest first, and no analysis of a commit is older than the commit
    if (good.size === wanted.length || list.length < 100 || Date.parse(list.at(-1).created_at) < Date.parse(since)) return { good, errors };
  }
}

// a run that may still upload this commit's analyses; a scan by hand names its commit nowhere in the run, so any of them may be it
async function scanRunning(api, sha) {
  const { workflow_runs } = await api('actions/workflows/codeql.yml/runs?per_page=30');
  return workflow_runs.some(r => r.status !== 'completed' && (r.head_sha === sha || r.event === 'workflow_dispatch'));
}

// the findings of these analyses, by their alerts: every severity counts, a dismissal with a reason does not
async function findings(api, good) {
  const numbers = new Set();
  for (const a of good.values()) {
    if (!Number.isInteger(a.results_count)) throw new Error(`analysis ${a.id} has no results_count`);
    if (a.results_count === 0) continue;
    const sarif = await api(`code-scanning/analyses/${a.id}`, 'application/sarif+json');
    const results = sarif.runs.flatMap(run => run.results);
    if (results.length < a.results_count) throw new Error(`analysis ${a.id} counts ${a.results_count} findings and names ${results.length}`);
    for (const result of results) {
      const number = result.properties?.['github/alertNumber'];
      if (!Number.isInteger(number)) throw new Error(`a finding of analysis ${a.id} has no alert number`);
      numbers.add(number);
    }
  }
  const open = [], dismissed = [];
  for (const number of numbers) {
    const alert = await api(`code-scanning/alerts/${number}`);
    if (typeof alert.state !== 'string') throw new Error(`alert ${number} has no state`);
    if (alert.dismissed_reason) dismissed.push(`#${number} (${alert.dismissed_reason})`);
    else open.push(`#${number} ${alert.rule.id}, ${alert.state} on main: ${alert.html_url}`);
  }
  return { open, dismissed };
}

/** Resolves when `sha` may be deployed; rejects with what stops it. */
export async function check({ api, repo, sha, since, runId, workflow, override, log, sleep = delay }) {
  const named = override?.trim().toLowerCase();
  // before any call here: an urgent fix must also go out while the scan or the code scanning API is down (the ci check before this step still needs GitHub's API)
  if (named && named === sha) return log(`::warning::DEPLOY_SCAN_OVERRIDE names ${sha}: its code scan was NOT checked`);
  if (named) log('::notice::DEPLOY_SCAN_OVERRIDE is set, but not to this commit: ignored');

  const wanted = languages(workflow);
  const scan = `gh workflow run codeql.yml -R ${repo} --ref main`;
  const rerun = `gh run rerun ${runId} -R ${repo} --failed`;
  const urgent = 'An urgent fix that cannot wait: docs/deploy.md, "Code scan before a tag".';
  const ask = (...request) => api(...request).catch(e => {
    throw new Error([`${e.message}${e.cause ? ` (${e.cause.message})` : ''}`, 'To try again:', `  ${rerun}`, urgent].join('\n'));
  });
  let result;
  for (let waited = 0; ; waited++) {
    // asked before the analyses: a scan that ends between the two has uploaded them by then
    const running = await scanRunning(ask, sha);
    result = await analyses(ask, sha, wanted, since);
    const missing = wanted.filter(l => !result.good.has(l));
    if (!missing.length) break;
    if (running && waited < WAITS) {
      log(`no analysis yet for ${missing.join(', ')}; a CodeQL run is still going, waiting`);
      await sleep(WAIT_MS);
      continue;
    }
    throw new Error([
      `${sha} has no complete code scan:`,
      ...missing.map(l => `  /language:${l}: ${result.errors.has(l) ? `its analysis ended in an error (${result.errors.get(l).trim()})` : 'no analysis'}`),
      ...(running ? ['A CodeQL run is still running: when it is green, run', `  ${rerun}`, 'If it was not this commit\'s, scan it:'] : ['Scan this commit:']),
      `  ${scan} -f sha=${sha}`,
      'When that run is green:',
      `  ${rerun}`,
      'Then scan the newest commit again:',
      `  ${scan}`,
      urgent,
    ].join('\n'));
  }
  const { open, dismissed } = await findings(ask, result.good);
  if (open.length) {
    throw new Error([
      `the code scan of ${sha} has findings that are not dismissed:`,
      ...open.map(line => `  ${line}`),
      'Tag a commit with the fix (an alert fixed on main was fixed after this one), or dismiss a false positive with a reason on its page and run',
      `  ${rerun}`,
      urgent,
    ].join('\n'));
  }
  log(`code scan of ${sha}: ${wanted.join(', ')} analysed, no finding left open${dismissed.length ? `; dismissed: ${dismissed.join(', ')}` : ''}`);
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) {
  const { GH_TOKEN, GITHUB_REPOSITORY: repo, GITHUB_RUN_ID: runId, SHA: sha, SINCE: since, DEPLOY_SCAN_OVERRIDE: override } = process.env;
  try {
    const workflow = readFileSync(new URL('../workflows/codeql.yml', import.meta.url), 'utf8');
    await check({ api: github(repo, GH_TOKEN), repo, sha, since, runId, workflow, override, log: console.log });
  } catch (e) {
    // one annotation: its line breaks are written %0A
    const message = `Nothing deployed: ${e.message}`;
    console.log(`::error::${message.replaceAll('%', '%25').replaceAll('\r', '%0D').replaceAll('\n', '%0A')}`);
    process.exitCode = 1;
  }
}
