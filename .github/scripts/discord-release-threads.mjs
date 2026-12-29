// After a launcher release (vX.Y.Z) is published or a server deploy (server-X.Y.Z) succeeded: answer on Discord about what reached players (docs/deploy.md, "Discord threads at release").
// The range is the commits from the previous tag of the same kind to TAG; each commit's merged pull requests and the issues they close hold the Discord links and the prepared replies, and the pull request's files say which side it changed.
// Env: DISCORD_BOT_TOKEN, DISCORD_GUILD_ID (either missing: a notice and nothing is done), GH_TOKEN, GITHUB_REPOSITORY, TAG (vX.Y.Z or server-X.Y.Z), FROM (optional: the range starts at this tag instead).
// `check launcher|server|<from>..<to>` instead reads GitHub only and prints what a release would answer and what is missing; it needs no Discord token.
// Needs Node 20+ (fetch), no packages.
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';
import { setTimeout as sleep } from 'node:timers/promises';

const DISCORD = 'https://discord.com/api/v10';
const GITHUB = 'https://api.github.com';
const THREADS = [10, 11, 12], FORUM_TYPES = [15, 16];
// whose bodies count, by login: a body says what the bot says to players. Not the association GitHub reports, which also covers accounts that cannot write to the repository; the workflow's token cannot ask for permissions
const MAINTAINERS = ['yinyin99'];
const maintainer = (opened) => MAINTAINERS.includes(opened.author?.login);
const LOOK_BACK = 30 * 24 * 3600_000; // how far before this run's range a reply that had to wait is looked for
const CHANGED = 'text changed after posting: correct it by hand';
const SUPPRESS_EMBEDS = 1 << 2;
const LIMIT = 2000; // Discord's length limit of a message

// forum name -> the tag of a resolved thread, and the word of the reply
const FORUMS = { 'bug-reports': { tag: 'Resolved', verb: 'Fixed' }, ideas: { tag: 'Done', verb: 'Done' } };
const STATUS = { 'bug-reports': ['Open', 'In progress', 'Resolved', "Won't fix"], ideas: ['Idea', 'Planned', 'Done', 'Not planned'] };
// the key of FORUMS for a channel name, which may start with an emoji and a separator (🐞-bug-reports); undefined for any other channel
export function forumKey(name) {
  const key = name.replace(/^[^a-z]+/, '');
  return Object.hasOwn(FORUMS, key) ? key : undefined;
}

// the parts of the code a pull request changed: the server and website go live with a server-X.Y.Z deploy, the launcher (with its native library) with a vX.Y.Z release; the shared pages ship in both; anything else (docs, tests, workflows) in neither
const PARTS = [
  [/^(server|src\/Web|src\/Shared|deploy)\//, 'server'],
  [/^(src\/Launcher|tools\/backup|native)\//, 'launcher'],
  [/^src\/(Ui|Services|Restore)\//, 'shared'],
];
const SHIPS_WITH = /^Ships with:[ \t]*(.*?)[ \t]*$/im;

/** `body` is the pull request's when its author is trusted: a line `Ships with: launcher` there wins over the file rule (the launcher's start map is in src/Ui and is not on the website). */
export function parts(files, body = '') {
  if (SHIPS_WITH.exec(visible(body))?.[1].toLowerCase() === 'launcher') return new Set(['launcher']);
  const out = new Set();
  for (const f of files) for (const [re, part] of PARTS) if (re.test(f)) out.add(part);
  return out;
}
export const sides = (changed) => new Set([...changed].flatMap((p) => (p === 'shared' ? ['server', 'launcher'] : [p])));

// the fixed sentence; verb is the forum's word (Fixed, Done); `later` says what of the launcher is still to come when the server ships first: 'code' (the launcher itself) or 'shared' (pages the website has now)
export function text(side, verb, version, later) {
  if (side === 'launcher') return `✅ ${verb} in the launcher (${version}). It updates itself the next time you open it.`;
  if (later === 'code') return `✅ ${verb}. It comes with the next launcher version.`;
  if (later === 'shared') return `✅ ${verb}. It's on the website now, and in the launcher with its next version.`;
  return `✅ ${verb}, it's live now. Nothing to install.`;
}
// whether a message of the bot is that side's fixed sentence, whatever the version or what was still to come
export const told = (content, side, verb) =>
  side === 'server' ? [null, 'code', 'shared'].some((later) => content === text(side, verb, '', later)) : content.startsWith(`✅ ${verb} in the launcher (`);

// What GitHub shows of a body: fenced code and HTML comments are blanked (the lines stay), so an example or a draft there is never read. Whichever starts first wins, and `<!--` in inline code is text
const HIDDEN = /^ {0,3}(`{3,}|~{3,})[\s\S]*?(?:^ {0,3}\1[`~]*[ \t]*$|(?![\s\S]))|(`[^`\n]*`)|<!--[\s\S]*?(?:-->|(?![\s\S]))/gm;
const visible = (body) => body.replace(/\r/g, '').replace(HIDDEN, (found, fence, code) => code ?? found.replace(/[^\n]/g, ''));

const LINK = /https:\/\/discord\.com\/channels\/(\d+)\/(\d+)(?:\/(\d+))?/g;
const HEADER = /^Discord reply( \(stays open\))?: *<?https:\/\/discord\.com\/channels\/(\d+)\/(\d+)(?:\/(\d+))?\/?>? *$/i;
const MEANT = /^\W*discord repl(?:y|ies)\b.*(?::|discord(?:app)?\.com)/i; // a line that was meant as a header: reported when it is not one
const QUOTE = /^ {0,3}>/;

// a post link (guild/thread) and a link to its first message (guild/thread/thread) are one target
const link = (guild, channel, message) => ({ guild, channel, message: message === channel ? undefined : message });
const keyOf = (l) => `${l.channel}/${l.message ?? ''}`;

/**
 * The Discord links and prepared replies of an issue or pull request body. A reply is
 * `Discord reply: <link>` (or `Discord reply (stays open): <link>`), the text in the lines right under it, each starting with `>`, then an empty line.
 * Anything else that looks meant as one is a problem, and then nothing of the body is posted.
 */
export function parse(body) {
  const lines = visible(body).split('\n');
  const rest = [...lines]; // the lines that hold plain links: a link inside a reply's text is not one to answer
  const replies = [], problems = [];
  for (let i = 0; i < lines.length; i++) {
    const line = lines[i].trimEnd();
    if (!MEANT.test(line)) continue;
    let end = i + 1;
    while (end < lines.length && QUOTE.test(lines[end])) rest[end++] = '';
    const bad = (why) => problems.push(`line ${i + 1}: ${why}`);
    const head = HEADER.exec(line);
    const content = lines.slice(i + 1, end).map((l) => l.replace(/^ {0,3}> ?/, '')).join('\n').trim();
    const next = lines.slice(end).find((l) => l.trim());
    if (!head) bad('write it as "Discord reply: <link>" or "Discord reply (stays open): <link>", with a https://discord.com/channels/... link');
    else if (end === i + 1) bad('no text: the line right under it must start with ">"');
    else if (lines[end]?.trim()) bad('the text needs an empty line after it');
    else if (next && QUOTE.test(next)) bad('an empty line ends the text: write an empty line inside it as ">"');
    else if (!content) bad('the text is empty');
    else if (content.length > LIMIT) bad(`the text has ${content.length} characters, Discord allows ${LIMIT}`);
    else {
      const reply = { ...link(head[2], head[3], head[4]), text: content, open: !!head[1] };
      if (replies.some((r) => keyOf(r) === keyOf(reply))) bad('a second reply for the same link');
      else replies.push(reply);
    }
    i = end - 1;
  }
  const links = new Map();
  for (const [, g, c, m] of rest.join('\n').matchAll(LINK)) links.set(`${g}/${keyOf(link(g, c, m))}`, link(g, c, m));
  return { links: [...links.values()], replies, problems };
}

/** The rule of the code that pays the bug bounty, read from it, so the two can't drift: `ThreadLine` in server/Server/BugBounty.cs (.NET's \A and \z are ^ and $ here). */
export function bountyRule(source) {
  const found = /ThreadLine = new\(@"((?:[^"]|"")+)", RegexOptions\.ECMAScript\)/.exec(source);
  if (!found) throw new Error('ThreadLine not found in server/Server/BugBounty.cs: the check cannot tell which first lines the bounty pays');
  return new RegExp(found[1].replaceAll('""', '"').replace('\\A', '^').replaceAll('\\z', '$'));
}

// whether an issue with a link to a player's report would not be paid: its first line is not the one the paying code reads. A link on a line that says "idea" is no report.
export function missesBounty(body, rule) {
  if (rule.test(body.split('\n', 1)[0].replace(/\r+$/, ''))) return false;
  const lines = visible(body).split('\n').filter((l) => l.match(LINK));
  const plain = lines.filter((l) => !MEANT.test(l));
  return (plain.length ? plain : lines).some((l) => !/\bidea/i.test(l));
}

// no thread or issue id is logged: the log of a public repository is public
const scrub = (s) => s.replace(/\d{15,}/g, '<id>');

// ---- GitHub ----

// `labels`: only the check reads them, and a list inside a list is what GitHub's GraphQL limit counts
const issueFields = (labels) => `number state body createdAt author { login }${labels ? ' labels(first: 30) { nodes { name } }' : ''}`;
const prFields = (labels) => `number title body createdAt mergedAt baseRefName author { __typename login }
  files(first: 100) { nodes { path } pageInfo { hasNextPage } }
  closingIssuesReferences(first: 50) { nodes { ${issueFields(labels)} repository { nameWithOwner } } }`;

const version = (t) => t.match(/^server-(\d+)\.(\d+)\.(\d+)$/)?.slice(1).map(Number);
const byVersion = (a, b) => a[0] - b[0] || a[1] - b[1] || a[2] - b[2];
const chunks = (list, size) => Array.from({ length: Math.ceil(list.length / size) }, (_, i) => list.slice(i * size, (i + 1) * size));

function github(env, { labels = false } = {}) {
  const repo = env.GITHUB_REPOSITORY;
  const [owner, name] = repo.split('/');

  async function rest(path, body) {
    const res = await fetch(GITHUB + path, {
      method: body ? 'POST' : 'GET',
      headers: { Authorization: `Bearer ${env.GH_TOKEN}`, Accept: 'application/vnd.github+json', 'X-GitHub-Api-Version': '2022-11-28', 'User-Agent': 'discord-release-threads' },
      body: body && JSON.stringify(body),
    });
    if (!res.ok) throw new Error(`GitHub ${path.split('?')[0]}: ${res.status} ${(await res.text()).slice(0, 300)}`);
    return res.json();
  }

  // fields of the repository, one alias each: one request for many commits or pull requests
  async function query(fields) {
    const { data, errors } = await rest('/graphql', { query: `query($o:String!,$n:String!){repository(owner:$o,name:$n){${fields.join('\n')}}}`, variables: { o: owner, n: name } });
    const real = errors?.filter((e) => e.type !== 'NOT_FOUND');
    if (real?.length || !data?.repository) throw new Error(`GitHub GraphQL: ${JSON.stringify(errors).slice(0, 300)}`);
    return data.repository;
  }

  async function commitsOf(base, head) {
    const shas = [];
    for (let page = 1, total = 1; shas.length < total; page++) {
      const { commits, total_commits } = await rest(`/repos/${repo}/compare/${encodeURIComponent(base)}...${encodeURIComponent(head)}?per_page=100&page=${page}`);
      if (!commits.length) break;
      shas.push(...commits.map((c) => c.sha));
      total = total_commits;
    }
    return shas;
  }

  async function filesOf(pr) {
    if (!pr.files.pageInfo.hasNextPage) return pr.files.nodes.map((f) => f.path);
    const files = [];
    for (let page = 1; ; page++) {
      const batch = await rest(`/repos/${repo}/pulls/${pr.number}/files?per_page=100&page=${page}`);
      files.push(...batch.map((f) => f.filename));
      if (batch.length < 100) return files;
    }
  }

  // a pull request: what it changed, the issues it closes, and `sources`, the bodies whose links and replies count (only those a maintainer opened: anyone can edit their own body after the merge, and a Dependabot body quotes third parties)
  async function model(pr) {
    const trusted = maintainer(pr);
    const issues = pr.closingIssuesReferences.nodes.filter((i) => i.repository.nameWithOwner.toLowerCase() === repo.toLowerCase());
    const changed = parts(await filesOf(pr), trusted ? (pr.body ?? '') : '');
    const sources = [
      { ref: `PR #${pr.number}`, body: pr.body ?? '', opened: pr.createdAt, trusted },
      ...issues.map((i) => ({ ref: `#${i.number}`, body: i.body ?? '', opened: i.createdAt, trusted: maintainer(i) })),
    ];
    return { number: pr.number, title: pr.title, body: pr.body ?? '', trusted, bot: pr.author?.__typename === 'Bot', mergedAt: pr.mergedAt, base: pr.baseRefName, parts: changed, sides: sides(changed), issues, sources };
  }

  let main;
  const defaultBranch = async () => (main ??= (await rest(`/repos/${repo}`)).default_branch);
  const numbers = new Map(); // commit -> the numbers of its pull requests
  const models = new Map();

  // the pull requests merged into the default branch whose commits are between base and head
  async function prsIn(base, head) {
    const shas = await commitsOf(base, head);
    for (const batch of chunks(shas.filter((s) => !numbers.has(s)), 50)) {
      const found = await query(batch.map((s, i) => `c${i}: object(oid: "${s}") { ... on Commit { associatedPullRequests(first: 10) { nodes { number } } } }`));
      batch.forEach((s, i) => numbers.set(s, found[`c${i}`].associatedPullRequests.nodes.map((p) => p.number)));
    }
    const wanted = [...new Set(shas.flatMap((s) => numbers.get(s)))];
    for (const batch of chunks(wanted.filter((n) => !models.has(n)), 25)) {
      const found = await query(batch.map((n) => `p${n}: pullRequest(number: ${n}) { ${prFields(labels)} }`));
      for (const n of batch) models.set(n, await model(found[`p${n}`]));
    }
    const branch = await defaultBranch();
    return wanted.map((n) => models.get(n)).filter((pr) => pr.mergedAt && pr.base === branch);
  }

  return {
    defaultBranch,
    prsIn,
    // the server-X.Y.Z tags whose deploy run succeeded, highest first, with the time it did (`at`) and the time it was started (`start`, which a re-run of the run does not move): a tag whose deploy failed shipped nothing
    // (not the last run of this bot that worked: a failed or missed run is not caught up, start it by hand with that tag; an empty green deploy counts as deployed)
    async deployed() {
      const { workflow_runs } = await rest(`/repos/${repo}/actions/workflows/deploy.yml/runs?event=push&status=success&per_page=100`);
      const runs = new Map(workflow_runs.filter((r) => version(r.head_branch)).map((r) => [r.head_branch, { tag: r.head_branch, at: r.updated_at, start: r.created_at }]));
      return [...runs.values()].sort((a, b) => byVersion(version(b.tag), version(a.tag)));
    },
    // the stable releases, newest first (drafts and prereleases are not what a player had)
    async releases() {
      return (await rest(`/repos/${repo}/releases?per_page=100`)).filter((r) => !r.draft && !r.prerelease && /^v\d+\.\d+\.\d+$/.test(r.tag_name)).map((r) => ({ tag: r.tag_name, at: r.published_at, start: r.published_at }));
    },
    committedAt: async (ref) => (await rest(`/repos/${repo}/commits/${encodeURIComponent(ref)}`)).commit.committer.date,
    async issues(wanted) {
      if (!wanted.length) return [];
      const found = await query(wanted.map((n) => `i${n}: issueOrPullRequest(number: ${n}) { ... on Issue { ${issueFields(labels)} } }`));
      return wanted.map((n) => found[`i${n}`]).filter((i) => i?.number);
    },
  };
}

// ---- Discord ----

class DiscordError extends Error {
  constructor(method, path, status, answer) {
    super(`Discord ${method} ${scrub(path.split('?')[0])}: ${status}${answer?.code ? ` code ${answer.code}` : ''}${answer?.message ? ` ${scrub(String(answer.message))}` : ''}`);
    this.status = status;
  }
}
const gone = (e) => e instanceof DiscordError && e.status === 404;

function discordApi(env) {
  return async function discord(method, path, body) {
    for (let attempt = 0; ; attempt++) {
      let res;
      try {
        res = await fetch(DISCORD + path, {
          method,
          headers: { Authorization: `Bot ${env.DISCORD_BOT_TOKEN}`, 'Content-Type': 'application/json', 'User-Agent': `DiscordBot (https://github.com/${env.GITHUB_REPOSITORY}, 1)` },
          body: body && JSON.stringify(body),
          signal: AbortSignal.timeout(30_000),
        });
      } catch (e) {
        throw new Error(`Discord ${method} ${scrub(path.split('?')[0])}: no answer (${e.name})`);
      }
      if (res.ok) return res.status === 204 ? null : res.json();
      const answer = await res.json().catch(() => null);
      if (res.status === 429 && attempt < 5 && (answer?.retry_after ?? 1) <= 60) {
        await sleep(Math.ceil((answer?.retry_after ?? 1) * 1000));
        continue;
      }
      throw new DiscordError(method, path, res.status, answer);
    }
  };
}

const snowflake = (iso) => String((BigInt(Date.parse(iso)) - 1420070400000n) << 22n);
const earliest = (a, b) => (!a || b < a ? b : a);

// ---- which links and replies the range holds ----

/**
 * When all of a merged change was out for the first time: for each of its sides the first release or deploy that holds it, the latest of them. The bot posts a prepared reply only then,
 * so an earlier message of the bot account (an answer a maintainer sent by hand) is not that reply. Held by: started after the merge and after `lacks[side]`, the time of one known not to hold
 * the change (`base`, on this run's side, for a pull request of the range). Elsewhere the merge alone decides: a release published after it from an earlier commit counts too, which is early and
 * so errs towards not posting. The merge where this cannot be told: a side not out yet, or a list that does not reach back that far (GitHub gives the last 100), where an earlier one may be missing.
 * One that left the list after the bot answered (a release withdrawn, a deploy whose re-run failed) lets the next one count, and an edited text then goes out a second time.
 */
function firstOut(pr, shipped, lacks) {
  let out = pr.mergedAt;
  for (const side of pr.sides) {
    const list = shipped[side];
    const after = lacks[side] > pr.mergedAt ? lacks[side] : pr.mergedAt;
    const first = list.reduce((min, s) => (s.start > after ? earliest(min, s.start) : min), null);
    if (!first || !list.some((s) => s.start <= after)) return pr.mergedAt;
    if (first > out) out = first;
  }
  return out;
}

/**
 * Every Discord target (a channel, or a message in it) of the pull requests of the range. `current`: a pull request of this run's side, in this run's range, holds it.
 * `older` are pull requests from before the range: their replies are still posted when they had to wait. They can only have when this run's change of that target was already merged
 * at the last deploy or release before this one (`shippedBefore`); otherwise nothing was open for it then, and the old text is settled (posted, answered by hand, or covered by a fixed sentence).
 * `shipped`: side -> its releases or deploys, and `baseAt`: when the one the range starts at was started, both for `firstOut`.
 * A target has one reply. Two different texts in the range hold the target back (`conflict`); older ones give way to the range's, else to the newest.
 */
function collect(current, older, kind, guild, shippedBefore, shipped, baseAt) {
  const targets = new Map(), malformed = new Map(), foreign = new Set();
  const now = new Set(current.map((pr) => pr.number));
  for (const pr of [...current, ...older]) {
    const isCurrent = now.has(pr.number) && pr.sides.has(kind);
    for (const source of pr.sources) {
      if (!source.trusted) continue;
      const { links, replies, problems } = parse(source.body);
      const all = new Map([...links, ...(problems.length ? [] : replies)].map((l) => [`${l.guild}/${keyOf(l)}`, l]));
      if (problems.length && isCurrent) malformed.set(source.ref, `reply block malformed: ${problems.join('; ')}`);
      let index = 0;
      for (const l of all.values()) {
        const label = all.size > 1 ? `${source.ref} link ${++index}` : source.ref;
        if (l.guild !== guild) {
          if (isCurrent) foreign.add(label);
          continue;
        }
        let t = targets.get(keyOf(l));
        if (!t) targets.set(keyOf(l), (t = { channel: l.channel, message: l.message, refs: new Set(), current: false, since: null, replies: new Map(), broken: null }));
        t.refs.add(label);
        if (isCurrent) {
          t.current = true;
          t.since = earliest(t.since, pr.mergedAt);
          if (problems.length) t.broken = `the reply block of ${source.ref}`;
        }
      }
      if (problems.length) continue;
      const out = firstOut(pr, shipped, now.has(pr.number) ? { [kind]: baseAt } : {});
      for (const reply of replies) {
        if (reply.guild !== guild) continue;
        const t = targets.get(keyOf(reply));
        const r = t.replies.get(reply.text) ?? { text: reply.text, open: false, current: false, inRange: false, since: null, out: null, opened: null, refs: new Set() };
        r.refs.add(source.ref);
        r.open ||= reply.open;
        r.inRange ||= now.has(pr.number);
        r.opened = earliest(r.opened, source.opened);
        // `since` and `out`: the merge of the change that ships now, where there is one, and when it was first out
        if (isCurrent && !r.current) [r.current, r.since, r.out] = [true, pr.mergedAt, out];
        else if (isCurrent === r.current) [r.since, r.out] = [earliest(r.since, pr.mergedAt), earliest(r.out, out)];
        t.replies.set(reply.text, r);
      }
    }
  }
  for (const t of targets.values()) {
    const all = [...t.replies.values()].sort((a, b) => (a.since < b.since ? 1 : -1));
    const here = all.filter((r) => r.inRange);
    t.older = all[0]; // a forum post waits as a whole: whether it did is decided for the post, not for this link
    t.reply = here[0] ?? (t.current && Date.parse(t.since) < shippedBefore ? all[0] : undefined);
    if (here.length > 1 && t.current) {
      t.conflict = true;
      t.broken ??= 'different prepared replies for one link';
    }
  }
  return { targets, malformed, foreign };
}

// what is merged but not out yet: side -> (channel or target -> whether the launcher's own code is among it)
function waiting(prs, side) {
  const out = new Map();
  for (const pr of prs) {
    if (!pr.sides.has(side)) continue;
    for (const source of pr.sources) {
      if (!source.trusted) continue;
      const { links, replies } = parse(source.body);
      for (const l of [...links, ...replies])
        for (const key of [l.channel, keyOf(l)]) out.set(key, out.get(key) || pr.parts.has('launcher'));
    }
  }
  return out;
}

// whether a pull request of the range holds a reply for the target
const inRange = (t) => [...t.replies.values()].some((r) => r.inRange);

// the issues (or else the pull requests) of the targets, for the summary
function names(targets) {
  const refs = [...new Set(targets.flatMap((t) => [...t.refs]))];
  const issues = refs.filter((r) => r.startsWith('#'));
  return (issues.length ? issues : refs).join(', ');
}

// ---- answering ----

async function answer(env, kind, tag, targets, open, items) {
  const discord = discordApi(env);
  const me = (await discord('GET', '/users/@me')).id;
  // renamed or missing forums would turn every post into an ordinary channel: nothing tagged, and a green run
  const forums = (await discord('GET', `/guilds/${env.DISCORD_GUILD_ID}/channels`)).filter((c) => FORUM_TYPES.includes(c.type)).map((c) => forumKey(c.name));
  const missing = Object.keys(FORUMS).filter((key) => !forums.includes(key));
  if (missing.length) return items.push({ refs: 'every link', state: 'failed', why: `no ${missing.join(' and no ')} forum on the server: nothing answered` });
  const item = (of, state, why, warn) => items.push({ refs: names(of), state, why, warn });
  const failure = (of, e, said = false) =>
    gone(e) ? item(of, 'skipped', 'the post, channel or message was deleted', true) : item(of, 'failed', `${said ? 'answered, but then: ' : ''}${scrub(e.message)}`);
  const waits = (key) => ['server', 'launcher'].filter((side) => open[side].has(key));
  const waitsText = (w) => `waits for the ${w.join(' and ')} side`;

  // the bot's own messages after `after`, page by page: whatever it posted for this release is newer than the merge it belongs to
  async function mine(channel, after) {
    const out = [];
    for (let page = 0, cursor = after; page < 50; page++) {
      const batch = await discord('GET', `/channels/${channel}/messages?after=${cursor}&limit=100`);
      out.push(...batch.filter((m) => m.author.id === me));
      if (batch.length < 100) return out;
      cursor = batch.reduce((max, m) => (BigInt(m.id) > BigInt(max) ? m.id : max), cursor);
    }
    throw new Error('too many newer messages to tell whether the reply was posted: not posted');
  }
  // 'same': that message is there; 'changed': another reply to the same message, posted since the change was first out
  async function posted(channel, send) {
    const said = await mine(channel, send.after);
    if (said.some(send.match)) return 'same';
    return send.other && said.some(send.other) ? 'changed' : null;
  }

  // one message. The nonce makes Discord hand back the first one when the same is sent twice within minutes (two runs at once, a re-run); a request that failed after Discord took it is found by reading the channel
  async function post(channel, send) {
    const nonce = createHash('sha256').update(`${channel}\n${send.ref ?? ''}\n${send.content}`).digest('base64url').slice(0, 25);
    try {
      await discord('POST', `/channels/${channel}/messages`, {
        content: send.content,
        nonce,
        enforce_nonce: true,
        flags: SUPPRESS_EMBEDS,
        // nobody the text names is notified, only the author of the message replied to
        allowed_mentions: send.ref ? { parse: [], replied_user: true } : { parse: [] },
        message_reference: send.ref ? { message_id: send.ref } : undefined,
      });
    } catch (e) {
      if ((await posted(channel, send).catch(() => null)) !== 'same') throw e;
    }
  }

  // posts what is not there yet, then sets the tag (`applied_tags`) when nothing failed. An archived post that gets no tag is archived again, unless the reply just posted waits for the player (`stays`); a locked one stays locked
  async function deliver(channel, sends, applied_tags) {
    let unarchived = false, resolved = false;
    const unarchive = async () => {
      if (!channel.thread_metadata?.archived || unarchived) return;
      await discord('PATCH', `/channels/${channel.id}`, { archived: false });
      unarchived = true;
    };
    try {
      for (const send of sends) {
        try {
          const found = await posted(channel.id, send);
          if (found) {
            send.changed = found === 'changed';
            continue;
          }
          await unarchive();
          await post(channel.id, send);
          send.posted = true;
        } catch (e) {
          send.error = e;
        }
      }
      if (applied_tags && sends.every((s) => !s.error || gone(s.error))) {
        await unarchive();
        await discord('PATCH', `/channels/${channel.id}`, { applied_tags, archived: true }); // not locked: a reply from the reporter unarchives it
        resolved = true;
      }
    } finally {
      if (unarchived && !resolved && !sends.some((s) => s.stays && s.posted)) await discord('PATCH', `/channels/${channel.id}`, { archived: true });
    }
    return resolved;
  }

  // the send of a prepared reply, or null when the message it answers is gone. A forum post's own link answers its first message; with that one deleted, the text is posted in the post and notifies nobody
  async function replyTo(channel, isPost, target, reply) {
    const id = target.message ?? channel.id;
    let ref = id;
    try {
      await discord('GET', `/channels/${channel.id}/messages/${id}`);
    } catch (e) {
      if (!gone(e)) throw e;
      if (!isPost || id !== channel.id) return null;
      ref = null;
    }
    // the same text, as a reply or sent by hand as a plain message, is looked for since its issue or pull request was opened (a second change of the same issue says nothing again); a different one since the change was first out (an edited text is not sent as a second message; before that the bot cannot have posted it)
    const opened = snowflake(reply.opened), out = BigInt(snowflake(reply.out));
    // with the message deleted, a reply that answered it before or one that answers none; never a reply to another message of the post
    const answers = (m) => (ref ? m.message_reference?.message_id === ref : !m.message_reference || m.message_reference.message_id === id);
    return {
      content: reply.text,
      ref,
      after: String(BigInt(ref ?? 0) > BigInt(opened) ? ref : opened),
      match: (m) => (answers(m) || !m.message_reference) && m.content === reply.text,
      other: (m) => answers(m) && BigInt(m.id) > out,
      note: ref ? undefined : 'the first message is deleted: nobody is notified',
      target,
    };
  }

  async function answerPost(thread, forum, key, all) {
    const { tag: done, verb } = FORUMS[key];
    const target = forum.available_tags.find((t) => t.name === done);
    if (!target) throw new Error(`the forum ${key} has no tag "${done}"`);
    const tagged = (thread.applied_tags ?? []).includes(target.id);
    const current = all.filter((t) => t.current);
    const broken = all.find((t) => t.broken);
    if (broken) return item(current, 'skipped', `held back by ${broken.broken}`);
    const wait = waits(thread.id);
    const since = current.reduce((min, t) => earliest(min, t.since), null);
    const waited = Date.parse(since) < open.shippedBefore;
    const replies = all.map((t) => ({ target: t, reply: t.reply ?? (waited ? t.older : undefined) })).filter((r) => r.reply);
    for (const { reply } of replies) reply.handled = true;

    let sends = [];
    for (const { target: t, reply } of replies) {
      const send = await replyTo(thread, true, t, reply);
      if (send) sends.push({ ...send, stays: reply.open });
      else item([t], 'skipped', 'the message was deleted', true);
    }
    // The fixed sentence, unless this release's change has a prepared reply, or an older one of the post was never said (it waited for this side)
    let fixed = !replies.some((r) => r.reply.current);
    for (const send of sends) if (fixed && !(await posted(thread.id, send))) fixed = false;
    if (fixed) {
      if (tagged) return item(current, 'skipped', `already ${done}`);
      // what is still to come is said of this tag's changes only, not of one merged after it
      const later = open.later.has(thread.id) ? (open.later.get(thread.id) ? 'code' : 'shared') : null;
      const content = text(kind, verb, tag, later);
      const from = BigInt(snowflake(since));
      // the server side's sentence again only when a launcher release came in between: until then the post already holds it
      sends = [{
        content,
        ref: null,
        after: snowflake(earliest(open.releasedAt, since)),
        match: (m) => (kind === 'server' && m.content === content) || (BigInt(m.id) > from && told(m.content, kind, verb)),
        target: null,
      }];
    } else if (wait.length) {
      for (const { target: t } of replies) item([t], 'skipped', `the prepared reply ${waitsText(wait)}`);
      return;
    }

    const stays = sends.some((s) => s.stays);
    const status = forum.available_tags.filter((t) => STATUS[key].includes(t.name)).map((t) => t.id);
    // nothing said (the message was deleted), a side still to come or a player still to confirm: no tag
    const applied_tags = sends.length && !tagged && !wait.length && !stays ? [...(thread.applied_tags ?? []).filter((t) => !status.includes(t)), target.id] : null;
    let resolved;
    try {
      resolved = await deliver(thread, sends, applied_tags);
    } catch (e) {
      return failure(current, e, sends.some((s) => s.posted));
    }
    for (const s of sends) {
      const of = s.target ? [s.target] : current;
      const note = s.changed ? CHANGED : s.posted ? s.note : undefined;
      if (s.error) failure(of, s.error);
      else if (resolved) item(of, 'resolved', note, !!note);
      else if (tagged) item(of, s.posted ? 'answered' : 'skipped', note ?? (s.posted ? `already ${done}` : 'already answered'), !!note);
      else item(of, 'left open', note ?? (wait.length ? waitsText(wait) : stays ? 'stays open until the player confirms' : 'another reply of this post failed'), !!note);
    }
  }

  // a message in any other channel or thread: only a prepared reply is posted there, and no tag is set
  async function answerMessage(channel, isPost, t) {
    if (t.reply) t.reply.handled = true;
    if (t.broken) return item([t], 'skipped', `held back by ${t.broken}`);
    if (!t.reply) return item([t], 'skipped', 'no prepared reply: only that is posted outside bug-reports and ideas');
    // also a thread outside a forum: the message it was started from is in the channel above, where nothing is posted that no link named
    if (!t.message && !isPost) return item([t], 'skipped', 'the link names no message: use the message\'s own link');
    const wait = waits(keyOf(t));
    if (wait.length) return item([t], 'skipped', `the prepared reply ${waitsText(wait)}`);
    const send = await replyTo(channel, isPost, t, t.reply);
    if (!send) return item([t], 'skipped', 'the message was deleted', true);
    send.stays = t.reply.open;
    await deliver(channel, [send]);
    const note = send.changed ? CHANGED : send.posted ? send.note : undefined;
    if (send.error) failure([t], send.error);
    else item([t], send.posted ? 'answered' : 'skipped', note ?? (send.posted ? undefined : 'already answered'), !!note);
  }

  const channels = new Map();
  for (const t of targets.values()) channels.set(t.channel, [...(channels.get(t.channel) ?? []), t]);
  for (const [id, all] of channels) {
    const current = all.filter((t) => t.current);
    if (!current.length && !all.some(inRange)) continue; // a link of the other side only: its own run tells it
    try {
      const channel = await discord('GET', `/channels/${id}`);
      if (channel.guild_id !== env.DISCORD_GUILD_ID) {
        item(current.length ? current : all, 'skipped', 'not a channel of this server');
        continue;
      }
      const isThread = THREADS.includes(channel.type);
      const parent = isThread ? await discord('GET', `/channels/${channel.parent_id}`) : null;
      const isPost = FORUM_TYPES.includes(parent?.type);
      const key = isPost && forumKey(parent.name);
      if (key && current.length) await answerPost(channel, parent, key, all);
      else if (!key)
        for (const t of current) {
          try {
            await answerMessage(channel, isPost, t);
          } catch (e) {
            failure([t], e);
          }
        }
      await unposted(channel, isPost, all);
    } catch (e) {
      failure(current.length ? current : all, e);
    }
  }

  // a reply this run read and does not post, that nobody got and that waits for nothing: named, so that it is not lost without a word
  async function unposted(channel, isPost, all) {
    if (all.some((t) => t.broken)) return; // reported as held back
    for (const t of all) {
      if (waits(isPost ? t.channel : keyOf(t)).length) continue;
      for (const reply of t.replies.values()) {
        if (reply.handled) continue;
        // posted: the same text, or any reply to that message since its change was first out
        const out = BigInt(snowflake(reply.out));
        const said = await mine(channel.id, snowflake(reply.opened));
        if (said.some((m) => m.content === reply.text || (m.message_reference?.message_id === (t.message ?? t.channel) && BigInt(m.id) > out))) continue;
        items.push({ refs: [...reply.refs].join(', '), state: 'skipped', why: 'a prepared reply was never posted and no longer counts as waiting: send it by hand if it is still due', warn: true });
      }
    }
  }
}

function summary(items, tag, log) {
  const count = (state) => items.filter((i) => i.state === state).length;
  log(`Summary of ${tag}: ${['answered', 'resolved', 'left open', 'skipped', 'failed'].map((s) => `${count(s)} ${s}`).join(', ')}`);
  for (const { refs, state, why, warn } of items) log(`${state === 'failed' ? '::error::' : warn ? '::warning::' : ''}${state}: ${refs}${why ? ` (${why})` : ''}`);
}

async function release(env, log) {
  const { DISCORD_BOT_TOKEN: token, DISCORD_GUILD_ID: guild, TAG: tag = '', FROM: from } = env;
  if (!token || !guild) return log('::notice::No DISCORD_BOT_TOKEN or DISCORD_GUILD_ID: nothing answered');
  if (!/^(v\d+\.\d+\.\d+(-[0-9A-Za-z.]+)?|server-\d+\.\d+\.\d+)$/.test(tag)) throw new Error('TAG is not vMAJOR.MINOR.PATCH[-suffix] or server-MAJOR.MINOR.PATCH');
  const kind = tag.startsWith('server-') ? 'server' : 'launcher'; // the side this run ships
  const other = kind === 'server' ? 'launcher' : 'server';
  if (tag.includes('-') && kind === 'launcher') return log('::notice::A prerelease: nothing answered'); // the launcher updates itself from stable releases only

  const gh = github(env);
  const shipped = { server: () => gh.deployed(), launcher: () => gh.releases() };
  const ownShipped = await shipped[kind]();
  let base = from;
  if (!base) {
    const tags = ownShipped.map((s) => s.tag);
    if (kind === 'server') base = tags.find((t) => byVersion(version(t), version(tag)) < 0);
    else {
      if (!tags.includes(tag)) throw new Error(`no published release ${tag}`);
      base = tags[tags.indexOf(tag) + 1];
    }
    if (!base) return log(`::notice::No earlier ${kind === 'server' ? 'deploy' : 'release'}: nothing to compare`);
  }
  const current = await gh.prsIn(base, tag);
  const otherShipped = await shipped[other]();
  // A reply can have waited since before the range, also more than once: read back to what the other side had shipped a while before `base` was made
  const cut = Date.parse(await gh.committedAt(base)) - LOOK_BACK;
  const before = otherShipped.find((s) => Date.parse(s.at) < cut) ?? otherShipped.at(-1);
  const older = before ? await gh.prsIn(before.tag, base) : [];
  // what is merged but not out yet on each side: after this tag on this side, after the last release or deploy on the other
  const main = await gh.defaultBranch();
  const afterTag = await gh.prsIn(tag, main);
  const otherOpen = otherShipped[0] ? await gh.prsIn(otherShipped[0].tag, main) : [];
  const open = {
    [kind]: waiting(afterTag, kind),
    [other]: waiting(otherOpen, other),
    // for a deploy: the launcher changes of this tag that are not released, and the time of the last release
    later: kind === 'server' ? waiting(otherOpen.filter((pr) => !afterTag.includes(pr)), 'launcher') : new Map(),
    releasedAt: kind === 'server' ? otherShipped[0]?.at : undefined,
  };
  log(`${base}...${tag}: ${current.length} merged pull request(s)`);

  const shippedAt = Date.parse(ownShipped.find((s) => s.tag === tag)?.at ?? new Date().toISOString());
  open.shippedBefore = Math.max(...[...ownShipped, ...otherShipped].map((s) => Date.parse(s.at)).filter((at) => at < shippedAt));
  const baseAt = ownShipped.find((s) => s.tag === base)?.start;
  const { targets, malformed, foreign } = collect(current, older, kind, guild, open.shippedBefore, { [kind]: ownShipped, [other]: otherShipped }, baseAt);
  const items = [];
  // said, so that a renamed account cannot silence the bot unnoticed
  const ignored = current.flatMap((pr) => pr.sources).filter((s) => !s.trusted && Object.values(parse(s.body)).some((found) => found.length));
  for (const ref of new Set(ignored.map((s) => s.ref))) items.push({ refs: ref, state: 'skipped', why: 'not opened by a maintainer: its links and replies are ignored', warn: true });
  for (const [ref, why] of malformed) items.push({ refs: ref, state: 'failed', why });
  for (const t of targets.values()) if (t.conflict) items.push({ refs: names([t]), state: 'failed', why: 'different prepared replies for one link: none is posted' });
  for (const ref of foreign) items.push({ refs: ref, state: 'skipped', why: 'a link to another server is refused' });
  if ([...targets.values()].some((t) => t.current || inRange(t))) await answer(env, kind, tag, targets, open, items);
  if (!items.length) return log(`No Discord link of a ${kind} change in the range: nothing to do`);
  summary(items, tag, log);
  return items.some((i) => i.state === 'failed') ? 1 : 0;
}

// ---- the check before a release ----

async function check(range, env, log) {
  const gh = github(env, { labels: true });
  const main = await gh.defaultBranch();
  let base, head = main;
  if (range === 'server') base = (await gh.deployed())[0]?.tag;
  else if (range === 'launcher') base = (await gh.releases())[0]?.tag;
  else [, base, head] = /^([^.\s].*?)\.\.([^.\s].*)$/.exec(range ?? '') ?? [];
  if (!base || !head) throw new Error('usage: check launcher|server|<from>..<to>');
  const rule = bountyRule(readFileSync(new URL('../../server/Server/BugBounty.cs', import.meta.url), 'utf8'));
  const guild = env.DISCORD_GUILD_ID;

  const prs = (await gh.prsIn(base, head)).filter((pr) => pr.sides.size).sort((a, b) => a.number - b.number);
  const parsed = new Map(); // body's name -> what it holds
  for (const pr of prs) for (const s of pr.sources) if (!parsed.has(s.ref)) parsed.set(s.ref, parse(s.body));
  const trusted = prs.flatMap((pr) => pr.sources.filter((s) => s.trusted));
  const replied = new Set(trusted.flatMap((s) => (parsed.get(s.ref).problems.length ? [] : parsed.get(s.ref).replies.map(keyOf))));
  const mentions = new Map(prs.map((pr) => [pr, [...new Set([...visible(pr.body).matchAll(/\b(?:part of|refs?)\s+#(\d+)/gi)].map((m) => Number(m[1])))].filter((n) => !pr.issues.some((i) => i.number === n))]));
  const mentioned = new Map((await gh.issues([...new Set([...mentions.values()].flat())])).map((i) => [i.number, i]));

  const texts = new Map(); // target -> text -> the bodies that hold it
  for (const s of new Map(trusted.map((s) => [s.ref, s])).values()) {
    const { replies, problems } = parsed.get(s.ref);
    if (problems.length) continue;
    for (const r of replies) {
      const of = texts.get(keyOf(r)) ?? new Map();
      texts.set(keyOf(r), of.set(r.text, [...(of.get(r.text) ?? []), s.ref]));
    }
  }
  const differing = new Map([...texts].filter(([, of]) => of.size > 1).map(([key, of]) => [key, [...of.values()].flat()]));

  const counts = { replies: 0, missing: 0, malformed: 0, unnamed: 0, open: 0, bounty: 0 };
  const seen = new Set(); // what an earlier pull request already reported
  const blocks = [];
  for (const pr of prs) {
    const notes = [];
    const once = (key) => !seen.has(key) && seen.add(key);
    const partOf = mentions.get(pr).map((n) => mentioned.get(n)).filter(Boolean);
    if (!pr.issues.length && !pr.bot) {
      counts.unnamed++;
      notes.push(`closes no issue${partOf.length ? `; it says "part of" ${partOf.map((i) => `#${i.number}`).join(', ')}, and no link of that issue is read for it` : ''}`);
    }
    for (const issue of [...pr.issues, ...partOf]) {
      if (issue.state === 'OPEN' && once(`open ${issue.number}`)) {
        counts.open++;
        notes.push(`#${issue.number} is still open`);
      }
      const noBounty = issue.labels.nodes.some((l) => l.name.toLowerCase() === 'no-bounty');
      if (!noBounty && maintainer(issue) && missesBounty(issue.body ?? '', rule) && once(`bounty ${issue.number}`)) {
        counts.bounty++;
        notes.push(`#${issue.number}: its first line would miss the bug bounty (if its Discord link is a player's bug report)`);
      }
    }
    const says = SHIPS_WITH.exec(visible(pr.body))?.[1];
    if (says !== undefined && !pr.trusted) notes.push(`its "Ships with:" line is ignored: the pull request was not opened by a maintainer`);
    else if (says !== undefined && says.toLowerCase() !== 'launcher') notes.push(`its "Ships with:" line is not understood: only "Ships with: launcher" counts`);
    for (const source of pr.sources) {
      if (!once(`body ${source.ref}`)) continue;
      const { links, replies, problems } = parsed.get(source.ref);
      if (!source.trusted) {
        if (links.length || replies.length || problems.length) notes.push(`${source.ref} was not opened by a maintainer: its links and replies are ignored`);
        continue;
      }
      if (problems.length) counts.malformed++;
      for (const why of problems) notes.push(`malformed reply block in ${source.ref}, ${why}: nothing of ${source.ref} is posted`);
      for (const l of links) {
        const url = `https://discord.com/channels/${l.guild}/${l.channel}${l.message ? `/${l.message}` : ''}`;
        if (guild && l.guild !== guild) notes.push(`${source.ref} links another server, which is refused: ${url}`);
        else if (!replied.has(keyOf(l)) && !problems.length && once(`link ${keyOf(l)}`)) {
          counts.missing++;
          notes.push(`no prepared reply in ${source.ref} for ${url}`);
        }
      }
      if (problems.length) continue;
      for (const r of replies) {
        counts.replies++;
        const url = `https://discord.com/channels/${r.guild}/${r.channel}${r.message ? `/${r.message}` : ''}`;
        const bodies = differing.get(keyOf(r));
        if (bodies && once(`differing ${keyOf(r)}`)) notes.push(`different prepared replies for one link, in ${bodies.join(' and ')}: none is posted, ${url}`);
        notes.push(`prepared reply in ${source.ref}${r.open ? ' (stays open)' : ''}, ${r.text.length} characters, for ${url}\n${r.text.replace(/^/gm, '      | ')}`);
        // without Discord, a forum post and a thread elsewhere look the same
        if (!r.message) notes.push(`that link names no message: it is answered only if it is a forum post; a thread anywhere else is refused, so link the message itself`);
        if (guild && r.guild !== guild) notes.push(`${source.ref} replies to another server, which is refused`);
      }
    }
    if (notes.length) blocks.push(`PR #${pr.number} [${[...pr.sides].sort().join(', ')}] ${pr.title}\n${notes.map((n) => `  - ${n}`).join('\n')}`);
  }

  log(`Check of ${base}..${head}: ${prs.length} shipped change(s), ${blocks.length} with something to look at. Nothing was posted or changed.`);
  for (const block of blocks) log(`\n${block}`);
  log(`\n${counts.replies} prepared reply(ies), ${counts.missing} link(s) without one, ${counts.malformed} body(ies) with a malformed block, ${counts.unnamed} change(s) closing no issue, ${counts.open} issue(s) still open, ${counts.bounty} first line(s) that miss the bounty.`);
  if (counts.unnamed) log('To answer for a change that closes no issue, write the link and its reply block into that pull request\'s own description: the bot reads it when it runs, also after the merge (a maintainer\'s pull request only).');
  if (counts.bounty) log('The bounty reads the first line only: "Discord report: <link>". Fix it before the issue is closed; for a closed one, pay with `admin bounty pay` (docs/server.md#bug-bounty).');
  return 0;
}

/** `[]`: answer for the release in the environment; `['check', range]`: the check. Returns the exit code. */
export async function main(args, env, log = console.log) {
  try {
    if (args[0] !== 'check') return (await release(env, log)) ?? 0;
    const gh = (...a) => execFileSync('gh', a, { encoding: 'utf8' }).trim();
    return await check(args[1], { ...env, GH_TOKEN: env.GH_TOKEN || gh('auth', 'token'), GITHUB_REPOSITORY: env.GITHUB_REPOSITORY || gh('repo', 'view', '--json', 'nameWithOwner', '-q', '.nameWithOwner') }, log);
  } catch (e) {
    log(`::error::${scrub(e.message)}`);
    return 1;
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) process.exitCode = await main(process.argv.slice(2), process.env);
