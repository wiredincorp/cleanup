import assert from 'node:assert/strict';
import test from 'node:test';
import { announceRelease, buildCard } from './discord-release.mjs';

const repository = 'wiredincorp/cleanup';
const releases = `https://github.com/${repository}/releases`;
const guild = '928141195903897602';
const channel = '1108046684279296150';
const bot = '1573674221228523631';
const published = '2026-12-11T12:00:00Z';
const tag = 'v0.1.8-rc.1';

const release = {
  id: 470219720,
  tag_name: tag,
  html_url: `${releases}/tag/${tag}`,
  published_at: published,
  draft: false,
  prerelease: true,
  body: '# cleanup\n\n## Changes\n- Find duplicates before moving files.',
};

const env = {
  CLEANUP_DISCORD_BOT_TOKEN: 'test-token',
  CLEANUP_DISCORD_RELEASES_SINCE: '2026-12-11T00:00:00Z',
};

function asset(name, assetTag = tag, state = 'uploaded') {
  return { name, state, browser_download_url: `${releases}/download/${assetTag}/${name}` };
}

function publishedEvent(eventRelease = release) {
  return { action: 'published', repository: { full_name: repository }, release: eventRelease };
}

function buttons(card) {
  return card.components[0].components.at(-1).components;
}

test('Components V2 card groups notes and keeps uncategorized highlights', () => {
  const setup = asset('cleanup-0.1.8-windows-x64-setup.exe');
  const card = buildCard({ ...release, assets: [asset('Cleanup.exe'), setup], body: `
# cleanup v0.1.8-rc.1

Review the changes before moving your files.

## New
- Sort screenshots separately.

## Changes
- fix(organize): Restore Live Photos as a group.
- **Improved:** Open faster.
- Show file details in the preview.
  Include the size on disk.

## Installation and data
- Keep CleanupData beside the portable EXE.
` });
  assert.equal(card.flags, 32768);
  assert.equal(card.content, undefined);
  assert.deepEqual(card.allowed_mentions, { parse: [] });
  assert.equal(card.enforce_nonce, true);
  assert.equal(card.nonce, `cleanup-${release.id}`);
  assert.equal(card.components[0].type, 17);
  assert.deepEqual(card.components[0].components.filter(item => item.type === 10).map(item => item.content), [
    '## Cleanup v0.1.8-rc.1 · Pre-release',
    '### New\n- Sort screenshots separately.',
    '### Fixed\n- Restore Live Photos as a group.',
    '### Improved\n- Open faster.',
    '### Highlights\n- Review the changes before moving your files.\n- Show file details in the preview. Include the size on disk.',
  ]);
  assert.deepEqual(buttons(card).map(button => [button.style, button.label, button.url]), [
    [5, 'Download for Windows x64', setup.browser_download_url],
    [5, 'Full patch notes', release.html_url],
  ]);
});

test('signed releases use an uploaded appinstaller or the main x64 MSIX', () => {
  const signedTag = 'v0.1.9.0';
  const installer = asset('cleanup.appinstaller', signedTag);
  const main = asset('cleanup-0.1.9.0-x64.msix', signedTag);
  const dependency = asset('Microsoft.WindowsAppRuntime.1.8.msix', signedTag);
  const signed = { ...release, tag_name: signedTag, html_url: `${releases}/tag/${signedTag}`, prerelease: false };
  assert.equal(buttons(buildCard({ ...signed, assets: [dependency, main, installer] }))[0].url, installer.browser_download_url);
  assert.equal(buttons(buildCard({ ...signed, assets: [dependency, main, { ...installer, state: 'new' }] }))[0].url, main.browser_download_url);
  assert.deepEqual(buttons(buildCard({ ...signed, assets: [dependency] })).map(button => button.url), [signed.html_url]);
  assert.equal(buildCard(signed).components[0].components[0].content, '## Cleanup v0.1.9.0');
});

test('portable and notes-only releases keep working and long notes stay bounded', () => {
  const portable = asset('Cleanup.exe');
  assert.equal(buttons(buildCard({ ...release, assets: [portable] }))[0].url, portable.browser_download_url);
  assert.equal(buttons(buildCard(release)).length, 1);
  assert.throws(() => buildCard({ ...release, draft: true }), /published Cleanup release/);
  const notes = buildCard({ ...release, body: Array(15).fill(`- ${'🚀'.repeat(501)}`).join('\n') });
  assert.ok(notes.components[0].components[1].content.length < 1000);
  assert.equal(buildCard({ ...release, body: '<!-- internal -->' }).components[0].components[1].content,
    '### Highlights\n- See the full patch notes for release details.');
});

test('disabled, historical, and non-publication events cannot reach Discord', async () => {
  const unexpectedFetch = () => assert.fail('Discord was called');
  const oldRelease = { ...release, published_at: '2026-12-05T10:21:33Z' };
  assert.match(await announceRelease(publishedEvent(), release, {}, unexpectedFetch), /disabled/);
  assert.match(await announceRelease(publishedEvent(oldRelease), oldRelease, env, unexpectedFetch), /predates/);
  assert.match(await announceRelease(publishedEvent(), { ...release, draft: true }, env, unexpectedFetch), /no longer eligible/);
  await assert.rejects(announceRelease({ ...publishedEvent(), action: 'edited' }, release, env, unexpectedFetch), /release\.published/);
  await assert.rejects(announceRelease(publishedEvent(), release, { ...env, CLEANUP_DISCORD_RELEASES_SINCE: 'yesterday' }, unexpectedFetch), /UTC timestamp/);
});

test('publishes once and recognizes the retained card on a later rerun', async () => {
  const yapCard = structuredClone(buildCard(release));
  buttons(yapCard).at(-1).url = `https://github.com/wiredincorp/yap/releases/tag/${tag}`;
  const olderPost = { id: '455', author: { id: bot }, ...yapCard };
  let posted;
  async function mockDiscord(url, request) {
    const path = new URL(url).pathname;
    if (path.endsWith('/users/@me')) return Response.json({ id: bot });
    if (path.endsWith(`/channels/${channel}`)) return Response.json({ id: channel, guild_id: guild, type: 5 });
    if (request.method === 'GET') return Response.json(posted ? [posted, olderPost] : [olderPost]);
    assert.equal(path, `/api/v10/channels/${channel}/messages`);
    assert.equal(request.headers.Authorization, 'Bot test-token');
    assert.equal(posted, undefined, 'duplicate POST');
    posted = { id: '456', author: { id: bot }, ...JSON.parse(request.body) };
    return Response.json(posted);
  }
  assert.equal(await announceRelease(publishedEvent(), release, env, mockDiscord),
    `Announced ${tag} at https://discord.com/channels/${guild}/${channel}/456`);
  assert.match(await announceRelease(publishedEvent(), release, env, mockDiscord), /already announced.+456/);
});

test('checks older pages for the bot’s card before attempting a post', async () => {
  const newer = Array.from({ length: 100 }, (_, index) => ({
    id: String(1000 - index), timestamp: published, author: { id: 'someone-else' },
    ...buildCard(release),
  }));
  const historyCalls = [];
  async function mockDiscord(url, request) {
    assert.equal(request.method, 'GET');
    if (url.endsWith('/users/@me')) return Response.json({ id: bot });
    if (url.endsWith(`/channels/${channel}`)) return Response.json({ id: channel, guild_id: guild, type: 0 });
    historyCalls.push(new URL(url).search);
    if (historyCalls.length === 1) return Response.json(newer);
    return Response.json([{ id: '900', author: { id: bot }, ...buildCard(release) }]);
  }
  assert.match(await announceRelease(publishedEvent(), release, env, mockDiscord), /already announced.+900/);
  assert.deepEqual(historyCalls, ['?limit=100', '?limit=100&before=901']);
});

test('cannot post with the wrong bot or guild, missing history, or Discord API errors', async () => {
  async function checkFailure({ identity = bot, guildId = guild, channelId = channel, history = Response.json([]) }, expected) {
    async function mockDiscord(url, request) {
      assert.equal(request.method, 'GET');
      if (url.endsWith('/users/@me')) return Response.json({ id: identity });
      if (url.endsWith(`/channels/${channel}`)) return Response.json({ id: channelId, guild_id: guildId, type: 5, last_message_id: '456' });
      return history;
    }
    await assert.rejects(announceRelease(publishedEvent(), release, env, mockDiscord), expected);
  }
  await checkFailure({ identity: 'different-bot' }, /different bot/);
  await checkFailure({ guildId: 'different-guild' }, /approved #news channel/);
  await checkFailure({ channelId: 'different-channel' }, /approved #news channel/);
  await checkFailure({}, /Read Message History/);
  await checkFailure({ history: new Response(null, { status: 403 }) }, /HTTP 403/);
});
