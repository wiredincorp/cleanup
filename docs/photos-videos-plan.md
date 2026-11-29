# Photos and Videos: finishing plan

Status: agreed scope, 2026-11-21. Phase 0 ships what is already on `main`; phases 1 to 5 finish the feature for 0.1.8.

## Where it stands

PR #11 (merged 2026-11-02, not in a release yet) replaced the Coming soon pages:

- `MediaSortView` backs both Photos and Videos: choose a folder (Pictures or Videos one click away), preview, move, undo. Date folders are Year / Month, Year, or Month. Destination and name-clash options are shared with Organize.
- `organizer/src/media.rs` reads the capture date from bounded metadata only: EXIF in JPEG, TIFF-based raw, HEIF/AVIF, PNG and WebP, and the MP4/QuickTime movie header. Anything else falls back to the local last-write date.
- `PlanRequest.media` (`photos` / `videos`) reuses the organizer's plan, apply, journal and undo. Plans add `captured` per move and `otherFiles`.

## Gaps this plan closes

| Gap | Effect today |
| --- | --- |
| No file-name dates | Phone copies and WhatsApp images (EXIF stripped) land in the month they were copied. |
| Pairs split | Live Photo `.HEIC` + `.MOV` are separated; `.xmp` / `.aae` sidecars stay behind. |
| Formats | CR3, ORF, RW2, RAF, PEF, SRW, NRW are not photos. MKV, WebM, AVI, WMV, MTS always use last-write. |
| One kind per run | A phone dump needs two runs, and pairs still split. |
| Top level only | DCIM and import trees with subfolders sort nothing. |
| No duplicates, rename, day folders, or screenshot split | Common photo-library chores still need another tool. |

## Ground rules (unchanged from Organize)

- Preview first. Nothing moves until the user approves the list.
- Never delete, never overwrite. Duplicates are moved to a folder for review, not removed.
- Every change is one journal batch, undoable from History, with identity checks before each move.
- Only metadata is read for dates. Duplicate checking is the one feature that reads whole files, so it is off by default.
- Online-only cloud files, links, hidden and system files, and files in use are left alone, as today.

## Phase 0: ship 0.1.7

1. Cut `release/0.1.7` from current `origin/main` and cherry-pick `27fdf26` (Prepare cleanup 0.1.7-rc.1). The local `phase-1/release-0.1.7` branch is based on the older main; its merges are already on `origin/main`.
2. Make sure the README, patch notes and `docs/releases/v0.1.7-rc.1.md` list Photos and Videos (sort by date taken).
3. Draft the release, then run `verify-portable.ps1` with the real MainWindow (animations on and off) and the UI smoke that sorts, moves and undoes the EXIF JPEG.
4. Publish as Latest, then switch `release.json`, README and website links to v0.1.7-rc.1.

## Phase 1: date accuracy and formats (S to M)

All in `media.rs` and `category.rs`; no UI layout change.

**Time of day.** `CaptureDate` becomes `CaptureTime { date, time: Option<(h, m, s)> }`. EXIF and QuickTime already carry the time; it is needed for rename by date (phase 3).

**Date source order:** file metadata, then file name, then last-write. Metadata wins when it disagrees with the name.

**File-name dates.** One scanner instead of per-app rules: find a `YYYYMMDD` or `YYYY-MM-DD` token bounded by non-digits, optionally followed by a time as `HHMMSS`, `HH.MM.SS` or `HH-MM-SS`. Accept years 1990 to next year and real calendar dates only. Covers:

| Example | Source |
| --- | --- |
| `IMG_20231014_132205.jpg`, `VID_20231014_132205.mp4` | Android camera |
| `PXL_20231014_132205123.jpg` | Pixel |
| `20231014_132205.jpg` | Samsung |
| `IMG-20231014-WA0001.jpg` | WhatsApp (date only) |
| `Screenshot 2023-10-14 132205.png`, `Screenshot_20231014-132205.png` | Windows, Android |
| `Screenshot 2023-10-14 at 13.22.05.png` | macOS |
| `signal-2023-10-14-132205.jpg`, `PHOTO-2023-10-14-13-22-05.jpg` | Signal, iMessage export |

Ignore digit runs longer than the token (for example 13-digit timestamps) so IDs are never read as dates.

**Formats.**

| Type | Change |
| --- | --- |
| ORF, RW2, PEF, SRW, NRW | Add to Images. TIFF-based: reuse `tiff()`, accepting the ORF (`IIRO`/`IIRS`) and RW2 (`0x55`) magic numbers. |
| CR3 | Add to Images. ISO BMFF: walk to the `CMT2` box (EXIF IFD) with the existing box reader. |
| RAF | Add to Images. Read the embedded JPEG offset from the header and run `jpeg()` there. |
| MKV, WebM | EBML `Segment > Info > DateUTC` (nanoseconds since 2001-01-01 UTC), converted to local. |
| AVI | RIFF `IDIT` chunk (text date). |
| WMV | ASF File Properties creation date (FILETIME). |
| MTS, M2TS | Add to Videos. No container date; file name, then last-write. |

**Contract.** `PlannedOperation` adds `dateSource: "metadata" | "name" | "modified"` and `takenAt` (local ISO date-time, when known). The preview note reads `Taken 2023-10-14`, `Date from name 2023-10-14`, or `No date taken. Last changed 2023-10-14`.

## Phase 2: pairs and one-pass sorting (M)

**One pass.** `media` gains `photosAndVideos`. Options on the Photos page show "Include videos"; on the Videos page, "Include photos". Both write to the same date folders, so mixing runs stays consistent.

**Companions.** A companion is a file that must move with a primary:

| Companion | Match |
| --- | --- |
| Live Photo video | `.MOV` with the same stem as a `.HEIC` / `.JPG` in the same folder |
| Sidecars | `.xmp` as `stem.xmp` or `name.ext.xmp`; `.aae` as `stem.aae` or `IMG_O1234.aae` |
| Camera extras | `.thm` and `.lrv` with the same stem as a video |

Rules:

- A companion takes its primary's folder and stem. If the primary is renamed (clash or rename by date), the companion gets the same new stem; both names are claimed together or neither is.
- `PlannedOperation.companionOf` holds the primary's id. The preview shows one row with "+ Live Photo video" or "+ 1 sidecar", and selecting the row selects both.
- `ApplyOperation` carries `companionOf`. Apply rejects a batch that approves a primary without its companions or a companion without its primary.
- Videos-only sorting skips a Live Photo `.MOV` with "Part of a Live Photo. Sorted with Photos."
- Pairing is always on. There is no option to split pairs.

## Phase 3: layout options (M)

**Day folders.** `dateFolders` gains `yearMonthDay`: `2023\10 - October\2023-10-14`. The day folder carries the full date so it still reads correctly in search results.

**Screenshots.** Option "Put screenshots in their own folder" (off by default). A screenshot is a file whose name starts with `Screenshot`, `Screen Shot`, `Screen Recording` or `Screenrecord`. They go to `Screenshots\<date folders>` under the destination.

**Rename by date.** Option "Rename to the date taken" (off by default).

- Format: `2023-10-14 13.22.05.jpg` (Windows forbids colons). The original extension and its case are kept.
- Only files with a metadata or name date are renamed. Last-write-dated files keep their name, because that date is often the copy date.
- Same-second bursts use the existing clash handling: `2023-10-14 13.22.05 (2).jpg`.
- Companions follow their primary's new stem.
- Undo already restores the original path, so no journal change is needed. The preview shows `IMG_1234.HEIC → 2023-10-14 13.22.05.HEIC`.

## Phase 4: include subfolders (L)

This changes a documented invariant ("subfolders are never entered"), so it gets ADR 0005 before code.

- Option "Include subfolders" (off by default). Depth limit 8, total entry limit stays 20,000 across the tree, and the request-size limit is unchanged.
- Directories are skipped when they are links/junctions, hidden or system, or are folders Cleanup sorts into: year folders (`1990` to next year), `Screenshots` and `Duplicates` directly inside the destination root. Files there are already sorted.
- A file already at its planned destination produces no move.
- Apply replaces the `direct_child` check with "inside the source folder" only when the request says subfolders were included; `DirectoryGuard` still holds every ancestor.
- Emptied source subfolders are left in place. Cleanup does not remove folders it did not create, so undo always has somewhere to put files back.
- The preview shows each file's folder relative to the source, for example `DCIM\100APPLE`.

## Phase 5: find duplicates (L)

Option "Find duplicates" (off by default; reads whole files).

- Scope: the files in this preview, after the subfolder and type filters. The rest of the library is not compared in this version.
- Matching: group by size, then hash the first and last 64 KiB, then a full SHA-256 for groups that still match. Hashing uses Windows CNG (`BCryptHash`) through `windows-sys`, so no new crate is added. Cancellation is checked every 1 MiB.
- Keeper, in order: a file whose name is not a copy pattern (` (1)`, ` - Copy`, `copy of`), then the one with a metadata date, then the earliest last-write, then the shortest path.
- The keeper sorts normally. The others move to `Duplicates\` under the destination (flat, clash-renamed) as `kind: "duplicate"` operations with `duplicateOf` set to the keeper's id, in the same journal batch.
- Preview: a separate "Duplicates" group with count and size, each row naming the copy that was kept. Duplicates can be deselected like any move.
- Progress: plan operations report no progress today. Phase 5 adds a progress field to the polled plan status ("Checking for duplicates: 1,240 of 3,900") because hashing a video folder can take minutes. This is an FFI contract change and goes in `docs/ffi-contract.md`.

## Contract summary (0.1.8)

```text
PlanRequest
  media              "photos" | "videos" | "photosAndVideos"
  dateFolders        + "yearMonthDay"
  screenshotsFolder  bool
  renameByDate       bool
  includeSubfolders  bool
  findDuplicates     bool

PlannedOperation
  dateSource         "metadata" | "name" | "modified"
  takenAt            local ISO date-time, optional
  companionOf        id, optional
  kind               "move" | "duplicate"
  duplicateOf        id, optional
  relativeFolder     source subfolder, optional

ApplyRequest / ApplyOperation
  includeSubfolders  bool
  companionOf        id, optional

Plan
  duplicateCount, duplicateBytes
```

`PlanRequest` and `ApplyRequest` use `deny_unknown_fields`, so `Features.cs` and the Rust structs change in the same PR. New option values are remembered in `SettingsService` next to `MediaDateFolders`.

## Options flyout (final)

1. Date folders: Year / Month, Year, Month, Year / Month / Day
2. Include videos (Photos) or Include photos (Videos)
3. Include subfolders
4. Put screenshots in their own folder
5. Rename to the date taken
6. Find duplicates
7. Destination
8. Name clashes (shared with Organize)

## Testing

- Rust unit tests per parser with synthesized byte fixtures, as `media.rs` does today, plus the "damaged files never panic" sweep over every new parser.
- Fixture tests for each phase: name dates and precedence, pairs and clash renames, rename-by-date round trip through undo, subfolder skips and the apply rejection for out-of-tree moves, duplicate keeper choice and undo.
- `OrganizerSmoke` grows one disposable case per phase (Live Photo pair, renamed file, nested folder, duplicate pair). `verify-ui-smoke.ps1` checks the results.
- Every release candidate runs `verify-portable.ps1` with the real MainWindow, animations on and off.
- Benchmark: plan time for 20,000 files flat and nested, and duplicate checking on a 50 GB video folder.

## Order and size

| Phase | Ships | Size | Depends on |
| --- | --- | --- | --- |
| 0 | 0.1.7 | S | nothing |
| 1 Accuracy and formats | 0.1.8 | S to M | nothing |
| 2 Pairs and one pass | 0.1.8 | M | 1 (stems, time) |
| 3 Day folders, screenshots, rename | 0.1.8 | M | 1 (time of day), 2 (companion renames) |
| 4 Subfolders | 0.1.8 | L | ADR 0005 |
| 5 Duplicates | 0.1.8 | L | 4 (most duplicates sit in different subfolders) |

Each phase is one PR that leaves `main` releasable. If 0.1.8 needs to ship early, phases 1 to 3 are a complete release on their own.

## Not in this version

Saved rules for Photos and Videos, comparing against an already-sorted library, near-duplicate (similar image) detection, location or face grouping, and removing empty source folders.
