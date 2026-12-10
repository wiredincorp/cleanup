import { readFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';

const repository = 'wiredincorp/cleanup';
const releaseBase = `https://github.com/${repository}/releases`;
const guildId = '928141195903897602';
const channelId = '1108046684279296150';
const botId = '1573674221228523631';
const groups = {
  New: /^(?:new(?: features?)?|added|features?|feat)$/i,
  Fixed: /^(?:fixed|fix(?:es)?|bug ?fix(?:es)?)$/i,
  Improved: /^(?:improved|improvements?|changed|enhancements?|performance|perf|refactor)$/i,
  Highlights: /^(?:changes|what['’]s new|highlights|summary|release notes)$/i,
};
const supplementaryHeading = /^(?:install(?:ation)?|downloads?|preview status|known issues|checksums|verification|contributors|full changelog)\b/i;

function noteGroup(label) {
  return Object.keys(groups).find(group => groups[group].test(label));
}

function summarizeNotes(body = '') {
  const notes = Object.fromEntries(Object.keys(groups).map(group => [group, []]));
  let section = 'Highlights';
  let entry = '';

  function saveEntry() {
    const prefix = entry.match(/^\*{0,2}([a-z ]+)(?:\([^)]*\))?!?\*{0,2}:\*{0,2}\s*/i);
    const labeledGroup = prefix && noteGroup(prefix[1]);
    const group = labeledGroup || section;
    const note = (labeledGroup ? entry.slice(prefix[0].length) : entry)
      .replace(/!?\[([^\]]+)\]\([^\r\n)]+\)/g, '$1')
      .replace(/\s+/g, ' ')
      .trim();
    if (group && note && !/^Download\s/i.test(note) && !notes[group].includes(note)) notes[group].push(note);
    entry = '';
  }

  const markdown = body.replace(/<!--[\s\S]*?-->/g, '')
    .replace(/^[ \t]*(```|~~~)[^\n]*\n[\s\S]*?^[ \t]*\1[^\n]*/gm, '');
  for (const line of markdown.split(/\r?\n/)) {
    const heading = line.match(/^\s*(#{1,6})\s+(.+?)\s*#*\s*$/);
    const bullet = line.match(/^\s*(?:[-*+]|\d+[.)])\s+(.+)/);
    if (heading) {
      saveEntry();
      const title = heading[2];
      section = supplementaryHeading.test(title) ? undefined : noteGroup(title) ?? 'Highlights';
    } else if (bullet || !line.trim()) {
      saveEntry();
      if (bullet && section) entry = bullet[1];
    } else if (section) {
      entry = `${entry} ${line.trim()}`.trim();
    }
  }
  saveEntry();
  if (Object.values(notes).every(items => items.length === 0)) {
    notes.Highlights.push('See the full patch notes for release details.');
  }
  return notes;
}

function windowsDownload(assets = []) {
  const uploaded = assets.filter(asset => asset.state === 'uploaded'
    && asset.browser_download_url?.startsWith(`${releaseBase}/download/`)
    && asset.browser_download_url.length <= 512);
  const choices = [
    [/^cleanup\.appinstaller$/i, 'Download for Windows x64'],
    [/^cleanup-\d+\.\d+\.\d+-windows-x64-setup\.exe$/i, 'Download for Windows x64'],
    [/^cleanup\.exe$/i, 'Download portable Windows x64'],
    [/^cleanup-\d+\.\d+\.\d+\.\d+-x64\.msix$/i, 'Download Windows x64 MSIX'],
  ];
  for (const [name, label] of choices) {
    const asset = uploaded.find(item => name.test(item.name));
    if (asset) return linkButton(label, asset.browser_download_url);
  }
}

function linkButton(label, url) {
  return { type: 2, style: 5, label, url };
}

function shorten(text, limit) {
  if (text.length <= limit) return text;
  const snippet = text.slice(0, limit - 1).replace(/[\uD800-\uDBFF]$/, '');
  const sentenceEnd = [...snippet.matchAll(/[.!?] /g)].at(-1)?.index;
  if (sentenceEnd >= limit * 0.6) return snippet.slice(0, sentenceEnd + 1);
  const lastSpace = snippet.lastIndexOf(' ');
  return `${lastSpace >= limit * 0.75 ? snippet.slice(0, lastSpace) : snippet}…`;
}

export function buildCard(release) {
  if (release.draft || !release.published_at || !/^\d+$/.test(String(release.id))
      || !release.tag_name || !release.html_url?.startsWith(`${releaseBase}/tag/`)
      || release.html_url.length > 512) {
    throw new Error('Expected a published Cleanup release from the GitHub API.');
  }

  const components = [{
    type: 10,
    content: `## Cleanup ${shorten(release.tag_name, 100)}${release.prerelease ? ' · Pre-release' : ''}`,
  }];
  for (const [heading, notes] of Object.entries(summarizeNotes(release.body ?? ''))) {
    if (notes.length) {
      const bullets = notes.slice(0, heading === 'Highlights' ? 4 : 3)
        .map(note => `- ${shorten(note, 220)}`);
      components.push({ type: 10, content: `### ${heading}\n${bullets.join('\n')}` });
    }
  }

  const download = windowsDownload(release.assets);
  components.push({ type: 14, divider: true, spacing: 1 });
  components.push({
    type: 1,
    components: [download, linkButton('Full patch notes', release.html_url)].filter(Boolean),
  });

  return {
    flags: 1 << 15,
    allowed_mentions: { parse: [] },
    nonce: `cleanup-${release.id}`,
    enforce_nonce: true,
    components: [{ type: 17, accent_color: 0x34d399, components }],
  };
}

function cardMarkdown(card) {
  return card.components[0].components.map(component => {
    if (component.type === 10) return component.content;
    if (component.type === 14) return '---';
    return component.components.map(button => `[${button.label}](${button.url})`).join(' · ');
  }).join('\n\n');
}

function hasPatchNotesLink(components, url) {
  return components?.some(component => (component.type === 2 && component.style === 5
    && component.label === 'Full patch notes' && component.url === url)
    || hasPatchNotesLink(component.components, url));
}

export async function announceRelease(event, release, env, fetchDiscord = fetch) {
  const cutoffValue = env.CLEANUP_DISCORD_RELEASES_SINCE;
  if (!cutoffValue) return 'Discord announcements are disabled.';
  const cutoff = Date.parse(cutoffValue);
  if (!/^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z$/.test(cutoffValue) || !Number.isFinite(cutoff)) {
    throw new Error('CLEANUP_DISCORD_RELEASES_SINCE must be a UTC timestamp such as 2026-12-10T22:30:00Z.');
  }
  if (event.action !== 'published' || event.repository?.full_name !== repository) {
    throw new Error('Live delivery requires a Cleanup release.published event.');
  }
  if (!event.release || release.id !== event.release.id || release.draft || event.release.draft) {
    return 'Release is no longer eligible for an announcement.';
  }
  const published = Date.parse(event.release.published_at);
  const currentPublication = Date.parse(release.published_at);
  if (!Number.isFinite(published) || !Number.isFinite(currentPublication)) {
    throw new Error('A published release timestamp is required.');
  }
  if (published < cutoff || currentPublication < cutoff) {
    return 'Release predates Discord activation.';
  }

  const card = buildCard(release);
  const token = env.CLEANUP_DISCORD_BOT_TOKEN;
  if (!token) {
    throw new Error('Configure the Discord bot secret before activation.');
  }

  async function discord(path, body) {
    const method = body ? 'POST' : 'GET';
    const response = await fetchDiscord(`https://discord.com/api/v10${path}`, {
      method,
      headers: { Authorization: `Bot ${token}`, 'Content-Type': 'application/json' },
      body: body && JSON.stringify(body),
      redirect: 'error',
      signal: AbortSignal.timeout(15_000),
    });
    if (!response.ok) throw new Error(`Discord ${method} failed with HTTP ${response.status}.`);
    return response.json();
  }

  const channelPath = `/channels/${channelId}`;
  if ((await discord('/users/@me')).id !== botId) {
    throw new Error('Discord credentials belong to a different bot.');
  }
  const channel = await discord(channelPath);
  if (channel.id !== channelId || channel.guild_id !== guildId || ![0, 5].includes(channel.type)) {
    throw new Error('Discord did not return the approved #news channel.');
  }

  // Retained messages are the delivery record, including across workflow reruns.
  // The cutoff also covers duplicate publication events for the same tag.
  const messagesPath = `${channelPath}/messages`;
  let before = '';
  while (true) {
    const messages = await discord(`${messagesPath}?limit=100${before ? `&before=${before}` : ''}`);
    if (!before && messages.length === 0 && channel.last_message_id) {
      throw new Error('Discord returned no history for a nonempty channel. Check Read Message History.');
    }
    const previous = messages.find(message => message.author?.id === botId
      && hasPatchNotesLink(message.components, release.html_url));
    if (previous) return `Release already announced in Discord as ${previous.id}.`;
    if (messages.length < 100 || messages.some(message => Date.parse(message.timestamp) < cutoff)) break;
    before = messages.at(-1).id;
  }
  const message = await discord(messagesPath, card);
  return `Announced ${release.tag_name} at https://discord.com/channels/${guildId}/${channelId}/${message.id}`;
}

async function readJson(path) {
  return JSON.parse((await readFile(path, 'utf8')).replace(/^\uFEFF/, ''));
}

async function main([mode, file, option]) {
  if (mode === 'preview' && file) {
    const card = buildCard(await readJson(file));
    console.log(option === '--markdown' ? cardMarkdown(card) : JSON.stringify(card, null, 2));
  } else if (mode === 'publish' && file && option) {
    const [event, release] = await Promise.all([readJson(file), readJson(option)]);
    console.log(await announceRelease(event, release, process.env));
  } else {
    throw new Error('Usage: discord-release.mjs preview <release.json> [--markdown] or publish <event.json> <release.json>');
  }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  main(process.argv.slice(2)).catch(error => {
    console.error(error.message);
    process.exitCode = 1;
  });
}
