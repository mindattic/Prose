# /kdp-publish — automate a KdpPublish run

Usage: `/kdp-publish [--dry-run] [CODE1,CODE2,... to restrict to specific books]`

**What this does**: rebuilds the KDP manifest (the reconciliation of DB + disk + KDP dashboard
state), classifies every tracked book into "new listing ready", "needs republish (stale)", "blocked
(missing prerequisite)", or "already current", gets explicit human confirmation (this drives a real,
externally-visible change on the live Amazon KDP dashboard and burns real LLM API usage), then
launches `KdpPublish.exe` with exactly the codes that need action.

This is **not** a fire-and-forget CLI job — `KdpPublish.exe` is a WPF/WebView2 app whose
`KdpOperatorService` drives an LLM tool-use agent loop against a live browser pane per book.
It is real, it costs real tokens, and a past run (2026-08-16) failed 100% across 19 books in ~4
seconds each because the account had hit its usage cap — check whether that or any
similar standing block is still in effect before spending the confirmation on a run that can't
succeed.

## Where KDP state lives (since 2026-09-23)

KDP-only state — the NodeCode → KDP titleId crosswalk, each book's **sign-off** (the publish gate),
its last confirmed publish and full publish history, crawled category trees, and run logs — lives in
the **KDP store**, a machine-local SQLite file: `%LocalAppData%\MindAttic\Prose\kdp.db`
(`PROSE_KDP_DB` overrides it). Books themselves are still read from the Prose database. The old JSON
files are import/export only:

- `tools/kdp/title-ids.json`, `tools/kdp/category-tree-*.json`, `tools/kdp/logs/*.log` and every
  book folder's `.publish` marker were imported **once**, automatically, the first time a KDP
  command or KdpPublish opened the empty store. The files were left untouched as a backup, and
  **no longer count**: creating or deleting a `.publish` file does nothing now (the manifest
  warns when it sees one on a book the store has not signed off).
- `prose --kdp-store [--code <CODE>]` — store location, contents, import history; with `--code`,
  one book's sign-off, titleId and publish history.
- `prose --kdp-signoff --code <CODE>[,<CODE>...] [--off]` — sign books off (or hold them back).
  KdpPublish's **Sign Off** / **Hold** buttons do the same for the selected rows.
- `prose --kdp-import [--from <dir>] [--legacy-markers]` and `prose --kdp-export [--to <dir>]
  [--markers-in-place]` — load the store from / write it back to the JSON shapes (KdpPublish:
  **Import JSON** / **Export JSON**). Export defaults to a new folder under
  `%LocalAppData%\MindAttic\Prose\kdp-export\`; `--to tools/kdp` refreshes the committed
  title-ids.json and category trees.
- `manifest.json` and `kdp-panel.user.js` are generated outputs, rebuilt from the store.

The `prose --kdp-*` commands execute inside the Prose Hub. If one answers `unknown_handler_class`
(e.g. `--kdp-store`), the running Hub predates the KDP store — it must be redeployed before this
runbook is used, or `--kdp-manifest` (old Hub, still reading the JSON files) and KdpPublish (new
build, reading the store) will disagree.

## Step 0 — rebuild the manifest fresh

Never trust a stale `tools/kdp/manifest.json` or the DB's `PublicationStatus` column directly (it
was never backfilled and `prose --kdp-status` is effectively dead — it filters on that column and
silently returns zero rows). Rebuild live:

```
dotnet run --project src/Prose.Cli -- --kdp-manifest
```

This reconciles DB + the export folders + the KDP store and writes `tools/kdp/manifest.json`
(camelCase JSON, one entry per tracked book — same shape as before the store; `readyToPublish` is
the store's sign-off and `localPublishMarker` its last confirmed publish). Read that file.

## Step 1 — classify every entry

For each entry in `manifest.json`, sort into:

- **Republish (stale)** — `needsRepublish == true`. This already encodes the full hard gate
  (signed off in the KDP store + `cover.jpg` + `description.txt` on disk) plus "the current on-disk
  `.epub` version is newer than what the KDP store last confirmed as actually published."
  These are live on Amazon and out of date.
- **New listing (ready)** — `meetsHardPublishGate == true` AND `publishUrl == null` AND
  `newListingPlan != null`. Never published before, hard gate passed, and a
  `kdp.newbook.<CODE>` plan (price/categories/DRM/KDP Select/AI-disclosure answers) is already
  configured via `SettingsKvStore`.
- **Blocked — no listing plan** — `meetsHardPublishGate == true` AND `publishUrl == null` AND
  `newListingPlan == null`. Hard gate passed but nobody has authored the one-time first-publish
  metadata yet. **Do not include these in the run** — they will fail with "no first-time-publish
  plan configured." Report them separately so the user knows what's blocking them.
- **Work in progress** — `meetsHardPublishGate == false` (not signed off in the KDP store, missing
  cover or description, or no `.epub` on disk at all). Not eligible. Worth a one-line mention only
  if the `warning` field says something actionable (e.g. "run `prose --export-node`", or a legacy
  `.publish` file sitting on a book the store never signed off — the owner decides whether to run
  `prose --kdp-signoff --code <CODE>`; never sign a book off on their behalf).
- **Already current** — `publishUrl != null`, `needsRepublish == false`. Nothing to do.

If restricted to specific codes (comma-separated), filter the Republish/New-listing sets down to
just those codes before proceeding — ignore the restriction if it names a code that isn't in
either set (report why: already current, blocked, or WIP).

## Step 2 — report and confirm

Print a short table: code, title, classification, and (for Republish) current vs. on-disk version.
Then, **unless invoked with `--dry-run`** (in which case stop here and just report the classification
— do not launch anything), ask the user to confirm the exact list of codes about to be run.
This is a hard-to-reverse, externally-visible, real-money-adjacent action — do not skip the
confirmation gate even if the original ask was "automatically start and publish everything."
Include in the question: the codes, the count, and a one-line reminder that this costs live LLM
API usage per book and will make real changes on Amazon's dashboard.

If the combined Republish + New-listing set is empty, report that and stop — nothing to confirm.

## Step 3 — redeploy fresh, then launch

Only after confirmation. Never run a stale build (this bit a past session — a multi-day-stale
`Prose.KdpPublish.exe` silently missing a whole feature). KdpPublish is its own repo now, deployed
to one flat Release copy at `<Release folder>\KdpPublish\` by its `run.bat` (the MindAttic standard
run menu); `-Redeploy -RunDebug` skips the menu, rebuilds that copy from source, then builds and runs
Debug `KdpPublish.exe` from the repo with the remaining arguments. Pass the confirmed comma-separated codes as
`argv[0]` — this drives the exact same `RunSelectedAsync` automation the app's own "Start" button
triggers, no separate/lesser code path:

```
D:\Projects\MindAttic\KdpPublish\run.bat -Redeploy -RunDebug "CODE1,CODE2,CODE3"
```

This opens a real WPF window + WebView2 pane and does not block the shell — it needs an interactive
Windows desktop session (this machine, not a headless box) since it drives live browser automation.

## Step 4 — verify against ground truth, not the DB

The app's own status is not observable from here. After launching, wait (the app processes books
sequentially and each one is a real multi-step browser interaction — minutes each, not seconds), then
verify by re-running `dotnet run --project src/Prose.Cli -- --kdp-manifest` and/or
`dotnet run --project src/Prose.Cli -- --kdp-store --code <CODE>` for each target book (its last
publish — file, version, ASIN, confirmed time — and the full history; this replaces reading the
book's `.publish` marker JSON, which is no longer written). A publish record is only ever written
after a genuine confirmed-publish modal, never speculatively, so it's the trustworthy signal, not
`Nodes.PublishUrl`/`KdpPublishedAt` alone. The run's own log is in the store too (and, as before,
as a text file under `tools/kdp/logs/`).

**Watch for the known failure signature**: if every targeted book fails within seconds of launch
with no browser interaction ever happening, that is very likely the account hitting a usage cap —
this is a safe no-op (nothing touches the live KDP dashboard before the first API call succeeds),
not a destructive failure, but it means **stop and report it rather than retrying** — a usage-cap
block doesn't clear by retrying, it clears at whatever reset time the account reports.

Report back per code: Published (new publish record, version matches), still Outdated/blocked (no
new record — note the likely cause if visible), or unknown/needs a manual look (e.g. VATD's
known intermittent `find_and_open_book` flakiness, or a "no first-time-publish plan configured"
failure despite the plan appearing present in `SettingsKvStore` — both are recognized open issues,
not new bugs to chase blindly).

## Argument handling

- No arguments: run the full classification across every tracked book.
- Comma-separated codes: restrict the Republish/New-listing sets to just those codes (see Step 1).
- `--dry-run`: do Steps 0–1 and the report half of Step 2, then stop — never launch the app, never
  ask for confirmation to launch.
