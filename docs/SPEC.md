---
layer: spec
status: living
---
# Prose — Product specification

> The complete product, written down before it is built (owner, 2026-11-30, MAT-T360). Every epic, feature and
> story the finished product will have is listed here, built or not. The ticket tree mirrors this file one to one:
> every ID below is a ticket. Nothing gets built unless it is here, and anything taken out of here is closed wont-do
> in the tree. `docs/RELEASE.md` says which part of this the current milestone delivers.

## 1. Product definition
**Place in the ecosystem (`docs/ECOSYSTEM.md`):** a product, the writing studio: it presses MindAttic's books and
supplies every game's words, and takes models, keys, storage, logging, sign-in, UI and deploy from the platform.

Prose is a local, canon-grounded narrative engine for one author: whole fictional universes kept in one SQL Server
canon, books taken through the Novel Factory's computed stations until they are read, verified and pressed, and the
player-facing words of games authored against the same canon and pulled into the games through the conduit. The
finished product is the engine plus its output: GLMZ complete (every canon book, lore pillar and collection pressed
and on its wiki), the other universes (SCRY, GOSPEL, NONFICTION) pressed with wikis of their own, and every MindAttic
game that wants words getting them from Prose. It runs on the author's own Windows machine; there is no hosted
version.

## 2. Scope boundary
### 2.1 In the product
- The canon store: universes, entities, the node tree over beats, temporal history, edges, the state ledger,
  Universe Interchange and the Corobs store.
- The Hub and its front doors: the `prose` CLI, the MCP server, the Writer, the Launcher, the observability dashboard,
  the provider chain and `prose-llm`.
- The Novel Factory: stations F1-F7 and A, work orders, rulings, sessions, the read gate, splices, capture and
  verification.
- The quality instruments that earn their keep, the findings inbox and the instrument audit.
- Export (docx, EPUB, PDF, text, audiobook), book reports and KDP publishing.
- Game writing: `prose-text/1` texts, game-mode verifiers, the `/texts` view and the consumer kit.
- Wiki publishing: each pressed universe's wiki (site repo `Prose.Wiki.<NAME>`, GLMZ first) and the MindAttic docs
  wiki (`tools/wiki/md2wiki.py`).
- The books themselves: GLMZ Season 1 and beyond, the non-canon GLMZ collections, and the SCRY, GOSPEL and
  NONFICTION universes.

### 2.2 Never in the product
- **Hosting Prose anywhere** (Azure, App Service, a hosted Hub with a login, a Hetzner database or scheduler): Prose
  is local-only by author decision (2026-08-23); Azure is decommissioned (MAT-T297) and the Hetzner moves were closed
  wont-do (PRS-T1126–T1131, MAT-T221).
- **LLM judges, votes, 0-100 score gates and persona review panels**: factory Law 7 and SS-LAW-17. Checks are
  deterministic or judge one concrete contradiction against its prose.
- **Autonomous prose rewrites** and the "Surprise Me" pipeline (RFC 0009, deleted 2026-08-13): prose changes only in
  session, through the workbench and splice doors.
- **The Blazor Server UIs** (deleted 2026-08-13): the Writer is a WebView2 window over the Hub.
- **The structural blueprint system** (SS-DISC-002, RFC 0003 draft): retired; the book is its beats.
- **A read-gate override**: export only what has been read as it stands (Law 9).
- **Raw SQL against the canon**: every read and write goes through the Hub (data law 6).
- **Open-ended bug hunts**: real bugs are filed one by one as fix tickets.
- **A KDP republish as part of canon work**: KDP exports are the author's decision (PRS-T792).

## 3. Users and roles
- **The author (owner)**: writes and edits by hand in the Writer, approves rulings, weaves and game texts, decides
  exports and KDP publishing, and signs off each milestone.
- **A Claude session (agent)**: works the factory through MCP or the CLI under work orders; drafts but never approves.
- **A consuming app** (GridGame, Unreal.Eve, SpaceGod, ExperimentEve): reads and writes a universe through Universe
  Interchange, and pulls approved texts through the consumer kit.
- **A reader**: reads the books on a universe wiki, as exports, or on Amazon.
- **Scheduled jobs**: the wiki sync (`Prose.GLMZ.Wiki.Sync`) and the docs-wiki sync (`sync-docs-wiki.ps1`).

## 4. Requirements
Status is **built** (closed ticket, with evidence) or the milestone that delivers it: **MS-22** (active, Prose 1.0),
**MS-107** (Prose 2.0) or **MS-108** (Prose 3.0, the finished product). Acceptance lines are Given/When/Then.

### E1. Canon store — PRS-T1301 — built
One SQL Server canon per universe, shared with other apps.

#### F1.1 Universe-scoped canon database — PRS-T1302 — built
- **S1.1.1 Fail-closed universe scope** — PRS-T1303 — built. As an author, I want every command scoped to one
  universe and refused without one, so that one universe never leaks into another.
  Given no `--universe` and no `PROSE_UNIVERSE`, when a content command runs, then it is refused.
  Evidence: `IUniverseContext` query filter; PRS-T105, PRS-T909, PRS-T914.
- **S1.1.2 Books as versioned node trees** — PRS-T1304 — built. As an author, I want a book stored as nodes over
  beats with full temporal history, so that every edit can be rewound.
  Given an edited beat, when `FOR SYSTEM_TIME ALL` is read, then every prior text is there. Evidence: PRS-T254.
- **S1.1.3 Entities, edges and state ledger** — PRS-T1305 — built. As an author, I want entities with embeddings,
  story-time edges and an append-only state ledger, so that I can ask what is true at any beat.
  Given a beat, when `--world-state --beat` runs, then only edges valid at that story time show.
  Evidence: `WorldStateAtBeatService`.
- **S1.1.4 Rename, merge and alias entities** — PRS-T1306 — built. As an author, I want to rename, merge and alias
  entities and keep glossaries, so that one fact has one name everywhere.
  Given two records for one character, when `--merge-entity` runs, then mentions and edges point at the survivor.
  Evidence: PRS-T1029, PRS-T874.

#### F1.2 Universe Interchange — PRS-T1307 — built
- **S1.2.1 Import, export and sync universes** — PRS-T1308 — built. As a consuming app, I want to import, export
  and sync a universe file idempotently, so that my world and Prose canon stay one.
  Given the same file imported twice, when the second import runs, then nothing changes; given `--replace`, dropped
  entities are retired. Evidence: PRS-T916, PRS-T920, PRS-T301.
- **S1.2.2 Outbox to consumer sessions** — PRS-T1309 — built. As a consuming app, I want an outbox of one-line
  messages, so that my session learns what changed.
  Given a batched push, when it finishes, then one outbox notice is queued for the consumer. Evidence: `/api/outbox`.
- **S1.2.3 Scenes and barks on demand** — PRS-T1310 — built. As a consuming app, I want a canon-grounded scene or bark
  export without a book row, so that a game can use Prose words.
  Given a universe, when `--barks-export` runs, then every single-speaker beat is emitted with speaker and context.

#### F1.3 Corobs store — PRS-T1311 — built
- **S1.3.1 Corobs proximity store** — PRS-T1312 — built. As an author, I want an opt-in Corobs store with miners and
  a bench against the edge graph, so that its value is measured before it is relied on.
  Given `--corobs disable`, when the engine runs, then nothing reads Corobs. Evidence: db315e919, 4a91a1f65.

### E2. Hub and front doors — PRS-T1313 — built
#### F2.1 The Hub and its thin clients — PRS-T1314 — built
- **S2.1.1 Hub owns the database** — PRS-T1315 — built. As an author, I want one Hub to own all reads and writes with a
  fail-closed health check, so that nothing edits canon behind its back.
  Given SQL is unreachable, when `/api/health` is called, then it returns 503 and the CLI and MCP refuse to start.
  Evidence: `HubGate.EnsureReachableOrExit`; PRS-T1289.
- **S2.1.2 The prose command** — PRS-T1316 — built. As an author or agent, I want every engine capability as a CLI
  command that forwards to the Hub, so that it can be scripted.
  Given `prose --export-commands`, when it runs, then `docs/CLI_COMMANDS.md` lists every command. Evidence: about 290.
- **S2.1.3 The MCP server** — PRS-T1317 — built. As a Claude session, I want MCP tools over the same Hub, so that I
  can read and write canon, beats and orders.
  Given a tool call, when it runs, then it forwards to `/api/mcp-invoke` with my universe. Evidence: 318 tools.

#### F2.2 Desktop apps — PRS-T1318 — built
- **S2.2.1 The Writer** — PRS-T1319 — built. As an author, I want a desktop editor with book, reader, canon and texts
  views, so that I can edit prose by hand.
  Given the Hub is down, when Writer.exe starts, then it starts the Hub and opens `/writer`. Evidence: PRS-T368.
- **S2.2.2 The Launcher** — PRS-T1320 — built. As an author, I want one picker that opens the Writer or KdpPublish,
  so that I never start pieces by hand. Given a choice, when picked, then the Hub is started first if needed.
  Evidence: PRS-T7, f506f9cb7.
- **S2.2.3 Observability dashboard** — PRS-T1321 — built. As an author, I want a live dashboard of beats, logs, graphs
  and context-memory runs, so that I can see what the engine is doing. Given the Hub, when `/app` opens, then updates
  arrive over SignalR. Evidence: PRS-T370, PRS-T371.

#### F2.3 Model access and generation — PRS-T1322 — built
- **S2.3.1 Provider fallback chain** — PRS-T1323 — built. As an author, I want model calls to fall back through a
  provider chain and be logged with cost, so that one dead key never stops work. Given the first provider fails, when
  a call runs, then the next is tried and both hops are in `LlmCallHistories`.
- **S2.3.2 Standalone provider CLI** — PRS-T1324 — built. As an agent, I want `prose-llm` to reach a model with no Core
  or database, so that a model is reachable when Prose is down. Given no Hub, when `prose-llm --provider` runs, then it
  answers.
- **S2.3.3 Canon-grounded generation** — PRS-T1325 — built. As an author, I want a beat or scene drafted from canon on
  request, never rewritten on its own, so that drafts stay grounded and in my control. Given `--expand-beat`, when it
  runs, then `ProseWriterRouter` assembles the canon context; no service rewrites finished prose unasked.

### E3. The Novel Factory — PRS-T1326 — built
#### F3.1 Stations, orders and rulings — PRS-T1327 — built
- **S3.1.1 Computed stations** — PRS-T1328 — built. As an author, I want each chapter and book to show which station
  passes, so that done is computed, not claimed. Given a book, when `prose --factory status` runs, then F1-F7 and A
  show pass or the first failing reason. Evidence: Bushido Coda pressed (V73).
- **S3.1.2 Work orders and rulings** — PRS-T1329 — built. As an author, I want decisions recorded as rulings and work
  driven by orders, so that the next session starts from real state. Given a decision, when it is made, then it is a
  ruling with read-back.
- **S3.1.3 Factory sessions** — PRS-T1330 — built. As an author, I want each session recorded with an end summary
  citing its rulings and orders, so that nothing is decided off the record. Given `--session end`, when it runs, then
  the summary is stored.

#### F3.2 Reading and editing — PRS-T1331 — built
- **S3.2.1 The read gate** — PRS-T1332 — built. As an author, I want export refused while any beat is unread as it
  stands, so that no unread book ships. Given an edited beat, when export runs, then it is refused until the beat is
  re-read. Evidence: PRS-T1075, 6fb70e021.
- **S3.2.2 Exact-text splices** — PRS-T1333 — built. As an author, I want all-or-nothing exact-text replacements, dry
  run first, so that repairs never corrupt prose. Given a docket with one miss, when `--apply` runs, then nothing
  changes. Evidence: `BeatSpliceTests`.
- **S3.2.3 Read notes** — PRS-T1334 — built. As an author, I want defects filed during a read and resolved later, so
  that a read leaves a worklist. Given an open defect note, when F6 is checked, then it fails.
- **S3.2.4 Clone, archive and restore** — PRS-T1335 — built. As an author, I want to clone, archive and restore books,
  so that a rebuild never risks the original. Given `--clone-book --draft`, when it runs, then the original is frozen.

#### F3.3 Capture and verification — PRS-T1336 — built
- **S3.3.1 Entity capture** — PRS-T1337 — built. As an author, I want names tagged to entities with contribution lines
  and descriptions, so that the world records what each beat says. Given an untagged known name, when F4 is checked,
  then it fails. Evidence: PRS-T1158, PRS-T1162, PRS-T1239.
- **S3.3.2 Entity verification** — PRS-T1338 — built. As an author, I want every tagged entity verified at its current
  version, so that records match the prose. Given a changed entity, when F1 is checked, then it is red until
  `--verify-entity commit`. Evidence: PRS-T1214.

### E4. Quality instruments — PRS-T1339 — built
#### F4.1 Checks that stay on — PRS-T1340 — built
- **S4.1.1 Logic sweep** — PRS-T1341 — built. As an author, I want a six-dimension logic sweep with convergence and a
  blast-radius sweep on save, so that causality and timeline breaks surface. Given an unchanged book, when
  `--until-dry` runs, then the round is skipped at no cost.
- **S4.1.2 Ledger adjudication** — PRS-T1342 — built. As an author, I want fact-ledger contradictions judged against
  their prose, so that continuity errors are caught. Given "fifty" and "50", when adjudicated, then they are one claim.
- **S4.1.3 Prose linter** — PRS-T1343 — built. As an author, I want echo words and crutch phrases flagged
  deterministically, so that style checks cost nothing. Given a book, when `--lint-prose` runs, then no model is called.
- **S4.1.4 Text integrity** — PRS-T1344 — built. As an author, I want corrupted characters found and the unambiguous
  ones fixed, so that exports never carry mojibake. Given U+FFFD before a digit, when `--fix` runs, then it becomes Φ.
  Evidence: PRS-T1006, PRS-T1007.
- **S4.1.5 Graph health and world state** — PRS-T1345 — built. As an author, I want orphaned and weakly linked
  entities reported, so that the canon graph stays connected. Given `--used-in-prose-only`, when it runs, then only
  entities in prose are reported. Evidence: PRS-T264, PRS-T305.
- **S4.1.6 Narrative obligations** — PRS-T1346 — built. As an author, I want plants, payoffs and open obligations
  tracked, so that the story's promises are kept. Given a plant with no payoff, when the registry is read, then it is
  listed open (RFC 0013).

#### F4.2 Findings and instrument audit — PRS-T1347 — built
- **S4.2.1 Findings inbox** — PRS-T1348 — built. As an author, I want every finding in one inbox with per-instrument
  applied counts, so that I see which checks help. Given `--findings stats --by-instrument`, then counts show.
- **S4.2.2 Instruments earn their way back** — PRS-T1349 — built. As an author, I want instruments that never helped
  switched off but intact, so that they return only on evidence. Given a deactivated command, when it is called, then
  the CLI explains why (RFC 0014).

### E5. Export and publishing — PRS-T1350 — built
#### F5.1 Book export — PRS-T1351 — built
- **S5.1.1 Export a book** — PRS-T1352 — built. As an author, I want a read book exported to docx, EPUB, PDF and text
  at its fingerprint, so that pressed means a real file. Given a fully read book, when `--export-node` runs, then all
  four files and the metadata are written and F7 passes.
- **S5.1.2 Book report** — PRS-T1353 — built. As an author, I want a deterministic findings and decision-log report per
  book, so that its quality history travels with it. Given `--export-book-report`, then the report lands in the book's
  export folder.
- **S5.1.3 Audiobook** — PRS-T1354 — built. As an author, I want a whole book rendered to one audiobook, so that
  station A can pass. Given `--publish-audiobook`, when it runs, then one mp3 at the current fingerprint exists.

#### F5.2 KDP publishing — PRS-T1355 — built
- **S5.2.1 KDP store** — PRS-T1356 — built. As an author, I want each book's KDP manifest, status and store URL kept,
  so that the wiki and I know what is live. Evidence: PRS-T291, PRS-T1060, PRS-T1063.
- **S5.2.2 KDP operator** — PRS-T1357 — built. As an author, I want the KDP site driven to publish and republish, so
  that I do not click through it by hand. Given a manifest, when KdpPublish runs, then the operator fills KDP's pages.
  Known bugs: PRS-T1059, PRS-T1065 (MS-22).

### E6. Game writing — PRS-T1358 — built
#### F6.1 Game texts and the conduit — PRS-T1359 — built
- **S6.1.1 Versioned game texts** — PRS-T1360 — built. As a game author, I want conversations, crawls, barks, quests,
  books and glossary terms as versioned texts placed by context, so that a game's words live beside its canon. Given a
  changed context, when saved, then it is a new version. Evidence: PRS-T919, PRS-T923.
- **S6.1.2 Author-only approval** — PRS-T1361 — built. As the author, I want only me to approve and publish texts, one
  or a whole kind with a dry run, so that agents only draft. Given an MCP session, when it tries to approve, then there
  is no tool for it. Evidence: PRS-T918.
- **S6.1.3 Game-mode verifiers** — PRS-T1362 — built. As a game author, I want canon, continuity, obligation, voice,
  branch and bark checks on every draft and approval, so that problems show before approval. Evidence: a62f902fd.
- **S6.1.4 Texts view in the Writer** — PRS-T1363 — built. As the author, I want a `/texts` view with the approval
  queue and findings, so that I work the queue in one place. Evidence: e9a7ccbb4.
- **S6.1.5 Consumer kit** — PRS-T1364 — built. As a game repo, I want one kit to validate, push, pull, apply and check
  status, so that every game joins the conduit the same way. Evidence: `consumer-kit/kit.py`; PRS-T923–T925.

### E7. Wiki and docs publishing — PRS-T1365 — built
#### F7.1 Universe wiki sync — PRS-T1366 — built
- **S7.1.1 Sync on change** — PRS-T1367 — built. As a reader, I want the wiki to carry every entity, relationship and
  canon book, synced when canon changes, so that the wiki is the definitive place to read GLMZ. Given a canon change,
  when the Scheduler job runs, then the wiki pages update. Evidence: PRS-T1022, PRS-T1076.
- **S7.1.2 Book pages with store links** — PRS-T1368 — built. As a reader, I want each book page with chapters, cover,
  downloads and its Amazon link. Evidence: PRS-T1057, PRS-T1058, PRS-T1072.
- **S7.1.3 Reconciliation report** — PRS-T1369 — built. As the author, I want proposals, one-sided relations and lonely
  entries reported, so that canon gaps are visible. Evidence: 2491f7612.

#### F7.2 MindAttic docs wiki — PRS-T1370 — built
- **S7.2.1 Publish repo docs to the wiki** — PRS-T1371 — built. As anyone reading MindAttic docs, I want every repo's
  `docs/` published as a page tree with categories, so that one wiki is searchable. Evidence: PRS-T1294, PRS-T1296,
  PRS-T1299, PRS-T1300.
- **S7.2.2 Brochure and pointer README** — PRS-T1372 — built. As a visitor, I want a brochure Page and a README that
  points to the wiki. Evidence: PRS-T1295, PRS-T1297.

### E8. Prose runs locally on the shared platform — PRS-T1272 — MS-22
Prose runs entirely on this machine and takes every shared service from the platform repo that owns it.
#### F8.1 Runs with no cloud dependency — PRS-T1276 — MS-22
- **PRS-T1136** Delete `azure-deploy.yml`, point `scripts/gspl_db.ps1` at the local Prose database, drop Azure code.
- **PRS-T1408** Audio and files go through MindAttic.Storage's local-disk store; the Azure Blob audio stores and the
  Azure.Storage.Blobs, Azure.Identity and MindAttic.Storage.Azure references are gone.
- **PRS-T1286** `docs/overview.md`, `src/README.md` and the other docs describe the local database (requires T1136, T1408).
  Acceptance: given a fresh clone, when the docs are followed, then no step mentions Azure or `az login`.
#### F8.2 Installs from the shared run menu — PRS-T1277 — MS-22
- **PRS-T1133** `.agent/publish.json`/`run.json` deploy Hub, Writer, Launcher to one flat Release copy at `<Release folder>\Prose\`
  (absorbs PRS-T1135: a Writer redeploy never stops the Hub; a Hub run from the repo never fights the deployed one).
- **PRS-T1134** Apps find sibling exes relative to their own folder. **PRS-T1174** Delete the old deploys outside the Release folder
  (requires T1133, T1134).
#### F8.3 Uses the platform's shared services — PRS-T1406 — MS-22
- **PRS-T1405** Every model call goes through MindAttic.Legion with Vault keys (requires Legion's M.LEGN-T130).
- **PRS-T1407** Logging goes through MindAttic.Log instead of Serilog file sinks and Prose's own log store.
  Acceptance: given Prose running, when it logs, then the entries land in MindAttic.Log and no Prose-owned log file
  or table is written.

### E9. Every Season 1 book fully catalogued — PRS-T1273 — MS-22
#### F9.1 Every book's contributions recorded — PRS-T1279 — MS-22 (absorbs PRS-T1280)
- **S9.1.1 Iron & Silk** — PRS-T1210 (units PRS-T1215–T1228). **S9.1.2 Between the Lines** — PRS-T1155 (PRS-T1263,
  T1264). **S9.1.3 It Came From Iowa** — PRS-T1156 (PRS-T1266–T1270). **PRS-T1167** Pieces F1 recheck.
- One story per remaining book, split into chapter units when the queue reaches it: PRS-T1137 (Babineaux's Guide),
  T1138 (Pixel), T1139 (Magenta & Gunmetal), T1140 (Crimson & Chrome), T1141 (The Cabal), T1142 (Wells), T1143
  (Steppin' Razor), T1144 (The Way Down), T1145 (The Way Up), T1146 (Sparrow), T1147 (Neon & Rust), T1148
  (Testament), T1149 (The Long Cut), T1150 (Attendance), T1151 (Critical Mass), T1152 (Read the Room), T1153
  (Underclan), T1154 (Fenris). **PRS-T911** Living-world vignettes for books without a campaign.
  Acceptance: given each book, when `prose --factory status` runs, then F1-F6 pass in every chapter.
#### F9.2 Entity tags trustworthy — PRS-T1281 — MS-22
- **PRS-T1260** No false positives on common-word aliases. **PRS-T1168** Re-tag the ten books with untagged
  mentions. **PRS-T1186** Restate Vultures at the Door's stale Descriptions. **PRS-T1261** Ezra Vance's pronouns
  (owner's call).

### E10. Season 1 canon consistent — PRS-T1274 — MS-22
#### F10.1 Approved weaves applied — PRS-T1282 — MS-22
- **S10.1.1 The approved weave finished** — PRS-T1188, with PRS-T1189 (contradictions, Boiler, restamps; biomass #3
  is the owner's call). Staged canon scripts run with read-back: PRS-T1111, PRS-T1113, PRS-T1117.
#### F10.2 Canon errors corrected — PRS-T1283 — MS-22
- **PRS-T983** "an AI cabal" and the Null Crow in the docs. **PRS-T1185** The stray "Wait, actually -" in LUKE.
  **PRS-T1125** Drop the SpaceGod shared-universe link from `docs/universes/GLMZ.md`.

### E11. Season 1 pressed and published — PRS-T1275 — MS-22
#### F11.1 Every book re-read and exported — PRS-T1284 — MS-22
- **S11.1.1 Final honest re-read** — PRS-T77 (PRS-T1085 books 1-8, T1086 9-16, T1087 17-23): F5 re-read, F1
  recommit, F7 export at a new version; requires F9.1, F9.2, F10.1 and F10.2. **PRS-T792** Owner signoff and KDP
  decision (requires PRS-T1287).
#### F11.2 Wiki in step with Season 1 — PRS-T1285 — MS-22
- **PRS-T1287** Final sync against the local Hub (requires PRS-T77); the wiki carries every Season 1 export. The wiki
  repo's part is epic GW-T6 in `Prose.Wiki.GLMZ`.
#### F11.3 Kindle operator handles KDP pages — PRS-T1409 — MS-22
- **PRS-T1059** The KDP operator ticks custom (React) checkboxes. **PRS-T1065** KDP page status reads popover modals.
  KdpPublish's KP-T52 requires PRS-T1059. Acceptance: given a new KDP listing, when the operator runs, then the
  Content step passes without hand finishing.

### E12. GLMZ beyond Season 1 — PRS-T1373 — MS-107
#### F12.1 New lore pillars — PRS-T1374 — MS-107
- **S12.1.1 Schism passages** — PRS-T1375. As a GLMZ reader, I want the Schism told in the books that need it.
  Given each affected book, when re-pressed, then its Schism passages pass F5/F1.
- **S12.1.2 Bestiary overhaul** — PRS-T1376. As a GLMZ reader, I want creatures consistent across books. Given the
  bestiary entities, when verified, then every book's mentions match them.
- **S12.1.3 KTFOW background woven in** — PRS-T1377. As a GLMZ reader, I want the KTFOW background present where it
  belongs. Given an affected book, when re-pressed, then the woven beats are read and verified.
#### F12.2 Canon-wide sweeps — PRS-T1378 — MS-107
- **S12.2.1 Terminology sweeps** — PRS-T1379. As the author, I want the Veiled Ones/Sojourner rename, imperial-first
  measurement and AI-to-SI terms applied in every book. Given the deprecated-noun registry, when scanned, then no hits.
- **S12.2.2 Book-report pass** — PRS-T1380. As the author, I want a book report for every canon book. Given each book,
  when exported, then its report exists.
#### F12.3 Non-canon GLMZ collections — PRS-T1381 — MS-107
- **S12.3.1 Collections through the factory** — PRS-T1382. As the author, I want The Voice You Trust and GLMZ Stories
  Vol. 1 pressed. Given each, when `--factory status` runs, then F1-F7 pass.

### E13. Games served by the conduit — PRS-T1388 — MS-107
#### F13.1 Game-text kinds for consumers — PRS-T1389 — MS-107
- **S13.1.1 Requested game-text kinds** — PRS-T1390. As a game repo, I want the game-text kinds GridGame and SpaceGod
  asked for (was PRS-T917), so that their remaining player-facing words come from Prose. Given a new kind, when the kit
  validates a draft of it, then it passes and the verifiers run on it.
#### F13.2 Prose 2.0 polish and release — PRS-T1399 — MS-107
- **S13.2.1 Prose 2.0 docs current** — PRS-T1400. Given 2.0 built, when docs are read, then they describe it, with the
  CLI and MCP references regenerated.
- **S13.2.2 Owner sign-off 2.0** — PRS-T1401 (owner-only).

### E14. Other universes pressed — PRS-T1383 — MS-108
#### F14.1 Universe campaigns — PRS-T1384 — MS-108
- **S14.1.1 SCRY campaign** — PRS-T1385. **S14.1.2 GOSPEL campaign** — PRS-T1386. **S14.1.3 NONFICTION campaign** —
  PRS-T1387. As the author, I want each universe's books taken through the factory, so that they can be published.
  Given each book, when `--factory status` runs, then F1-F7 pass.

### E15. Every pressed universe published and readable — PRS-T1394 — MS-108
#### F15.1 Multi-universe wikis — PRS-T1391 — MS-108
- **S15.1.1 Sync a second universe wiki** — PRS-T1392. As a reader of another universe, I want its wiki synced from
  Prose like GLMZ. Given `new-universe-wiki.ps1 <NAME>`, when the sync runs, then its pages answer live.
- **S15.1.2 Clear the reconciliation backlog** — PRS-T1393. Given the reconcile report, when it runs, then the 149
  proposals, 354 one-sided relationships and 7,932 lonely entries are worked to zero or ruled acceptable.
#### F15.2 Editions easy to find and read — PRS-T1395 — MS-108
- **S15.2.1 Export folder layout** — PRS-T1397 (per universe, book and version). **S15.2.2 Exports on the web** —
  PRS-T1398 (published exports downloadable).
#### F15.3 Prose 3.0 polish and release — PRS-T1402 — MS-108
- **S15.3.1 Quiet Hub** — PRS-T1396 (fit and finish: tray icon, no console). **S15.3.2 Prose 3.0 docs current** —
  PRS-T1403. **S15.3.3 Owner sign-off 3.0** — PRS-T1404 (owner-only). Requires F14.1, F15.1 and F15.2.
- The wiki repo's part of MS-108 is epic GW-T23 (the GLMZ wiki at glmz.mindattic.com).

### Added by MAT-T477 (owner stories and cross-repo links)
- **T PRS-T1410 Speech and video through Legion** (feature PRS-T1406): requires Legion's M.LEGN-T138.
- **S PRS-T1411 GLMZ wiki uses the shared wiki engine** (feature PRS-T1406): requires MindAttic.Docs.Wiki DW-T12; tools/wiki becomes a thin caller.

### Filed after this spec was written (MAT-T478)
Open tickets filed after the last spec pass, listed under their parent until the spec tree is rendered from the plan (M.TIX-T535).
- Under **PRS-T77** 
  - PRS-T1086 (task) Read and fix books 9-16
  - PRS-T1087 (task) Read and fix books 17-23
- Under **PRS-T1279** Every book's contributions recorded
  - PRS-T1138 (story) PXL
  - PRS-T1139 (story) MxG
  - PRS-T1140 (story) CxC
  - PRS-T1141 (story) CYB3
  - PRS-T1142 (story) CYB2
  - PRS-T1143 (story) SRZR
  - PRS-T1144 (story) TWD
  - PRS-T1145 (story) TWU
  - PRS-T1146 (story) SPRW
  - PRS-T1147 (story) NxR
- Under **PRS-T1279** Every book's contributions recorded
  - PRS-T1148 (story) TEST
  - PRS-T1149 (story) TLC
  - PRS-T1150 (story) ATTE
  - PRS-T1151 (story) CRIT
  - PRS-T1152 (story) RTR
  - PRS-T1153 (story) UNDR
  - PRS-T1154 (story) FNRS
- Under **PRS-T1210** 
  - PRS-T1216 (task) IxS contributions IxS unit 2
  - PRS-T1217 (task) IxS contributions IxS unit 3
  - PRS-T1218 (task) IxS contributions IxS unit 4
  - PRS-T1219 (task) IxS contributions IxS unit 5
  - PRS-T1220 (task) IxS contributions IxS unit 6
- Under **PRS-T1210** 
  - PRS-T1221 (task) IxS contributions IxS unit 7
  - PRS-T1222 (task) IxS contributions IxS unit 8
  - PRS-T1223 (task) IxS contributions IxS unit 9
  - PRS-T1224 (task) IxS contributions IxS unit 10
  - PRS-T1225 (task) IxS contributions IxS unit 11
  - PRS-T1226 (task) IxS contributions IxS unit 12
  - PRS-T1227 (task) IxS contributions IxS unit 13
  - PRS-T1228 (task) IxS contributions IxS unit 14
- Under **PRS-T1155** BTL
  - PRS-T1264 (task) BTL contributions campaign, beats 17-24 of Between the Lines (slug between-the-l
- Under **PRS-T1156** ICFI
  - PRS-T1267 (task) ICFI chapters 6-7
  - PRS-T1268 (task) ICFI chapters 8-9
  - PRS-T1269 (task) ICFI chapters 10-11
- Under **PRS-T1156** ICFI
  - PRS-T1270 (task) ICFI chapter 12

## 5. Non-functional requirements
- Windows only; .NET 10; WPF + WebView2 desktop apps; PowerShell scripts.
- One local SQL Server `Prose` database, reached only through the Hub on `127.0.0.1:5900`; temporal tables on canon.
- Universe scoping fails closed; checks are deterministic unless they judge one contradiction against its prose.
- Secrets come only from MindAttic.Vault (Prose's app-scoped key assignments there); never env variables, app config
  or the repo (Vault epic M.VALT-T200 removes the env-variable fallback).
- Builds are verified with `dotnet build src\Prose.slnx`; NUnit tests run only on the owner's request.

## 6. Interfaces and dependencies
- **Uses, by concern (`docs/ECOSYSTEM.md` §2.1):** credentials and settings — MindAttic.Vault; LLM calls —
  MindAttic.Legion (PRS-T1405 moves Prose's remaining own clients onto it); logging — MindAttic.Log (PRS-T1407 retires
  Serilog and Prose's own log store); files and audio — MindAttic.Storage, local disk (PRS-T1408); documents —
  MindAttic.Export; sign-in — MindAttic.Authentication; UI controls — MindAttic.Components.Wpf; shipping — the shared
  run menu (F8.2); shared object model — Corobs. Outside services: ElevenLabs (speech) and the LLM providers
  through Legion, QuestPDF, MediaWiki at mindattic.com.
- **Not yet owned by a platform repo:** speech and video generation (ElevenLabs, Sora clients) and log search with
  issue grouping; they stay in Prose until a platform story owns them.
- **Used by:** Prose.Wiki.GLMZ (the site), KdpPublish (the KDP operator and store), GridGame, Unreal.Eve, SpaceGod and
  ExperimentEve (Universe Interchange and the conduit), MindAttic.Docs (md2wiki publishing).
- **Contracts:** `docs/schemas/universe.schema.json`, `prose-text/1` (`docs/CONDUIT.md`), the outbox, `/api/*`.

## 7. Release sequence
1. **MS-22 Prose 1.0: GLMZ Season 1 pressed on a local engine** (active): E8, E9, E10, E11, and Prose.Wiki.GLMZ GW-T6.
2. **MS-107 Prose 2.0: GLMZ complete, games served** (planned): E12, E13; ends with F13.2 polish and release.
3. **MS-108 Prose 3.0: every universe pressed with its wiki** (planned, the finished product): E14, E15 and
   Prose.Wiki.GLMZ GW-T23; ends with F15.3 polish and release.

## 8. Change log
| Date | Change to scope | Ticket |
|---|---|---|
| 2026-11-30 | Specification written from the overview, RELEASE, RFCs, code and the ticket history; built E1-E7 recorded; MS-107 and MS-108 planned from the charter's deferrals | MAT-T362 |
| 2026-11-30 | MAT-T462 single-source pass: 13 renamed (epics E8-E11, E15 and their features to outcomes and capabilities), 2 buckets dissolved (PRS-T1278 into F8.3/F9.2/F11.3; PRS-T1280 merged into F9.1), 22 requires added (2 cross-repo: PRS-T1405 on Legion; KP-T52, GW-T11, GW-T23 and KdpPublish now wait on Prose), 3 platform re-points (Legion, MindAttic.Log, MindAttic.Storage); Quiet Hub moved into 3.0 polish | MAT-T468 |
| 2026-11-30 | MAT-T477 owner story for Legion media and the shared wiki engine | MAT-T477 |

Open owner calls (not product decisions the docs settle): PRS-T1261 (Ezra Vance's pronouns), PRS-T1189's biomass #3,
GW-T10 (Season 1 canon list). RFC 0009 (cost-tiered engine) and RFC 0011 (context-aware verification roadmap) are
drafts that predate the factory; nothing here builds them, and the owner may retire them.
| 2026-11-30 | MAT-T478 spec drift repaired: 12 open tickets filed after the spec listed in section 4 | MAT-T478 |


## 9. Electron app (PRS-T1541)

Epic PRS-T1541 gives Prose one Electron desktop app, `src/Prose.Electron` (Prose.Electron.exe), over the Prose Hub. Its windows are Launcher (home), Writer, Codex and Observer, at parity or better with Prose.Launcher, Prose.Writer, the Hub's Blazor UIs and the deleted Codex. The Hub is the UiHost (it adds MindAttic.Components.Electron.Host; there is no Prose.UiHost process) and keeps outliving the UI. Because the Hub is a web host it also serves a browser build of the same renderer at `/ui`. Shape: MindAttic.Components `docs/electron/ARCHITECTURE.md`. Owner call (MAT-T587): the future state of every application with a UI is Electron; the old UIs stay until the owner retires them, and Electron becomes the default only after the recorded parity check (PRS-T1675). Verification is build-only (`dotnet build src\Prose.slnx`, `npm run build` in `src/Prose.Electron`); no tests are run by the tickets.

### 9.1 Features and stories
| Feature | Stories |
|---|---|
| PRS-T1542 Hub serves the Bridge | PRS-T1543 UI services live in Core (the WriterUi and ObserverUi services moved into `src/Prose.Core/Ui`; the Razor libraries keep only Razor, CSS, JS and DI wiring); PRS-T1547 Hub hosts the Electron Bridge (loopback socket, token, `%LOCALAPPDATA%/MindAttic/Prose/uihost.json`, method contract, state snapshot and patches, observability events); PRS-T1551 this spec section |
| PRS-T1552 Prose Electron app scaffold | PRS-T1553 Prose app shell; PRS-T1557 Browser build on the Hub (`/ui`) |
| PRS-T1559 Launcher window in Electron | PRS-T1560 Launcher window |
| PRS-T1563 Writer window in Electron | PRS-T1564 Book and beat navigation; PRS-T1567 Beat editor and saving; PRS-T1572 Find, context menu and entity links; PRS-T1575 Discuss panel; PRS-T1579 Findings and obligations panels; PRS-T1581 Read aloud and dictation; PRS-T1584 Read mode; PRS-T1586 Writer settings |
| PRS-T1588 Observer window in Electron | PRS-T1589 Observer dashboard; PRS-T1592 Logs tab; PRS-T1594 DCM-Viz tab; PRS-T1596 Beats tab; PRS-T1598 Repositories tab; PRS-T1600 Beat archive tab; PRS-T1602 Context stacks tab |
| PRS-T1604 Codex canon browser | PRS-T1605 Repository board and lists; PRS-T1608 Entity page; PRS-T1612 Codex search; PRS-T1614 Game texts review |
| PRS-T1618 Codex canon analysis | PRS-T1619 Ask canon; PRS-T1621 Continuity; PRS-T1624 Timeline; PRS-T1627 Truth table; PRS-T1629 Entity coverage; PRS-T1631 World health; PRS-T1633 Data integrity; PRS-T1635 Character pipeline; PRS-T1637 Voice harvest log |
| PRS-T1639 Codex visualisations | PRS-T1640 World graph 2D; PRS-T1643 World graph 3D; PRS-T1645 Map; PRS-T1648 Heritage heatmap; PRS-T1650 System atlas; PRS-T1652 Architecture; PRS-T1654 Schema |
| PRS-T1656 Codex upkeep tools | PRS-T1657 Canon fixers; PRS-T1659 Episode survey inbox |
| PRS-T1661 KDP uploads page | PRS-T1662 KDP uploads page (KdpFilePicker is a headless UI Automation console helper, not a WPF app; the page supervises it and shows its watch) |
| PRS-T1665 Prose desktop integration | PRS-T1666 Runs as one Windows app; PRS-T1668 Hub tray opens the Electron app |
| PRS-T1671 Prose Electron build and release | PRS-T1672 Electron installs beside the old apps |
| PRS-T1675 Prose Electron parity and default | PRS-T1676 Parity is documented and checked; PRS-T1678 Electron is the default |

### 9.2 Codex page-by-page disposition
The Codex was the Blazor app `v3/Prose.Codex` (deleted in ed22bd4f6, 2026-08-13; pages read with `git show ed22bd4f6^:<path>`). "Moves" means the page is rebuilt in the Electron codex window; "stays" means the existing Hub Razor page keeps running unchanged beside it; "retired" means it is not rebuilt, by design.

| Codex page or area | Disposition | Ticket |
|---|---|---|
| Home, CategoryBoard (`/`, `/board/{slug}`) | Moves: repository board | PRS-T1605 |
| 28 per-type dictionary pages (`/characters`, `/corps`, `/factions`, `/places`, `/technology`, `/species` and the rest) and RepoListing (`/repo/{Slug}`) | Moves: one generic list driven by RepositoryDefinitionService | PRS-T1605 |
| EntityDetail, EntityStub, DossierViewer (`/entity/{id}`, `/entity/stub/{slug}`, `/dossier/{id}`) | Moves: entity page with history and editing | PRS-T1608 |
| Search (`/search`) | Moves: Codex search | PRS-T1612 |
| Game texts (`/texts`, Hub TextsShell.razor over TextsUiService) | Moves into the codex window; `/texts` stays | PRS-T1614 |
| Writer Wiki (`/repo`, Hub WikiShell.razor over WikiService) | Moves into the codex window; `/repo` stays | PRS-T1605 |
| Ask canon, Continuity, Timeline, Truth table, Coverage, World health, Integrity, Character pipeline, Voice harvest log | Move: canon analysis, each over the Prose.Core service it used | PRS-T1619 to PRS-T1637 |
| World graph (2D and 3D) | Moves, over UniverseGraphService (WorldGraphService is gone); the Observer Graph2D and Graph3D tabs share it | PRS-T1640, PRS-T1643 |
| Map, Heritage heatmap, System atlas, Architecture | Move: visualisations | PRS-T1645 to PRS-T1652 |
| Schema graph | Moves, over the EF Core model of ProseDbContext (SchemaGraphService is gone) | PRS-T1654 |
| Utilities canon fixers | Move: canon fixers | PRS-T1657 |
| Inbox, SurveyEditor | Move: episode survey inbox | PRS-T1659 |
| DataRepair (`/data-repair`) | Retired: DataRepairService is gone | none |
| Utilities script runner | Retired: ScriptRunnerService is gone | none |
| Logging (`/logging`) | Retired as a page: it is the Observer Logs tab | PRS-T1592 |
| Settings (`/settings`) | Retired as a page: it is MindAttic Vault through Writer settings | PRS-T1586 |
| Login, Users, Profile, ChangePassword | Retired: the multi-user Azure-era accounts; the Hub is single-user and local | none |

### 9.3 Existing Hub Razor pages
| Page | Host | Disposition |
|---|---|---|
| `/writer` (WriterShell, BeatNavigator, ProseEditor, FindPanel, DiscussPanel, FindingsPanel, LedgerPanel, IntentStrip, SettingsPanel, MenuBar, ContextMenu and the dialogs) | Prose.WriterUi, shown by Writer.exe | Moves to the Electron Writer window (PRS-T1563); `/writer` and Writer.exe stay until retired |
| `/read` (ReadShell) | Prose.WriterUi | Moves to Electron read mode (PRS-T1584); `/read` stays |
| `/repo` (WikiShell), `/texts` (TextsShell) | Prose.WriterUi | Move into the codex window; both routes stay |
| `/app` (TabShell; Dashboard, Logs, DcmViz, Beats, Repositories, BeatArchive, Graph2D, Graph3D tabs) | Prose.ObserverUi | Move to the Electron Observer window (PRS-T1588) and the codex graphs; `/app` and `/` stay |
| Launcher.exe (ensures the Hub, starts the other apps) | Prose.Launcher | Moves to the Launcher window (PRS-T1559); Launcher.exe stays |

The old UIs are retired only by an owner call after PRS-T1675 records the parity check.
