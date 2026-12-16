---
layer: release
status: living
---
# Prose — Release charter

> The one finish line this repo is working toward. Every open ticket in this repo sits under one of the epics
> below, and every epic is part of the milestone. Work that does not fit is out of scope until this milestone is
> reached (owner, 2026-11-27, MAT-T319).

## 1. What this is
A local, canon-grounded narrative engine (SQL Server canon, the Hub, the Writer, a CLI and an MCP server) that
takes books through the Novel Factory's gates, plus the canon of its universes; GLMZ is the flagship universe.

## 2. The milestone: Prose 1.0, GLMZ Season 1 pressed {#milestone}
- **Milestone:** MS-22, "Prose 1.0: GLMZ Season 1 pressed on a local engine"
- **Published means:** an internal tool deployed by `/release` (the shared run menu) to one flat Release copy at
  `<Release folder>\Prose\` (Hub, Writer, Launcher) on the local `Prose` database; its output is the GLMZ Season 1 books, exported in every
  format and readable on the GLMZ wiki (<https://mindattic.com/wiki/glmz/>, site repo `Prose.Wiki.GLMZ`), with KDP
  publishing at the author's choice.
- **The natural stopping point:** the engine runs entirely on the local machine with no Azure left in it, deploys
  like every other MindAttic app, and has proved itself by carrying the whole GLMZ canon catalog through the
  factory: every canon book tagged, contributed, read (F5), its entities verified (F1) and pressed (F7), with the
  owner-approved weaves and known canon contradictions fixed and the wiki in step. That is a finished engine with a
  finished season behind it, and the right place to stop before any new book, new lore pillar or new system.

## 3. Done when (acceptance checks)
Each line is also a `tickets milestone check`.
1. build — `dotnet build src\Prose.slnx` builds clean on main.
2. exists — `<Release folder>\Prose\Hub.exe` (deployed by `/release`) and no Azure leftovers
   (`.github/workflows/azure-deploy.yml` gone).
3. harness — `prose --factory status` shows F1–F7 green for every GLMZ canon book in `Prose.Wiki.GLMZ\glmz.books.json`.
4. signoff — the owner reads the Season 1 books on the wiki and decides the KDP exports (PRS-T792).

## 4. Epics, in priority order
| Priority | Epic (ticket) | What it delivers | Features |
|---|---|---|---|
| 900 | PRS-T1272 Prose runs locally on the shared platform | No cloud left; installs from the shared run menu; models, logging and storage from their platform owners | PRS-T1276 Runs with no cloud dependency (990), PRS-T1277 Installs from the shared run menu (980), PRS-T1406 Uses the platform's shared services (970) |
| 800 | PRS-T1273 Every Season 1 book fully catalogued | Every canon book tagged, contributed, F5-read and F1-verified | PRS-T1279 Every book's contributions recorded (890), PRS-T1281 Entity tags trustworthy (870) |
| 700 | PRS-T1274 Season 1 canon consistent | The approved weave finished in the DB; known canon breaks fixed | PRS-T1282 Approved weaves applied (790), PRS-T1283 Canon errors corrected (780) |
| 600 | PRS-T1275 Season 1 pressed and published | Final re-read, F1 recommit, F7 export of every pressed book; owner's KDP call; wiki synced; operator ready for KDP | PRS-T1284 Every book re-read and exported (690), PRS-T1285 Wiki in step with Season 1 (680), PRS-T1409 Kindle operator handles KDP pages (670) |
| 500 | GW-T6 GLMZ wiki carries Season 1 (repo Prose.Wiki.GLMZ) | Site docs current, canon list complete, live check | GW-T7 Site docs current (590), GW-T8 Canon list and live check (580) |

The remaining per-book campaigns (PRS-T1137–T1154) are split into chapter units when each is started, as IxS
(PRS-T1210), BTL (PRS-T1155) and ICFI (PRS-T1156) were.

The whole product, including what is already built and the two planned milestones after this one, is in
[`SPEC.md`](SPEC.md).

## 5. Out of scope (not before this milestone)
These wait for the planned milestones in `SPEC.md` §7; permanent rejections (hosting Prose anywhere, LLM judges,
autonomous rewrites, open-ended bug hunts and the rest) are on the spec's **Never in the product** list.
- **MS-107 Prose 2.0** (epics PRS-T1373, PRS-T1388): new lore pillars (Schism passages, bestiary overhaul, KTFOW
  background), the terminology sweeps (Veiled Ones/Sojourner, imperial-first measurement, AI→SI), a 23-book
  book-report pass, the non-canon GLMZ collections, and the game-text kinds GridGame and SpaceGod asked for (was
  PRS-T917).
- **MS-108 Prose 3.0** (epics PRS-T1383, PRS-T1394, GW-T23): the SCRY, GOSPEL and NONFICTION campaigns, a second
  universe's wiki and its sync (was PRS-T1077), the reconciliation backlog, Hub cosmetics, the export-folder layout,
  web publishing of exports and the glmz.mindattic.com move.

## 6. Current verified state
- Local-only engine: no hosted deployment (README, 2026-08-23); the run.ps1 deploy spike is in `docs/DEPLOY_LAYOUT.md`
  (93cb7bb7e).
- The Novel Factory line (read gate, splice, rulings, capture, entity verification, work orders) with tests
  (`ReadGateTests`, `BeatSpliceTests`); BIBLE §6.
- Every unread beat in the 23 canon books plus Babineaux's Guide read and receipted (6fb70e021, PRS-T1032); read
  findings resolved (8ba7a6b31).
- The GLMZ wiki: every canon book as Book: pages, chapters, covers, downloads, Amazon links (654d21b31, 1fd4e0a61),
  sync on change and reconciliation (81c4e6295, 2491f7612), timeline and chronology (2b543059b, 055ba2d27; wiki
  45b5a8d), spoiler tags (28f89716a).
- The approved biomass and traffic weaves applied to 17 beats in 11 books (786d47d32); the canon docs for both are
  committed, their entity scripts staged in `tools/canon/`.
- Contributions campaigns finished for the five factory books and in progress for IxS, BTL and ICFI.

## 7. Decision record
- 2026-11-27 — charter drafted from README/BIBLE/RFC 0015/DEPLOY_LAYOUT/tickets (PRS-T1271); Legion vote: Approve,
  9/9 voters, plurality quorum reached, consensus 1.0; no dissent.
- Triage: 143 open → done 10, duplicate 9, wont-do 56, kept 68; 2 new tasks (PRS-T1286 README on LocalDB,
  PRS-T1287 full wiki sync) plus the tree (4 epics, 10 features). Tickets being worked (PRS-T1167, T1168, T1215,
  T1263, T1264, T1267) were only re-parented. PRS-T1271 was the triage job itself.
- The Hetzner move tickets (PRS-T1126–T1131) were closed wont-do: Prose is local-only. If the owner still wants the
  Prose DB on the Hetzner server, refile it under MAT-T221 after this milestone.
- 2026-11-30 — MAT-T360 consolidation (job MAT-T362): 84 open → done 0, superseded 1 (PRS-T1135 by PRS-T1133),
  wont-do 0, kept 83 (PRS-T1286 and PRS-T792 reworded); spec: built 49, active 69 (unchanged MS-22 tree), next
  milestones 19 stories (MS-107, MS-108).
