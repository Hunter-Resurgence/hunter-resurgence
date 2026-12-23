// node --test .github/scripts: which side a pull request changed, from its files, and the reply of each side.
import assert from 'node:assert/strict';
import { test } from 'node:test';
import { forumKey, posted, sides, text, waitsFor } from './discord-release-threads.mjs';

test('forumKey: a forum is found with or without an emoji before its name; any other channel is not', () => {
  assert.equal(forumKey('bug-reports'), 'bug-reports');
  assert.equal(forumKey('🐞-bug-reports'), 'bug-reports');
  assert.equal(forumKey('💡-ideas'), 'ideas');
  for (const other of ['bug-reports-old', '🐞-bug-reports-old', 'old-ideas', '🆘-help', '🆕']) assert.equal(forumKey(other), undefined);
});

test('sides: server, website and deploy are the server; the launcher and the backup tool the launcher; the shared projects both', () => {
  assert.deepEqual([...sides(['server/Server/GameApi.cs', 'docs/server.md'])], ['server']);
  assert.deepEqual([...sides(['src/Web/Pages/Index.cshtml', 'deploy/Caddyfile'])], ['server']);
  assert.deepEqual([...sides(['src/Shared/ErrorReports.cs'])], ['server']);
  assert.deepEqual([...sides(['src/Launcher/Game.cs', 'tools/backup/Program.cs'])], ['launcher']);
  assert.deepEqual([...sides(['src/Ui/Shell.razor'])].sort(), ['launcher', 'server']);
  assert.deepEqual([...sides(['server/Server/Db.cs', 'src/Launcher/Game.cs'])].sort(), ['launcher', 'server']);
  assert.deepEqual([...sides(['docs/deploy.md', '.github/workflows/ci.yml', 'tests/Resurgence.Tests/A.cs'])], []);
});

test('text: the server reply says it is live, the launcher one names the version; no link', () => {
  assert.equal(text('server', 'Fixed', 'server-1.40.0'), "✅ Fixed, it's live now. Nothing to install.");
  assert.equal(text('launcher', 'Fixed', 'v0.39.2'), '✅ Fixed in the launcher (v0.39.2). It updates itself the next time you open it.');
  assert.equal(text('server', 'Done', 'server-1.40.0'), "✅ Done, it's live now. Nothing to install.");
  assert.equal(text('launcher', 'Done', 'v0.39.2'), '✅ Done in the launcher (v0.39.2). It updates itself the next time you open it.');
  for (const side of ['server', 'launcher']) assert.doesNotMatch(text(side, 'Fixed', 'v1.0.0'), /https?:/);
});

test('posted: each side is found once in the bot\'s replies, the launcher one in any version', () => {
  const replies = ['✅ Fixed in the launcher (v0.39.2). It updates itself the next time you open it.'];
  assert.ok(posted(replies, 'launcher', 'Fixed'));
  assert.ok(!posted(replies, 'server', 'Fixed'));
  assert.ok(!posted(replies, 'launcher', 'Done'));
  assert.ok(posted([...replies, text('server', 'Fixed')], 'server', 'Fixed'));
  assert.ok(!posted(['✅ Fixed in v0.39.2: link. The launcher updates itself.'], 'launcher', 'Fixed'));
});

test('waitsFor: a thread waits for each side a linked pull request changed that is not out on that side yet', () => {
  const open = [['server', new Map([['1', new Set(['server', 'launcher'])], ['2', new Set(['launcher'])]])], ['launcher', new Map([['3', new Set(['server', 'launcher'])], ['2', new Set(['launcher'])]])]];
  assert.deepEqual(waitsFor('1', open), ['server']); // a later server fix of the thread, merged after this deploy
  assert.deepEqual(waitsFor('2', open), ['launcher']); // a launcher change merged since the last release; its server open entry is not a server change
  assert.deepEqual(waitsFor('3', open), ['launcher']);
  assert.deepEqual(waitsFor('4', open), []);
});
