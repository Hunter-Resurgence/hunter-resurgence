// After a launcher release (vX.Y.Z) is published or a server deploy (server-X.Y.Z) succeeded: tell the Discord forum threads of what reached players (docs/deploy.md, "Discord threads at release").
// The range is the commits from the previous tag of the same kind to TAG; each commit's merged pull requests and the issues they close hold the thread links, and the pull request's files say which side it changed.
// Env: DISCORD_BOT_TOKEN, DISCORD_GUILD_ID (either missing: a notice and exit 0), GH_TOKEN, GITHUB_REPOSITORY, TAG (vX.Y.Z or server-X.Y.Z), FROM (optional: the range starts at this tag instead).
// Needs Node 20+ (fetch), no packages.
import { pathToFileURL } from 'node:url';
import { setTimeout as sleep } from 'node:timers/promises';

const { DISCORD_BOT_TOKEN: token, DISCORD_GUILD_ID: guild, GH_TOKEN: ghToken, GITHUB_REPOSITORY: repo, TAG: tag = '', FROM: fromTag } = process.env;
const DISCORD = 'https://discord.com/api/v10';
const GITHUB = 'https://api.github.com';
const THREAD = 11, FORUM = 15;
const TRUSTED = ['OWNER', 'MEMBER', 'COLLABORATOR'];
const SUPPRESS_EMBEDS = 1 << 2;
const kind = tag.startsWith('server-') ? 'server' : 'launcher'; // the side this run ships

// forum name -> the tag of a resolved thread, and the word of the reply
const FORUMS = { 'bug-reports': { tag: 'Resolved', verb: 'Fixed' }, ideas: { tag: 'Done', verb: 'Done' } };
const STATUS = { 'bug-reports': ['Open', 'In progress', 'Resolved', "Won't fix"], ideas: ['Idea', 'Planned', 'Done', 'Not planned'] };
// the key of FORUMS for a channel name, which may start with an emoji and a separator (🐞-bug-reports); undefined for any other channel
export function forumKey(name) {
  const key = name.replace(/^[^a-z]+/, '');
  return Object.hasOwn(FORUMS, key) ? key : undefined;
}

// the sides a pull request changed, from its files: the server and website go live with a server-X.Y.Z deploy, the launcher with a vX.Y.Z release; the shared projects ship in both; anything else (docs, tests, workflows) in neither
const SIDES = [
  [/^(server|src\/Web|src\/Shared|deploy)\//, ['server']],
  [/^(src\/Launcher|tools\/backup)\//, ['launcher']],
  [/^src\/(Ui|Services|Restore)\//, ['server', 'launcher']],
];
export function sides(files) {
  const out = new Set();
  for (const f of files) for (const [re, s] of SIDES) if (re.test(f)) s.forEach((x) => out.add(x));
  return out;
}

// the reply of one side; verb is the forum's word (Fixed, Done); the version stays as plain text and nothing is a link
export function text(side, verb, version) {
  return side === 'server' ? `✅ ${verb}, it's live now. Nothing to install.` : `✅ ${verb} in the launcher (${version}). It updates itself the next time you open it.`;
}

// whether the bot already posted that side's reply in the thread (contents of its own messages): a re-run posts nothing twice, and a thread needing both sides is resolved once both are out
export function posted(contents, side, verb) {
  return contents.some((c) => (side === 'server' ? c === text(side, verb) : c.startsWith(`✅ ${verb} in the launcher (`)));
}

// no thread or issue id is logged: the log of a public repository is public
const scrub = (s) => s.replace(/\d{15,}/g, '<id>');

async function github(path, query) {
  const res = await fetch(path.startsWith('http') ? path : GITHUB + path, {
    method: query ? 'POST' : 'GET',
    headers: { Authorization: `Bearer ${ghToken}`, Accept: 'application/vnd.github+json', 'X-GitHub-Api-Version': '2022-11-28', 'User-Agent': 'discord-release-threads' },
    body: query && JSON.stringify(query),
  });
  if (!res.ok) throw new Error(`GitHub ${path.split('?')[0]}: ${res.status} ${(await res.text()).slice(0, 300)}`);
  return res.json();
}

async function discord(method, path, body) {
  for (let attempt = 0; ; attempt++) {
    const res = await fetch(DISCORD + path, {
      method,
      headers: { Authorization: `Bot ${token}`, 'Content-Type': 'application/json', 'User-Agent': `DiscordBot (https://github.com/${repo}, 1)` },
      body: body && JSON.stringify(body),
    });
    if (res.status === 429 && attempt < 5) {
      const { retry_after = 1 } = await res.json().catch(() => ({}));
      await sleep(Math.ceil(retry_after * 1000));
      continue;
    }
    if (!res.ok) throw new Error(`Discord ${method} ${scrub(path)}: ${res.status} ${(await res.text()).slice(0, 300)}`);
    return res.status === 204 ? null : res.json();
  }
}

// the sides a thread still waits for: a side is out only when no pull request that links the thread and changes that side is in that side's open range (merged after what that side last shipped)
export function waitsFor(id, open) {
  return open.filter(([side, threads]) => threads.get(id)?.has(side)).map(([side]) => side);
}

const version = (t) => t.match(/^server-(\d+)\.(\d+)\.(\d+)$/)?.slice(1).map(Number);
const byVersion = (a, b) => a[0] - b[0] || a[1] - b[1] || a[2] - b[2];

// the server-X.Y.Z tags whose deploy run succeeded, highest first: a tag whose deploy failed shipped nothing
async function deployed() {
  const { workflow_runs } = await github(`/repos/${repo}/actions/workflows/deploy.yml/runs?event=push&status=success&per_page=100`);
  return [...new Set(workflow_runs.map((r) => r.head_branch).filter(version))].sort((a, b) => byVersion(version(b), version(a)));
}

// the stable releases, newest first (drafts and prereleases are not what a player had)
async function releases() {
  return (await github(`/repos/${repo}/releases?per_page=100`)).filter((r) => !r.draft && !r.prerelease).map((r) => r.tag_name);
}

// the tag before TAG: the highest lower server-X.Y.Z tag that was deployed, or the stable release before it
// (not the last run that worked: a failed or missed run is not caught up, start it by hand with that tag; an empty green deploy counts as deployed)
async function previousTag() {
  if (kind === 'server') return (await deployed()).find((t) => byVersion(version(t), version(tag)) < 0);
  const stable = await releases();
  const i = stable.indexOf(tag);
  if (i < 0) throw new Error(`no published release ${tag}`);
  return stable[i + 1];
}

async function commitsOf(base, head) {
  const shas = [];
  for (let page = 1, total = 1; shas.length < total; page++) {
    const { commits, total_commits } = await github(`/repos/${repo}/compare/${encodeURIComponent(base)}...${encodeURIComponent(head)}?per_page=100&page=${page}`);
    if (!commits.length) break;
    shas.push(...commits.map((c) => c.sha));
    total = total_commits;
  }
  return shas;
}

async function filesOf(pr) {
  const files = [];
  for (let page = 1; ; page++) {
    const batch = await github(`/repos/${repo}/pulls/${pr}/files?per_page=100&page=${page}`);
    files.push(...batch.map((f) => f.filename));
    if (batch.length < 100) return files;
  }
}

// pull request number -> { sides, threads }: the sides it changed and the threads linked in its body and in the bodies of the issues it closes, only when a maintainer opened them (anyone can edit their own body after the merge, and a Dependabot body quotes third parties)
const linked = new Map();
async function linksOf(pr) {
  if (linked.has(pr.number)) return linked.get(pr.number);
  const [owner, name] = repo.split('/');
  const changed = sides(await filesOf(pr.number));
  const bodies = TRUSTED.includes(pr.author_association) ? [pr.body ?? ''] : [];
  const q = 'query($o:String!,$n:String!,$p:Int!){repository(owner:$o,name:$n){pullRequest(number:$p){closingIssuesReferences(first:50){nodes{body authorAssociation repository{nameWithOwner}}}}}}';
  const { data, errors } = await github(`${GITHUB}/graphql`, { query: q, variables: { o: owner, n: name, p: pr.number } });
  if (errors) throw new Error(`GitHub GraphQL: ${JSON.stringify(errors).slice(0, 300)}`);
  for (const i of data.repository.pullRequest.closingIssuesReferences.nodes)
    if (i.repository.nameWithOwner.toLowerCase() === repo.toLowerCase() && TRUSTED.includes(i.authorAssociation)) bodies.push(i.body ?? '');
  // a link is https://discord.com/channels/<guild id>/<thread id>, maybe with a message id after
  const threads = new Set();
  for (const body of bodies)
    for (const [, g, id] of body.matchAll(/https:\/\/discord\.com\/channels\/(\d+)\/(\d+)/g)) if (g === guild) threads.add(id);
  linked.set(pr.number, { sides: changed, threads });
  return linked.get(pr.number);
}

// thread id -> the sides changed by the merged pull requests between base and head that link it
async function threadsOf(base, head) {
  const main = (await github(`/repos/${repo}`)).default_branch;
  const prs = new Map();
  for (const sha of await commitsOf(base, head)) {
    for (const pr of await github(`/repos/${repo}/commits/${sha}/pulls`)) if (pr.merged_at && pr.base.ref === main) prs.set(pr.number, pr);
  }
  const out = new Map();
  for (const pr of prs.values()) {
    const { sides: changed, threads } = await linksOf(pr);
    for (const id of threads) out.set(id, new Set([...(out.get(id) ?? []), ...changed]));
  }
  console.log(`${base}...${head}: ${prs.size} merged pull request(s), ${out.size} linked thread(s)`);
  return out;
}

// posts this run's reply unless the bot already did, and resolves the thread unless a side it needs is not out yet (waiting)
async function resolve(id, waiting, me) {
  const thread = await discord('GET', `/channels/${id}`);
  if (thread.type !== THREAD || thread.guild_id !== guild) return console.log('Skipped a link: not a thread of the server');
  const forum = await discord('GET', `/channels/${thread.parent_id}`);
  const name = forumKey(forum.name);
  if (forum.type !== FORUM || !name) return console.log('Skipped a link: not a thread of bug-reports or ideas');

  const { tag: done, verb } = FORUMS[name];
  const target = forum.available_tags.find((t) => t.name === done);
  if (!target) throw new Error(`the forum ${name} has no tag "${done}"`);
  if ((thread.applied_tags ?? []).includes(target.id)) return console.log(`Skipped a thread of ${name}: already ${done}`);

  // ponytail: the newest 100 messages only; page with before= if bug threads grow that long
  const mine = (await discord('GET', `/channels/${id}/messages?limit=100`)).filter((m) => m.author.id === me).map((m) => m.content);
  if (!posted(mine, kind, verb)) await discord('POST', `/channels/${id}/messages`, { content: text(kind, verb, tag), allowed_mentions: { parse: [] }, flags: SUPPRESS_EMBEDS });
  if (waiting.length) return console.log(`Told a thread of ${name} about the ${kind} side; it waits for the ${waiting.join(' and ')} side`);

  const status = forum.available_tags.filter((t) => STATUS[name].includes(t.name)).map((t) => t.id);
  const applied_tags = [...(thread.applied_tags ?? []).filter((t) => !status.includes(t)), target.id];
  await discord('PATCH', `/channels/${id}`, { applied_tags, archived: true }); // not locked: a reply from the reporter unarchives it
  console.log(`Resolved a thread of ${name}: ${done}`);
}

async function main() {
  if (!token || !guild) return console.log('::notice::No DISCORD_BOT_TOKEN or DISCORD_GUILD_ID: no thread updated');
  if (!/^(v\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?|server-\d+\.\d+\.\d+)$/.test(tag)) {
    console.log('::error::TAG is not vMAJOR.MINOR.PATCH[-suffix] or server-MAJOR.MINOR.PATCH');
    process.exit(1);
  }
  if (tag.includes('-') && kind === 'launcher') return console.log('::notice::A prerelease: no thread updated'); // the launcher updates itself from stable releases only

  let links, open;
  try {
    const base = fromTag || (await previousTag());
    if (!base) return console.log(`::notice::No earlier ${kind === 'server' ? 'deploy' : 'release'}: nothing to compare`);
    links = await threadsOf(base, tag);
    // what is merged but not out yet on each side: after this tag on this side, after the last release or deploy on the other
    const main = (await github(`/repos/${repo}`)).default_branch;
    const other = kind === 'server' ? 'launcher' : 'server';
    const shipped = (other === 'server' ? await deployed() : await releases())[0];
    open = [[kind, await threadsOf(tag, main)], [other, shipped ? await threadsOf(shipped, main) : new Map()]];
  } catch (e) {
    console.log(`::error::${e.message}`);
    process.exit(1);
  }
  for (const [id, changed] of links) if (!changed.has(kind)) links.delete(id); // a thread of the other side only: its own run tells it
  if (!links.size) return console.log(`No Discord thread link of a ${kind} change in the range: nothing to do`);

  const me = (await discord('GET', '/users/@me')).id;
  for (const id of links.keys()) {
    try {
      await resolve(id, waitsFor(id, open), me);
    } catch (e) {
      console.log(`::error::${e.message}`);
      process.exitCode = 1;
    }
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) await main();

