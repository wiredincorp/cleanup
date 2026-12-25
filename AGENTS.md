## Agent skills

### Issue tracker

GitHub Issues on `wiredincorp/cleanup`, managed with the `gh` CLI. See `docs/agents/issue-tracker.md`.

### Triage labels

The five default labels: `needs-triage`, `needs-info`, `ready-for-agent`, `ready-for-human`, `wontfix`. See `docs/agents/triage-labels.md`.

### Domain docs

Single-context: `GLOSSARY.md` and `docs/adr/` at the repo root. See `docs/agents/domain.md`.

## Workflow and verification gates

- Max 3 active fronts. Every brief states: **tier / machine / proof / report**.
- Report format: `Done / evidence artifacts / numbers / leftovers / one decision or none`.
- Lane routing: cheap lane for docs, Opus for implementation, Astra for design/review/3D.
- Preference order: architecture > types/lints/tests > prose. Repeated mistake = deterministic check.
- Review artifacts (screenshots, package checksums, test outputs), not diffs alone.

### Architecture and safety

- Keep C# (WinUI 3) presentation separate from Rust system operations and the versioned ABI.
- Standard user by default; opt-in elevation follows `docs/adr/0004-opt-in-elevation.md`.
- Preserve confirmation, no-overwrite, protected paths, reparse checks, and undo identity checks.
- Verify destructive workflows only with namespaced fixtures in disposable directories or VMs. Never use personal files or installed apps.

### Commands (real repo scripts)

- Fast / verification checks (mirrored in `.github/workflows/build.yml`):
  - `./scripts/verify-core.ps1` (Rust safety tests + lint)
  - `./scripts/verify-release-tooling.ps1`
  - `./scripts/verify-managed.ps1`
  - `./scripts/verify-dependencies.ps1 -InstallAuditTool`
- Heavy packaging / installer checks (skip on constrained/docs-only machines):
  - `./scripts/package-dev.ps1`
  - `./scripts/package-desktop.ps1`
  - `./scripts/verify-desktop-installer.ps1`
  - `./scripts/verify-portable.ps1`

### Proof and stop lines

- Docs-only: `git status --short`, `git diff --stat`, `git diff --check`.
- Code: exact command outcomes, plus screenshots for UI changes and sanitized paths only.
- Do not add optimizers, debloating, automatic cleanup, services, or network backends.
- Never attach unsanitized inventory/journal files or commit/push secrets.

### Deterministic-check follow-ups (not yet implemented)

- `.github/workflows/build.yml` runs the full 35-min Windows x64 MSIX build on every push/PR, including docs-only changes; consider adding `paths` filtering like `.github/workflows/desktop.yml` to protect CI budget.
