# Discord release announcements

Cleanup’s Discord workflow runs when a maintainer publishes a GitHub release, including a draft pre-release. The desktop and signed release workflows continue to build, verify, and attach assets to drafts for manual publication. Publish from a tag whose commit includes the announcement workflow. GitHub runs `release.published` workflows from the release tag. [GitHub release events](https://docs.github.com/en/actions/reference/workflows-and-actions/events-that-trigger-workflows#release)

The card groups notes under **New**, **Fixed**, and **Improved**. Use those Markdown headings or labels such as `feat:`, `fix:`, and `perf:`. The card puts the opening summary and general change notes under **Highlights** and links to the complete release notes. The Windows button uses an uploaded asset from the release. It prefers `cleanup.appinstaller` for Windows-managed installation and updates, then the desktop setup EXE, the portable `Cleanup.exe`, or the main Cleanup x64 MSIX. A notes-only release has only the patch notes button.

## Preview

In GitHub Actions, run **Discord release announcements** with a published release tag such as `v0.1.8-rc.1` and open the run summary. The manual workflow generates a preview without loading Discord credentials or contacting Discord. To inspect the exact Components V2 payload locally, run these commands from the repo root with GitHub CLI and Node.js installed.

```powershell
gh api repos/wiredincorp/cleanup/releases/tags/v0.1.8-rc.1 | Set-Content -Encoding UTF8 cleanup-release.json
node scripts/discord-release.mjs preview cleanup-release.json
node --test scripts/discord-release.test.mjs
```

## Activate

1. Verify that `boxg#6946` (Discord application `1573674221228523631`) has **View Channel**, **Read Message History**, and **Send Messages** in the shared release channel. [Yap and Cleanup #news](https://discord.com/channels/928141195903897602/1108046684279296150)
2. In GitHub Actions, configure the `discord-release-announcements` environment and its `CLEANUP_DISCORD_BOT_TOKEN` secret through the approved secret store or secure prompt. Keep the Yap token configuration in place.
3. Set the repository variable `CLEANUP_DISCORD_RELEASES_SINCE` to the activation time in UTC, in `YYYY-MM-DDTHH:MM:SSZ` format. Set it last to enable the workflow for new publications. Remove it to disable delivery. Releases published before this timestamp are skipped, including reruns of old events.

GitHub serializes deliveries for the same release. The bot checks its previously delivered cards in the destination channel before sending, and Discord enforces a per-release nonce on immediate retries. Keep the cards and the bot’s history permission in place for deduplication on later reruns. If a run fails, restore access and rerun the original publication workflow. [Discord Create Message](https://docs.discord.com/developers/resources/message#create-message)
