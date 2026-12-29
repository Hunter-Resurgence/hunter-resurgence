// node --test .github/scripts: the release answers on Discord and the check before a release, against a GitHub and a Discord that are only objects here. Nothing is sent anywhere.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { test } from 'node:test';
import { bountyRule, forumKey, main, missesBounty, parse, parts, sides, text, told } from './discord-release-threads.mjs';

// made-up ids
const MAINTAINER = 'yinyin99';
const GUILD = '900000000000000001', OTHER_GUILD = '900000000000000002', BOT = '900000000000000003', PLAYER = '900000000000000004', AUTHOR = '900000000000000005';
const BUGS = '1400000000000000001', IDEAS = '1400000000000000002', HELP = '1400000000000000003';
const post = (n) => String(1500000000000000000n + BigInt(n));
const link = (channel, message, guild = GUILD) => `https://discord.com/channels/${guild}/${channel}${message ? `/${message}` : ''}`;
const reply = (url, textOfReply, open = false) => `Discord reply${open ? ' (stays open)' : ''}: ${url}\n${textOfReply.replace(/^/gm, '> ')}\n`;

const RULE = bountyRule(readFileSync(new URL('../../server/Server/BugBounty.cs', import.meta.url), 'utf8'));
const LIVE = "✅ Fixed, it's live now. Nothing to install.";
const NEXT = '✅ Fixed. It comes with the next launcher version.';
const WEB = "✅ Fixed. It's on the website now, and in the launcher with its next version.";
const inLauncher = (v, verb = 'Fixed') => `✅ ${verb} in the launcher (${v}). It updates itself the next time you open it.`;
const SERVER = 'server/Server/A.cs', LAUNCHER = 'src/Launcher/A.cs', NATIVE = 'native/hr_core/src/a.rs', UI = 'src/Ui/A.razor';

// ---- the two services ----

function world(t) {
  const w = {
    commits: [], tags: {}, releases: [], deploys: [], prs: new Map(), issues: new Map(),
    channels: new Map(), messages: new Map(), calls: [], queries: [], fail: () => undefined, sequence: 0,
    at: new Map(), minutes: 0,
  };
  const tick = () => new Date(Date.UTC(2026, 5, 1) + ++w.minutes * 60000).toISOString();
  w.stamp = () => Date.UTC(2026, 5, 1) + w.minutes * 60000; // when the bot's messages are posted
  const forum = (id, name, tags) => w.channels.set(id, { id, type: 15, guild_id: GUILD, name, available_tags: tags.map((n) => ({ id: `tag-${n}`, name: n })) });
  forum(BUGS, '🐞-bug-reports', ['Open', 'In progress', 'Resolved', "Won't fix"]);
  forum(IDEAS, '💡-ideas', ['Idea', 'Planned', 'Done', 'Not planned']);
  w.thread = (n, parent = BUGS, extra = {}) => {
    const id = post(n);
    w.channels.set(id, { id, type: 11, guild_id: GUILD, parent_id: parent, owner_id: AUTHOR, applied_tags: [], thread_metadata: { archived: false, locked: false }, ...extra });
    w.messages.set(id, [{ id, author: { id: AUTHOR }, content: 'my report' }]);
    return id;
  };
  w.textChannel = (n, messages = []) => {
    const id = post(n);
    w.channels.set(id, { id, type: 0, guild_id: GUILD });
    w.messages.set(id, messages.map((m) => ({ id: post(m), author: { id: PLAYER }, content: 'me too' })));
    return id;
  };
  w.said = (channel) => (w.messages.get(channel) ?? []).filter((m) => m.author.id === BOT);
  w.texts = (channel) => w.said(channel).map((m) => m.content);
  w.tagsOf = (channel) => w.channels.get(channel).applied_tags;
  w.meta = (channel) => w.channels.get(channel).thread_metadata;

  w.issue = (number, body, extra = {}) => w.issues.set(number, { number, state: 'CLOSED', body, author: { login: MAINTAINER }, createdAt: w.issues.get(number)?.createdAt ?? tick(), labels: { nodes: [] }, repository: { nameWithOwner: 'o/r' }, ...extra });
  // one merged pull request, one commit on main
  w.pr = (number, files, { body = '', closes = [], by = MAINTAINER, bot = false, title = `change ${number}` } = {}) => {
    const sha = number.toString(16).padStart(40, '0');
    w.commits.push({ sha, number });
    const createdAt = tick(), mergedAt = tick();
    w.prs.set(number, { number, title, body, author: { __typename: bot ? 'Bot' : 'User', login: by }, createdAt, mergedAt, baseRefName: 'main', files: { nodes: files.map((path) => ({ path })), pageInfo: { hasNextPage: false } }, closes });
  };
  // `count`: how many commits the tag holds, all of main unless given
  const ship = (list) => (tag, count = w.commits.length) => ((w.tags[tag] = count), w.at.set(tag, tick()), list.unshift(tag));
  w.release = ship(w.releases);
  w.deploy = ship(w.deploys);
  w.release('v1.0.0');
  w.deploy('server-1.0.0');

  const github = (path, body) => {
    if (path === '/graphql') {
      w.queries.push(body.query);
      const found = {};
      for (const [, i, sha] of body.query.matchAll(/c(\d+): object\(oid: "(\w+)"\)/g))
        found[`c${i}`] = { associatedPullRequests: { nodes: [{ number: w.commits.find((c) => c.sha === sha).number }] } };
      for (const [, n] of body.query.matchAll(/p(\d+): pullRequest/g)) {
        const pr = w.prs.get(Number(n));
        found[`p${n}`] = { ...pr, closingIssuesReferences: { nodes: pr.closes.map((i) => w.issues.get(i)) } };
      }
      for (const [, n] of body.query.matchAll(/i(\d+): issueOrPullRequest/g)) found[`i${n}`] = w.issues.get(Number(n));
      return { data: { repository: found } };
    }
    if (path === '/repos/o/r') return { default_branch: 'main' };
    if (path.includes('/releases?')) return w.releases.map((tag_name) => ({ tag_name, draft: false, prerelease: false, published_at: w.at.get(tag_name) }));
    if (path.includes('/deploy.yml/runs')) return { workflow_runs: w.deploys.map((head_branch) => ({ head_branch, created_at: w.at.get(head_branch), updated_at: w.at.get(head_branch) })) };
    const commit = /\/commits\/(.+)$/.exec(path);
    if (commit) return { commit: { committer: { date: w.prs.get(w.commits[w.tags[commit[1]] - 1]?.number)?.mergedAt ?? '2026-05-31T00:00:00Z' } } };
    const files = /\/pulls\/(\d+)\/files\?per_page=100&page=(\d+)$/.exec(path);
    if (files) return w.prs.get(Number(files[1])).allFiles.slice((files[2] - 1) * 100, files[2] * 100).map((filename) => ({ filename }));
    const compare = /\/compare\/(.+?)\.\.\.(.+?)\?/.exec(path);
    if (compare) {
      const [from, to] = compare.slice(1).map((t) => (t === 'main' ? w.commits.length : w.tags[t]));
      const commits = w.commits.slice(from, to).map(({ sha }) => ({ sha }));
      return { total_commits: commits.length, commits };
    }
    throw new Error(`no such GitHub path: ${path}`);
  };

  const discord = (method, path, body) => {
    const [url, query] = path.split('?');
    if (url === '/users/@me') return [200, { id: BOT }];
    if (url === `/guilds/${GUILD}/channels`) return [200, structuredClone([...w.channels.values()].filter((c) => c.guild_id === GUILD && !c.parent_id))];
    const [, id, what, mid] = /^\/channels\/(\d+)(?:\/(\w+))?(?:\/(\d+))?$/.exec(url);
    const channel = w.channels.get(id);
    if (!channel) return [404, { code: 10003, message: 'Unknown Channel' }];
    const archived = channel.thread_metadata?.archived;
    if (!what) {
      if (method === 'GET') return [200, structuredClone(channel)];
      if (archived && body.archived !== false) return [400, { code: 50083, message: 'Thread is archived' }];
      if ('applied_tags' in body) channel.applied_tags = body.applied_tags;
      if ('archived' in body) channel.thread_metadata.archived = body.archived;
      return [200, channel];
    }
    const messages = w.messages.get(id) ?? [];
    if (method === 'GET' && mid) {
      const found = messages.find((m) => m.id === mid);
      return found ? [200, found] : [404, { code: 10008, message: 'Unknown Message' }];
    }
    if (method === 'GET') {
      const after = BigInt(new URLSearchParams(query).get('after'));
      return [200, messages.filter((m) => BigInt(m.id) > after).slice(0, 100).reverse()];
    }
    if (archived) return [400, { code: 50083, message: 'Thread is archived' }];
    const same = body.enforce_nonce && messages.find((m) => m.nonce === body.nonce && m.author.id === BOT);
    if (same) return [200, same];
    if (body.message_reference && !messages.some((m) => m.id === body.message_reference.message_id)) return [400, { code: 50035, message: 'Invalid Form Body' }];
    const message = { id: String(((BigInt(w.stamp()) - 1420070400000n) << 22n) + BigInt(++w.sequence)), author: { id: BOT }, ...body };
    w.messages.set(id, [...messages, message]);
    return [200, message];
  };

  const real = globalThis.fetch;
  t.after(() => (globalThis.fetch = real));
  globalThis.fetch = async (url, { method, body }) => {
    const sent = body && JSON.parse(body);
    const respond = (status, answer) => ({ ok: status < 300, status, json: async () => answer, text: async () => JSON.stringify(answer) });
    if (url.startsWith('https://api.github.com/')) return respond(200, github(url.slice('https://api.github.com'.length), sent));
    const path = url.slice('https://discord.com/api/v10'.length);
    w.calls.push({ method, path, body: sent });
    const failure = w.fail(method, path, sent);
    if (failure === 'lost') throw new DOMException('timed out', 'TimeoutError');
    if (failure === 'answer lost') {
      discord(method, path, sent);
      throw new DOMException('timed out', 'TimeoutError');
    }
    if (failure) return respond(...failure);
    return respond(...discord(method, path, sent));
  };

  w.run = async (TAG, extra = {}) => {
    const lines = [];
    const code = await main([], { DISCORD_BOT_TOKEN: 'x', DISCORD_GUILD_ID: GUILD, GH_TOKEN: 'x', GITHUB_REPOSITORY: 'o/r', TAG, ...extra }, (l) => lines.push(l));
    return { code, lines, out: lines.join('\n') };
  };
  w.check = async (range, extra = {}) => {
    const lines = [];
    const code = await main(['check', range], { GH_TOKEN: 'x', GITHUB_REPOSITORY: 'o/r', ...extra }, (l) => lines.push(l));
    return { code, out: lines.join('\n') };
  };
  return w;
}

// ---- the parts and the sentences ----

test('forumKey: a forum is found with or without an emoji before its name; any other channel is not', () => {
  assert.equal(forumKey('bug-reports'), 'bug-reports');
  assert.equal(forumKey('🐞-bug-reports'), 'bug-reports');
  assert.equal(forumKey('💡-ideas'), 'ideas');
  for (const other of ['bug-reports-old', '🐞-bug-reports-old', 'old-ideas', '🆘-help', '🆕']) assert.equal(forumKey(other), undefined);
});

test('told: each side\'s sentence is recognised, the launcher one in any version, and nothing else', () => {
  const launcher = inLauncher('v0.39.2');
  assert.ok(told(launcher, 'launcher', 'Fixed'));
  assert.ok(!told(launcher, 'server', 'Fixed'));
  assert.ok(!told(launcher, 'launcher', 'Done'));
  for (const sentence of [LIVE, NEXT, WEB]) assert.ok(told(sentence, 'server', 'Fixed'));
  assert.ok(!told('✅ Fixed in v0.39.2: link. The launcher updates itself.', 'launcher', 'Fixed'));
});

test('parts: server, website and deploy are the server; the launcher, its native library and the backup tool the launcher; the shared pages both', () => {
  const of = (files, body) => [...sides(parts(files, body))].sort();
  assert.deepEqual(of(['server/Server/GameApi.cs', 'docs/server.md']), ['server']);
  assert.deepEqual(of(['src/Web/Pages/Index.cshtml', 'src/Shared/A.cs', 'deploy/Caddyfile']), ['server']);
  assert.deepEqual(of(['src/Launcher/Game.cs', 'tools/backup/Program.cs']), ['launcher']);
  assert.deepEqual(of([NATIVE]), ['launcher']);
  assert.deepEqual(of([UI]), ['launcher', 'server']);
  assert.deepEqual(of(['src/Shared/ErrorReports.cs']), ['server']);
  assert.deepEqual(of(['server/Server/Db.cs', 'src/Launcher/Game.cs']), ['launcher', 'server']);
  assert.deepEqual(of(['docs/deploy.md', '.github/workflows/ci.yml', 'tests/Resurgence.Tests/A.cs']), []);
});

test('parts: a line "Ships with: launcher" wins over the file rule; an example of it in a code block does not', () => {
  assert.deepEqual([...parts([UI, SERVER], 'text\nShips with: launcher\n')], ['launcher']);
  assert.deepEqual([...parts([SERVER], '```\nShips with: launcher\n```')], ['server']);
});

test('text: the four sentences in the word of the forum, none with a link', () => {
  assert.equal(text('server', 'Fixed', 'server-1.40.0'), LIVE);
  assert.equal(text('server', 'Fixed', 'server-1.40.0', 'code'), NEXT);
  assert.equal(text('server', 'Done', 'server-1.40.0', 'shared'), "✅ Done. It's on the website now, and in the launcher with its next version.");
  assert.equal(text('launcher', 'Done', 'v0.39.2'), inLauncher('v0.39.2', 'Done'));
  for (const side of ['server', 'launcher']) assert.doesNotMatch(text(side, 'Fixed', 'v1.0.0'), /https?:/);
});

// ---- the format of a reply ----

test('parse: several replies, the mark, empty lines and Markdown inside a text; its links are not links to answer', () => {
  const found = parse(`Discord report: ${link(post(1))}\r\n\r\nDiscord reply: ${link(post(1))}\r\n> Fixed!\r\n>\r\n> > quoted\r\n> see ${link(post(9))}\r\n\r\nDiscord reply (stays open): <${link(post(2), post(3))}>\r\n> Please try again.\r\n`);
  assert.deepEqual(found.problems, []);
  assert.deepEqual(found.replies.map((r) => [r.channel, r.message, r.open, r.text]), [
    [post(1), undefined, false, `Fixed!\n\n> quoted\nsee ${link(post(9))}`],
    [post(2), post(3), true, 'Please try again.'],
  ]);
  assert.deepEqual(found.links.map((l) => l.channel), [post(1), post(2)]);
  assert.equal(parse(`${link(post(1), post(1))}\n${link(post(1))}`).links.length, 1); // a post and its first message are one target
});

test('parse: a draft in an HTML comment and an example in a code block are no reply', () => {
  for (const body of [`<!--\n${reply(link(post(1)), 'draft')}-->`, `~~~\n${reply(link(post(1)), 'example')}~~~`]) {
    const found = parse(body);
    assert.deepEqual([found.replies, found.problems], [[], []]);
  }
});

test('parse: "<!--" in inline code hides nothing', () => {
  assert.equal(parse(`The page showed \`<!--\` as text.\n\n${reply(link(post(1)), 'Fixed.')}`).replies.length, 1);
});

test('parse: every malformed block is reported', () => {
  const url = link(post(1));
  const cases = {
    'no link': ['Discord reply: soon\n> text\n', /write it as/],
    'no colon': [`Discord reply ${url}\n> text\n`, /write it as/],
    'another mark': [`Discord reply (keep open): ${url}\n> text\n`, /write it as/],
    'decorated': [`**Discord reply:** ${url}\n> text\n`, /write it as/],
    'no text': [`Discord reply: ${url}\n\n> text\n`, /no text/],
    'a line without >': [`Discord reply: ${url}\n> one\ntwo\n`, /empty line after it/],
    'an empty line inside': [`Discord reply: ${url}\n> one\n\n> two\n`, /ends the text/],
    'empty text': [`Discord reply: ${url}\n>\n`, /empty/],
    'too long': [reply(url, 'x'.repeat(2001)), /2001 characters, Discord allows 2000/],
    'twice': [`${reply(url, 'one')}\n${reply(url, 'two')}`, /second reply/],
  };
  for (const [name, [body, why]] of Object.entries(cases)) {
    const { problems } = parse(body);
    assert.equal(problems.length, 1, name);
    assert.match(problems[0], why, name);
  }
});

// ---- which first line the bounty pays ----

test('bountyRule is the one of server/Server/BugBounty.cs; missesBounty flags a report written another way, not an idea', () => {
  const url = link(post(1));
  assert.ok(RULE.test(`Discord report: ${url}`));
  assert.ok(RULE.test(`Discord report: ${url}/${post(2)} (in French)`));
  assert.ok(!RULE.test(`Discord report: ${url}9999999999999999999999`));
  assert.ok(!missesBounty(`Discord report: ${url}\r\n\r\ntext`, RULE));
  assert.ok(missesBounty(`Discord report, with two pictures: ${url}\n`, RULE));
  assert.ok(missesBounty(`A player saw this.\n\nDiscord report: ${url}`, RULE));
  assert.ok(missesBounty(`${reply(url, 'Fixed')}\nDiscord report: ${url}`, RULE));
  assert.ok(!missesBounty(`Discord idea: ${url} (4 players)`, RULE));
  assert.ok(!missesBounty(`Discord idea: ${url}\n\n${reply(url, 'Done')}`, RULE));
  assert.ok(!missesBounty('no link', RULE));
});

// ---- the table of #2513 ----

// one post per forum, linked by one issue that one pull request closes; then the deploy and the release
async function row(t, files, { afterDeploy, afterRelease, body = '' }) {
  const w = world(t);
  const bug = w.thread(1, BUGS, { applied_tags: ['tag-Open', 'tag-own'] }), idea = w.thread(2, IDEAS);
  w.issue(100, `Discord report: ${link(bug)}\n\nDiscord idea: ${link(idea)}`);
  w.pr(10, files, { closes: [100], body });
  const say = (sentence) => (sentence ? [[sentence], [sentence.replace('Fixed', 'Done')]] : [[], []]);
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  assert.deepEqual([w.texts(bug), w.texts(idea)], say(afterDeploy));
  const resolvedAfterDeploy = w.tagsOf(bug).includes('tag-Resolved');
  w.release('v1.1.0');
  await w.run('v1.1.0');
  assert.deepEqual([w.texts(bug), w.texts(idea)], say(afterDeploy).map((said, i) => [...said, ...say(afterRelease)[i]]));
  assert.deepEqual([w.tagsOf(bug), w.tagsOf(idea)], [['tag-own', 'tag-Resolved'], ['tag-Done']]);
  assert.ok(w.meta(bug).archived);
  return resolvedAfterDeploy;
}

test('table: only the server or the website', async (t) => {
  assert.equal(await row(t, [SERVER], { afterDeploy: LIVE }), true);
});
test('table: only the launcher', async (t) => {
  assert.equal(await row(t, [LAUNCHER], { afterRelease: inLauncher('v1.1.0') }), false);
});
test('table: only the native library of the launcher', async (t) => {
  assert.equal(await row(t, [NATIVE], { afterRelease: inLauncher('v1.1.0') }), false);
});
test('table: the launcher and the server', async (t) => {
  assert.equal(await row(t, [LAUNCHER, SERVER], { afterDeploy: NEXT, afterRelease: inLauncher('v1.1.0') }), false);
});
test('table: the native library and the server', async (t) => {
  assert.equal(await row(t, [NATIVE, SERVER], { afterDeploy: NEXT, afterRelease: inLauncher('v1.1.0') }), false);
});
test('table: shared pages only', async (t) => {
  assert.equal(await row(t, [UI, SERVER], { afterDeploy: WEB, afterRelease: inLauncher('v1.1.0') }), false);
});
test('table: "Ships with: launcher" keeps the deploy silent', async (t) => {
  assert.equal(await row(t, [UI], { afterRelease: inLauncher('v1.1.0'), body: 'Ships with: launcher' }), false);
});

test('a launcher part that is already released: the deploy says it is live and resolves', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, `Discord report: ${link(bug)}`);
  w.pr(10, [LAUNCHER, SERVER], { closes: [100] });
  w.release('v1.1.0');
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  assert.deepEqual(w.texts(bug), [LIVE]);
  assert.deepEqual(w.tagsOf(bug), ['tag-Resolved']);
});

test('a pull request of more than 100 files: its side is read from all of them', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.pr(10, ['docs/a.md'], { body: `Discord report: ${link(bug)}` });
  const pr = w.prs.get(10);
  pr.files.pageInfo.hasNextPage = true;
  pr.allFiles = [...Array.from({ length: 150 }, (_, i) => `docs/${i}.md`), SERVER];
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  assert.deepEqual(w.texts(bug), [LIVE]);
});

// ---- prepared replies ----

test('prepared replies: two forum posts, a channel message and a resolved post, each to its player and nobody else', async (t) => {
  const w = world(t);
  const first = w.thread(1), second = w.thread(2), solved = w.thread(3, BUGS, { applied_tags: ['tag-Resolved'], thread_metadata: { archived: true, locked: true } });
  const general = w.textChannel(4, [5]);
  const words = `Salut <@${PLAYER}> @everyone <@&123>, c'est corrigé.`;
  w.issue(100, `Discord report: ${link(first)}\n\n${reply(link(first), words)}\n${reply(link(second), 'You too: fixed.')}\n${reply(link(general, post(5)), 'Fixed for you as well.')}\n${reply(link(solved), 'The rest is fixed now.')}`);
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  const { code, out } = await w.run('server-1.1.0');

  assert.equal(code, 0);
  assert.deepEqual(w.texts(first), [words]);
  const [sent] = w.said(first);
  assert.deepEqual(sent.allowed_mentions, { parse: [], replied_user: true });
  assert.deepEqual(sent.message_reference, { message_id: first });
  assert.deepEqual(w.texts(second), ['You too: fixed.']);
  assert.deepEqual(w.tagsOf(second), ['tag-Resolved']);
  assert.deepEqual(w.said(general)[0].message_reference, { message_id: post(5) });
  assert.ok(!w.calls.some((c) => c.method === 'PATCH' && c.path === `/channels/${general}`));
  // the resolved post: answered, its tag stays, archived and locked as it was found
  assert.deepEqual(w.texts(solved), ['The rest is fixed now.']);
  assert.deepEqual(w.tagsOf(solved), ['tag-Resolved']);
  assert.deepEqual(w.meta(solved), { archived: true, locked: true });
  assert.match(out, /Summary of server-1\.1\.0: 2 answered, 2 resolved, 0 left open, 0 skipped, 0 failed/);
  assert.match(out, /answered: #100 link 3/);
});

test('a reply marked to stay open: the tag stays and the post is not archived; a re-run changes nothing', async (t) => {
  const w = world(t);
  const bug = w.thread(1, BUGS, { applied_tags: ['tag-In progress'] });
  w.issue(100, `Discord report: ${link(bug)}\n\n${reply(link(bug), 'Does it work now?', true)}`);
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  const again = await w.run('server-1.1.0');
  assert.deepEqual(w.texts(bug), ['Does it work now?']);
  assert.deepEqual(w.tagsOf(bug), ['tag-In progress']);
  assert.equal(w.meta(bug).archived, false);
  assert.match(again.out, /1 left open/);
});

test('a second player in the same post is replied to on his own message; further links of a pull request body count', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.messages.get(bug).push({ id: post(2), author: { id: PLAYER }, content: 'me too' });
  w.pr(10, [SERVER], { body: `${reply(link(bug), 'Fixed.')}\n${reply(link(bug, post(2)), 'Yours as well.')}` });
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  assert.deepEqual(w.said(bug).map((m) => [m.content, m.message_reference.message_id]), [['Fixed.', bug], ['Yours as well.', post(2)]]);
  assert.deepEqual(w.tagsOf(bug), ['tag-Resolved']);
});

test('a prepared reply waits until every side is out, then goes out once, also when the other side shipped before this range', async (t) => {
  const w = world(t);
  const bug = w.thread(1), general = w.textChannel(2, [3]);
  w.issue(100, `${reply(link(bug), 'All fixed.')}\n${reply(link(general, post(3)), 'Fixed.')}`);
  w.issue(101, `Discord report: ${link(bug)}\n${link(general, post(3))}`);
  w.pr(10, [SERVER], { closes: [100] }); // the server part, with the replies
  w.release('v1.1.0'); // a release in between
  w.pr(11, [LAUNCHER], { closes: [101] }); // the launcher part
  w.deploy('server-1.1.0', 1); // the server tag holds what the release does, and is deployed after it
  const deploy = await w.run('server-1.1.0');
  assert.deepEqual([w.texts(bug), w.texts(general)], [[], []]);
  assert.match(deploy.out, /skipped: #100 link 1 \(the prepared reply waits for the launcher side\)/);
  w.release('v1.2.0'); // its range holds only the launcher part
  await w.run('v1.2.0');
  await w.run('v1.2.0');
  assert.deepEqual([w.texts(bug), w.texts(general)], [['All fixed.'], ['Fixed.']]);
  assert.deepEqual(w.tagsOf(bug), ['tag-Resolved']);
});

test('an older reply that was said does not stand for a new fix of the same post, also after its text was edited', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, reply(link(bug), 'First part fixed.', true));
  w.pr(10, [SERVER], { closes: [100] });
  w.release('v1.1.0');
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  w.issue(100, reply(link(bug), 'First part fixed (edited).', true));
  w.issue(101, `Discord report: ${link(bug)}`);
  w.pr(11, [LAUNCHER], { closes: [101] });
  w.release('v1.2.0');
  const { out } = await w.run('v1.2.0');
  assert.deepEqual(w.texts(bug), ['First part fixed.', inLauncher('v1.2.0')]);
  assert.doesNotMatch(out, /never posted/);
});

test('a deleted first message: the reply is posted in the post, notifies nobody and says so', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.messages.set(bug, []);
  w.issue(100, reply(link(bug), 'Fixed.'));
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  const { out } = await w.run('server-1.1.0');
  await w.run('server-1.1.0');
  assert.deepEqual(w.said(bug).map((m) => [m.content, m.message_reference, m.allowed_mentions]), [['Fixed.', undefined, { parse: [] }]]);
  assert.match(out, /::warning::resolved: #100 \(the first message is deleted: nobody is notified\)/);
});

test('the only message to answer is deleted: reported, and the post gets no tag without a word', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.pr(10, [SERVER], { body: reply(link(bug, post(2)), 'Fixed.') });
  w.deploy('server-1.1.0');
  const { code, out } = await w.run('server-1.1.0');
  assert.equal(code, 0);
  assert.deepEqual([w.texts(bug), w.tagsOf(bug)], [[], []]);
  assert.match(out, /::warning::skipped: PR #10 \(the message was deleted\)/);
});

// ---- once only ----

test('server run, launcher run and both again: each sentence once', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, `Discord report: ${link(bug)}`);
  w.pr(10, [LAUNCHER, SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  await w.run('server-1.1.0');
  w.release('v1.1.0');
  await w.run('v1.1.0');
  await w.run('v1.1.0');
  await w.run('server-1.1.0');
  assert.deepEqual(w.texts(bug), [NEXT, inLauncher('v1.1.0')]);
});

test('a failure after the post: the re-run sets the tag and posts nothing', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, `Discord report: ${link(bug)}\n\n${reply(link(bug), 'Fixed.')}`);
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  w.stamp = () => Date.UTC(2026, 6, 2);
  w.fail = (method) => (method === 'PATCH' ? [500, {}] : undefined);
  const broken = await w.run('server-1.1.0');
  assert.equal(broken.code, 1);
  assert.match(broken.out, /::error::failed: #100 \(answered, but then: /);
  w.fail = () => undefined;
  // 150 messages of players between the merge and the bot's post, so it is on the second page
  const july = (BigInt(Date.UTC(2026, 6, 1)) - 1420070400000n) << 22n;
  w.messages.get(bug).splice(1, 0, ...Array.from({ length: 150 }, (_, i) => ({ id: String(july + BigInt(i)), author: { id: PLAYER }, content: 'still broken' })));
  for (const m of w.said(bug)) delete m.nonce; // long after: Discord no longer remembers the nonce
  assert.equal((await w.run('server-1.1.0')).code, 0);
  assert.deepEqual(w.texts(bug), ['Fixed.']);
  assert.deepEqual(w.tagsOf(bug), ['tag-Resolved']);
});

test('no answer to a post that did arrive: it counts as posted; one that did not arrive fails', async (t) => {
  const w = world(t);
  const arrived = w.thread(1), lost = w.thread(2);
  w.issue(100, `${reply(link(arrived), 'Fixed.')}\n${reply(link(lost), 'Fixed too.')}`);
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  w.fail = (method, path) => (method === 'POST' ? (path.includes(arrived) ? 'answer lost' : 'lost') : undefined);
  const { code, out } = await w.run('server-1.1.0');
  assert.equal(code, 1);
  assert.deepEqual([w.texts(arrived), w.tagsOf(arrived)], [['Fixed.'], ['tag-Resolved']]);
  assert.deepEqual([w.texts(lost), w.tagsOf(lost)], [[], []]);
  assert.match(out, /0 answered, 1 resolved, 0 left open, 0 skipped, 1 failed/);
});

test('two runs at the same time post one message', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, `Discord report: ${link(bug)}`);
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  await Promise.all([w.run('server-1.1.0'), w.run('server-1.1.0')]);
  assert.equal(w.calls.filter((c) => c.method === 'POST').length, 2); // both tried
  assert.deepEqual(w.texts(bug), [LIVE]);
});

// ---- failures ----

test('a deleted post or message is only reported, a missing permission makes the run fail, the others are answered', async (t) => {
  const w = world(t);
  const fine = w.thread(1), forbidden = w.thread(2), general = w.textChannel(3, [4]);
  const gone = post(9);
  w.issue(100, `${reply(link(gone), 'a')}\n${reply(link(general, post(8)), 'b')}\n${reply(link(forbidden), 'c')}\n${reply(link(general, post(4)), 'd')}\n${reply(link(fine), 'e')}`);
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  const deleted = await w.run('server-1.1.0');
  assert.equal(deleted.code, 0);
  assert.match(deleted.out, /::warning::skipped: #100 link 1 \(the post, channel or message was deleted\)/);
  assert.match(deleted.out, /::warning::skipped: #100 link 2 \(the message was deleted\)/);
  assert.deepEqual([w.texts(general), w.texts(fine), w.texts(forbidden)], [['d'], ['e'], ['c']]);

  w.messages.set(forbidden, w.messages.get(forbidden).slice(0, 1));
  w.channels.get(forbidden).applied_tags = [];
  w.channels.get(forbidden).thread_metadata.archived = false;
  w.fail = (method, path) => (method === 'POST' && path.includes(forbidden) ? [403, { code: 50013, message: 'Missing Permissions' }] : undefined);
  const denied = await w.run('server-1.1.0');
  assert.equal(denied.code, 1);
  assert.match(denied.out, /::error::failed: #100 link 3 \(Discord POST \/channels\/<id>\/messages: 403 code 50013 Missing Permissions\)/);
  assert.deepEqual(w.tagsOf(forbidden), []);
});

test('a rate limit is waited out; one that is too long is a failure', async (t) => {
  const w = world(t);
  const slow = w.thread(1), blocked = w.thread(2);
  w.issue(100, `${reply(link(slow), 'a')}\n${reply(link(blocked), 'b')}`);
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  let limited = 0;
  w.fail = (method, path) => (method !== 'POST' ? undefined : path.includes(blocked) ? [429, { retry_after: 3600 }] : limited++ ? undefined : [429, { retry_after: 0.001 }]);
  const { code, out } = await w.run('server-1.1.0');
  assert.equal(code, 1);
  assert.deepEqual([w.texts(slow), w.texts(blocked)], [['a'], []]);
  assert.match(out, /::error::failed: #100 link 2 \(.*429/);
});

test('a malformed block holds back everything of its issue and fails the run; other issues are answered', async (t) => {
  const w = world(t);
  const held = w.thread(1), other = w.thread(2), fine = w.thread(3);
  w.issue(100, `Discord report: ${link(held)}\n\n${reply(link(other), 'half')}more\n`);
  w.issue(101, `Discord report: ${link(fine)}`);
  w.pr(10, [SERVER], { closes: [100, 101] });
  w.deploy('server-1.1.0');
  const { code, out } = await w.run('server-1.1.0');
  assert.equal(code, 1);
  assert.deepEqual([w.texts(held), w.texts(other), w.texts(fine)], [[], [], [LIVE]]);
  assert.match(out, /::error::failed: #100 \(reply block malformed: line 3: the text needs an empty line after it\)/);
});

// ---- what is waiting, and what is already said ----

test('a change merged after the tag does not change the sentence of this tag, and keeps the post open', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, `Discord report: ${link(bug)}`);
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  w.pr(11, [LAUNCHER], { closes: [100] });
  await w.run('server-1.1.0');
  assert.deepEqual([w.texts(bug), w.tagsOf(bug)], [[LIVE], []]);
});

test('a post waits for a change of either side that is merged and not out', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, `Discord report: ${link(bug)}`);
  w.pr(10, [LAUNCHER], { closes: [100] });
  w.release('v1.1.0');
  w.pr(11, [SERVER], { closes: [100] });
  await w.run('v1.1.0');
  assert.deepEqual([w.texts(bug), w.tagsOf(bug)], [[inLauncher('v1.1.0')], []]);
});

test('two deploys before one launcher release: the sentence once; after that release it is said again for a new change', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, `Discord report: ${link(bug)}`);
  w.pr(10, [LAUNCHER, SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  w.pr(11, [SERVER], { closes: [100] });
  w.deploy('server-1.2.0');
  for (const m of w.said(bug)) delete m.nonce;
  await w.run('server-1.2.0');
  assert.deepEqual(w.texts(bug), [NEXT]);
  w.release('v1.1.0');
  await w.run('v1.1.0');
  w.channels.get(bug).applied_tags = []; // reported again
  w.pr(12, [LAUNCHER, SERVER], { closes: [100] });
  w.deploy('server-1.3.0');
  for (const m of w.said(bug)) delete m.nonce; // long after: Discord no longer remembers the nonce
  await w.run('server-1.3.0');
  assert.deepEqual(w.texts(bug), [NEXT, inLauncher('v1.1.0'), NEXT]);
});

test('a reply waits twice, for the launcher and then for a newer server change: it still goes out', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, reply(link(bug), 'All fixed.'));
  w.issue(101, `Discord report: ${link(bug)}`);
  w.issue(102, `Discord report: ${link(bug)}`);
  w.pr(10, [SERVER], { closes: [100] });
  w.release('v1.0.1');
  w.pr(11, [LAUNCHER], { closes: [101] });
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  w.pr(12, [SERVER], { closes: [102] });
  w.release('v1.1.0');
  await w.run('v1.1.0');
  assert.deepEqual(w.texts(bug), []);
  w.deploy('server-1.2.0');
  await w.run('server-1.2.0');
  assert.deepEqual([w.texts(bug), w.tagsOf(bug)], [['All fixed.'], ['tag-Resolved']]);
});

test('one reply per message: not repeated by a second change, not sent again when its text was edited, a new text of a later change goes out', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, reply(link(bug), 'Does it work now?', true));
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  w.pr(11, [SERVER], { closes: [100] });
  w.deploy('server-1.2.0');
  for (const m of w.said(bug)) delete m.nonce; // long after: Discord no longer remembers the nonce
  await w.run('server-1.2.0');
  assert.deepEqual(w.texts(bug), ['Does it work now?']);
  w.issue(100, reply(link(bug), 'Does it work now, please?', true));
  const edited = await w.run('server-1.2.0', { FROM: 'server-1.0.0' });
  assert.deepEqual(w.texts(bug), ['Does it work now?']);
  assert.match(edited.out, /::warning::left open: #100 \(text changed after posting: correct it by hand\)/);
  w.issue(101, reply(link(bug), 'Now it is fixed.'));
  w.pr(12, [SERVER], { closes: [101] });
  w.deploy('server-1.3.0');
  await w.run('server-1.3.0');
  assert.deepEqual([w.texts(bug), w.tagsOf(bug)], [['Does it work now?', 'Now it is fixed.'], ['tag-Resolved']]);
});

// an answer a maintainer wrote by hand, sent through the bot account right after the last merge, tag or deploy
const byHand = (w, channel, to, content = 'by hand') =>
  w.messages.get(channel).push({ id: String((BigInt(w.stamp() + 1) - 1420070400000n) << 22n), author: { id: BOT }, content, message_reference: to && { message_id: to } });

test('an answer sent by hand between the merge and the release does not stand for the prepared reply', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, reply(link(bug), 'Fixed.'));
  w.pr(10, [SERVER], { closes: [100] });
  byHand(w, bug, bug);
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  await w.run('server-1.1.0');
  assert.deepEqual(w.texts(bug), ['by hand', 'Fixed.']);
});

test('an answer sent by hand after a release published after the merge but not holding the change does not stand for the prepared reply', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, reply(link(bug), 'Fixed.'));
  w.pr(9, [LAUNCHER]);
  w.pr(10, [LAUNCHER], { closes: [100] });
  w.release('v1.1.0', 1); // tagged before the change, published after its merge
  byHand(w, bug, bug);
  w.release('v1.2.0');
  await w.run('v1.2.0');
  await w.run('v1.2.0');
  assert.deepEqual(w.texts(bug), ['by hand', 'Fixed.']);
});

test('the prepared text sent by hand as a plain message is not posted again, at a re-run and at a later release that links the post', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, reply(link(bug), 'Fixed.'));
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  byHand(w, bug, undefined, 'Fixed.');
  await w.run('server-1.1.0');
  w.issue(101, `Discord report: ${link(bug)}`);
  w.pr(11, [LAUNCHER], { closes: [101] });
  w.release('v1.1.0');
  await w.run('v1.1.0');
  assert.deepEqual(w.texts(bug), ['Fixed.']);
});

test('a change of both sides, answered by hand while the second side is not out: the prepared reply still goes out, once', async (t) => {
  const w = world(t);
  const bug = w.thread(1), general = w.textChannel(2, [3]);
  w.issue(100, `${reply(link(bug), 'All fixed.')}\n${reply(link(general, post(3)), 'Fixed.')}`);
  w.pr(10, [SERVER, LAUNCHER], { closes: [100] });
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  byHand(w, bug, bug);
  byHand(w, general, post(3));
  w.release('v1.1.0');
  await w.run('v1.1.0');
  await w.run('v1.1.0');
  await w.run('server-1.1.0');
  assert.deepEqual([w.texts(bug), w.texts(general)], [['by hand', 'All fixed.'], ['by hand', 'Fixed.']]);
});

test('a text edited after it was posted is not sent again, at a re-run and when a later release looks at the message again', async (t) => {
  const w = world(t);
  const general = w.textChannel(1, [2]);
  w.issue(100, reply(link(general, post(2)), 'Fixed.'));
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  w.issue(100, reply(link(general, post(2)), 'Fixed, really.'));
  const rerun = await w.run('server-1.1.0');
  w.issue(101, `Discord report: ${link(general, post(2))}`);
  w.pr(11, [LAUNCHER], { closes: [101] });
  w.release('v1.1.0');
  const release = await w.run('v1.1.0');
  assert.deepEqual(w.texts(general), ['Fixed.']);
  for (const { out } of [rerun, release]) assert.match(out, /text changed after posting/);
});

test('an edited text is not sent again when the deploys around its change are no longer in the list GitHub gives', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, reply(link(bug), 'Fixed.'));
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  w.issue(100, reply(link(bug), 'Fixed, really.'));
  w.deploy('server-1.2.0');
  w.deploys.length = 1; // only server-1.2.0 is left
  const { out } = await w.run('server-1.2.0', { FROM: 'server-1.0.0' });
  assert.deepEqual(w.texts(bug), ['Fixed.']);
  assert.match(out, /text changed after posting/);
});

test('two different texts for one link, in the issue and in its pull request: neither is posted, the run fails and the check says so', async (t) => {
  const w = world(t);
  const bug = w.thread(1), other = w.thread(2);
  w.issue(100, `${reply(link(bug), 'Fixed.')}\n${reply(link(other), 'Same.')}`);
  w.pr(10, [SERVER], { closes: [100], body: `${reply(link(bug), 'Fixed, really.')}\n${reply(link(other), 'Same.')}` });
  const { out } = await w.check('server', { DISCORD_GUILD_ID: GUILD });
  assert.ok(out.includes(`different prepared replies for one link, in PR #10 and #100: none is posted, ${link(bug)}`));
  assert.ok(!out.includes(`none is posted, ${link(other)}`));
  w.deploy('server-1.1.0');
  const run = await w.run('server-1.1.0');
  assert.equal(run.code, 1);
  assert.match(run.out, /::error::failed: PR #10, #100 link 1 \(different prepared replies for one link: none is posted\)|::error::failed: #100 link 1/);
  assert.deepEqual([w.texts(bug), w.texts(other), w.tagsOf(bug)], [[], ['Same.'], []]);
});

test('a link to a thread outside a forum is refused: nothing goes to the channel above, and the check says what such a link needs', async (t) => {
  const w = world(t);
  const general = w.textChannel(4, []), news = w.textChannel(6, []);
  w.channels.get(news).type = 5;
  const threads = [w.thread(5, general), w.thread(7, news)];
  for (const [thread, above] of [[threads[0], general], [threads[1], news]]) w.messages.get(above).push({ id: thread, author: { id: PLAYER }, content: 'started here' });
  w.pr(10, [SERVER], { body: `${reply(link(threads[0], threads[0]), 'Fixed.')}\n${reply(link(threads[1]), 'Fixed.')}` });
  assert.match((await w.check('server')).out, /that link names no message: it is answered only if it is a forum post/);
  w.deploy('server-1.1.0');
  const { code, out } = await w.run('server-1.1.0');
  assert.equal(code, 0);
  assert.equal(w.calls.filter((c) => c.method !== 'GET').length, 0);
  assert.equal(out.match(/the link names no message: use the message's own link/g).length, 2);
});

test('a reply marked to stay open: a post Discord had archived is left open for the player, a locked one stays locked', async (t) => {
  const w = world(t);
  const bug = w.thread(1, BUGS, { applied_tags: ['tag-Open'], thread_metadata: { archived: true, locked: false } });
  const locked = w.thread(2, BUGS, { thread_metadata: { archived: true, locked: true } });
  w.pr(10, [SERVER], { body: `${reply(link(bug), 'Does it work now?', true)}\n${reply(link(locked), 'And now?', true)}` });
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  assert.deepEqual([w.texts(bug), w.tagsOf(bug), w.meta(bug)], [['Does it work now?'], ['tag-Open'], { archived: false, locked: false }]);
  assert.deepEqual([w.texts(locked), w.meta(locked)], [['And now?'], { archived: false, locked: true }]);
});

test('a forum that is not found on the server: the run fails, names it and posts nothing', async (t) => {
  const w = world(t);
  const bug = w.thread(1), idea = w.thread(2, IDEAS);
  w.channels.get(IDEAS).name = '💡-wishes';
  w.pr(10, [SERVER], { body: `Discord report: ${link(bug)}\nDiscord idea: ${link(idea)}` });
  w.deploy('server-1.1.0');
  const { code, out } = await w.run('server-1.1.0');
  assert.equal(code, 1);
  assert.match(out, /no ideas forum on the server/);
  assert.equal(w.calls.filter((c) => c.method !== 'GET').length, 0);
});

test('a waiting reply to a second player goes out although the change that ships last links only the post', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.messages.get(bug).push({ id: post(2), author: { id: PLAYER }, content: 'me too' });
  w.issue(100, reply(link(bug, post(2)), 'Yours as well.'));
  w.pr(10, [SERVER], { closes: [100] });
  w.release('v1.1.0');
  w.issue(101, `Discord report: ${link(bug)}`);
  w.pr(11, [LAUNCHER], { closes: [101] });
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  assert.deepEqual(w.texts(bug), []);
  w.release('v1.2.0');
  const { out } = await w.run('v1.2.0');
  assert.deepEqual(w.texts(bug), ['Yours as well.']);
  assert.doesNotMatch(out, /never posted/);
});

test('a waiting reply that a late re-run can no longer count as waiting is named in the summary', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, reply(link(bug), 'Old words.'));
  w.pr(10, [SERVER], { closes: [100] });
  w.release('v1.0.1');
  w.deploy('server-1.1.0');
  w.fail = (method) => (method === 'POST' ? [403, { code: 50013, message: 'Missing Permissions' }] : undefined);
  await w.run('server-1.1.0');
  w.fail = () => undefined;
  w.issue(101, `Discord report: ${link(bug)}`);
  w.pr(11, [LAUNCHER], { closes: [101] });
  await w.run('server-1.1.0');
  w.release('v1.1.0');
  const { code, out } = await w.run('v1.1.0');
  assert.equal(code, 0);
  assert.deepEqual(w.texts(bug), [inLauncher('v1.1.0')]);
  assert.match(out, /::warning::skipped: #100 \(a prepared reply was never posted and no longer counts as waiting/);
  assert.doesNotMatch(out, /Old words|\d{15}/);
});

test('a body with a link that is ignored for its author is named by the run and the check', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, `Discord report: ${link(bug)}`, { author: { login: 'renamed' } });
  w.pr(10, [SERVER], { closes: [100] });
  assert.match((await w.check('server')).out, /#100 was not opened by a maintainer/);
  w.deploy('server-1.1.0');
  const { code, out } = await w.run('server-1.1.0');
  assert.equal(code, 0);
  assert.deepEqual(w.texts(bug), []);
  assert.match(out, /::warning::skipped: #100 \(not opened by a maintainer: its links and replies are ignored\)/);
});

// an old text in an issue does not count again for a later change of the same post
async function later(w, bug) {
  w.issue(101, `Discord report: ${link(bug)}`);
  w.pr(11, [SERVER], { closes: [101] });
  w.deploy('server-1.2.0');
  return w.run('server-1.2.0');
}

test('a reply that failed and was answered by hand is not posted at a later change of the post', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, reply(link(bug), 'Old words.'));
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  w.fail = (method) => (method === 'POST' ? [403, { code: 50013, message: 'Missing Permissions' }] : undefined);
  await w.run('server-1.1.0');
  w.fail = () => undefined;
  w.channels.get(bug).applied_tags = ['tag-Resolved']; // by hand, with an answer of the maintainer's own
  await later(w, bug);
  assert.deepEqual(w.texts(bug), []);
});

test('a text added after the post got its sentence is not posted at a later change of the post', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.issue(100, `Discord report: ${link(bug)}`);
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  w.issue(100, reply(link(bug), 'Added afterwards.'));
  await later(w, bug);
  assert.deepEqual(w.texts(bug), [LIVE]);
});

test('a deleted first message: an edited text is not posted again, and a reply to another message does not stand for it', async (t) => {
  const w = world(t);
  const bug = w.thread(1);
  w.messages.set(bug, [{ id: post(2), author: { id: PLAYER }, content: 'me too' }]);
  w.issue(100, `${reply(link(bug, post(2)), 'Fixed.')}\n${reply(link(bug), 'Fixed.')}`);
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  w.issue(100, `${reply(link(bug, post(2)), 'Fixed.')}\n${reply(link(bug), 'Fixed!')}`);
  const { out } = await w.run('server-1.1.0');
  assert.deepEqual(w.said(bug).map((m) => [m.content, m.message_reference?.message_id]), [['Fixed.', post(2)], ['Fixed.', undefined]]);
  assert.match(out, /text changed after posting/);
});

// ---- what is not answered ----

test('another server is refused; a channel message without a reply and a link without a message are skipped', async (t) => {
  const w = world(t);
  const general = w.textChannel(1, [2]);
  const moved = w.thread(3, BUGS, { guild_id: OTHER_GUILD });
  w.issue(100, `${link(general, post(2))}\n${reply(link(post(5), post(6), OTHER_GUILD), 'no')}\n${reply(link(general), 'where?')}\n${reply(link(moved), 'no')}`);
  w.pr(10, [SERVER], { closes: [100] });
  w.deploy('server-1.1.0');
  const { code, out } = await w.run('server-1.1.0');
  assert.equal(code, 0);
  assert.equal(w.calls.filter((c) => c.method !== 'GET').length, 0);
  assert.match(out, /a link to another server is refused/);
  assert.match(out, /no prepared reply/);
  assert.match(out, /the link names no message/);
  assert.match(out, /not a channel of this server/);
  assert.ok(!w.calls.some((c) => c.path.includes(post(5))));
});

test('only bodies a maintainer on the list opened count, not any member of the organization; the log holds no Discord id and no text', async (t) => {
  const w = world(t);
  const mine = w.thread(1), theirs = w.thread(2), third = w.thread(3);
  const other = { author: { login: 'a-member' }, authorAssociation: 'MEMBER' };
  w.issue(100, `${reply(link(theirs), 'not ours')}`, other);
  w.pr(10, [SERVER], { closes: [100], by: 'a-member', body: reply(link(theirs), 'not ours either') });
  w.issue(102, `Discord report: ${link(third)}`);
  w.pr(12, [SERVER], { closes: [102], by: 'a-member', body: 'Ships with: launcher' });
  w.pr(11, [SERVER], { body: reply(link(mine), 'Secret words') });
  const check = await w.check('server');
  assert.match(check.out, /#100 was not opened by a maintainer/);
  assert.doesNotMatch(check.out, /#100: its first line/);
  w.deploy('server-1.1.0');
  const { out } = await w.run('server-1.1.0');
  assert.deepEqual([w.texts(mine), w.texts(theirs), w.texts(third)], [['Secret words'], [], [LIVE]]);
  assert.match(out, /resolved: PR #11/);
  assert.doesNotMatch(out, /\d{15}|Secret words|discord\.com/);
});

// ---- the check before a release ----

test('check: lists per shipped change what is missing, without a Discord token and without a Discord call', async (t) => {
  const w = world(t);
  const bug = post(1), idea = post(2);
  w.issue(100, `Discord report, with two pictures: ${link(bug)}`, { state: 'OPEN' });
  w.issue(101, `Discord idea: ${link(idea)}\n\n${reply(link(idea), 'Two lines,\nas written.', true)}`);
  w.issue(102, `Discord report: ${link(post(3))}\n\nDiscord reply: ${link(post(3))}\n> ${'x'.repeat(2001)}\n`);
  w.pr(10, [SERVER], { closes: [100, 101, 102], title: 'fix: three things' });
  w.pr(11, [SERVER], { body: 'Part of #100 and a change of its own.', title: 'feat: towers' });
  w.pr(12, ['docs/a.md'], { title: 'docs only' });
  w.pr(13, [LAUNCHER], { closes: [101], body: 'Ships with: luncher', title: 'fix: launcher' });
  w.pr(14, [SERVER], { bot: true, by: 'dependabot', title: 'deps' });
  w.issue(103, `Discord report: ${link(post(4))}`);
  w.pr(15, [SERVER], { bot: true, by: 'dependabot', title: 'bump with a fix', closes: [103], body: 'Ships with: launcher' });
  const { code, out } = await w.check('launcher', { DISCORD_GUILD_ID: GUILD });
  assert.equal(code, 0);
  assert.equal(w.calls.length, 0);
  assert.match(out, /Check of v1\.0\.0\.\.main: 5 shipped change\(s\), 4 with something to look at/);
  // only the check reads labels: in a release run they would cost GitHub's hourly GraphQL limit
  assert.ok(w.queries.some((q) => q.includes('labels(')));
  w.queries.length = 0;
  w.deploy('server-1.1.0');
  await w.run('server-1.1.0');
  assert.ok(w.queries.length && !w.queries.some((q) => q.includes('labels(')));
  // the same pull requests and the same trust as the run: a bot's is listed, its "Ships with:" line does not count
  assert.match(out, /PR #15 \[server\] bump with a fix\n {2}- its "Ships with:" line is ignored/);
  assert.ok(out.includes(`no prepared reply in #103 for ${link(post(4))}`));
  assert.match(out, /#100 is still open/);
  assert.match(out, /#100: its first line would miss the bug bounty/);
  assert.doesNotMatch(out, /#10[12]: its first line/);
  assert.ok(out.includes(`no prepared reply in #100 for ${link(bug)}`));
  assert.ok(out.includes(`prepared reply in #101 (stays open), 22 characters, for ${link(idea)}\n      | Two lines,\n      | as written.`));
  assert.match(out, /malformed reply block in #102, line 3: the text has 2001 characters/);
  assert.match(out, /PR #11 \[server\] feat: towers\n {2}- closes no issue; it says "part of" #100/);
  assert.match(out, /"Ships with:" line is not understood/);
  assert.doesNotMatch(out, /docs only|deps/);
  assert.match(out, /into that pull request's own description/);
});
