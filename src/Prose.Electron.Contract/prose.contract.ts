import { defineContract, t } from '@mindattic/electron-bridge/contract';

// The Prose Electron contract (PRS-T1549, docs/SPEC.md section 9). One namespace per area: hub, writer and read
// here (writer and read over WriterService and ReadService in src/Prose.Core/Ui, PRS-T1681); wiki, texts, discuss,
// findings and ledger over WikiService, TextsUiService, DiscussionUiService, FindingsUiService and LedgerUiService
// (PRS-T1682); speech over SpeechUiService and ReadAloudUiService, observer over IObserverQueries, codex over
// EntityLookupService and kdp over KdpStore (PRS-T1683). Ids are GUID strings and times ISO 8601 UTC strings.
// launch is the exception: the desktop app's main process answers it on its own "desktop" backend
// (src/Prose.Electron/src/main/launch.ts, PRS-T1561), and the Hub refuses it.
// `npm run build` writes the C# into src/Prose.Hub/Bridge/Generated (Prose.Contract.g.cs records and constants,
// Prose.Methods.g.cs IProseMethods), which the Hub implements in Hosting/ProseBridgeMethods.cs.
// Framing, hello, tokens, snapshot/patch and resume are the kit's, not declared here.

const none = () => t.object({});

const id = (what: string) => t.string().describe(`${what} id (GUID).`);
const iso = () => t.string().describe('ISO 8601 UTC time.');
const done = t.object({ ok: t.boolean() }).describe('A call that returns nothing: ok is true once it is done.').named('ProseDone');

const writerOpenBeat = t
  .object({
    id: id('Beat'),
    chapterNodeId: id('Chapter node'),
    text: t.string(),
    updatedAt: iso().describe('The concurrency token writer.save expects back.'),
    version: t.integer(),
    number: t.integer(),
    description: t.nullable(t.string()),
    descriptionState: t.nullable(t.string()),
  })
  .describe('A beat open in the editor (WriterService.OpenBeat).')
  .named('WriterOpenBeat');

const writerMismatch = t
  .object({
    kind: t.string(),
    headline: t.string(),
    detail: t.nullable(t.string()),
    fork: t.array(t.string()),
  })
  .describe('A save-gate finding (Mismatch).')
  .named('WriterMismatch');

const beatAt = () => ({ bookNodeId: id('Book node'), chapterNodeId: id('Chapter node'), beatId: id('Beat') });

const readPage = t
  .object({
    beatId: id('Beat'),
    number: t.integer(),
    chapterTitle: t.nullable(t.string()),
    placeName: t.nullable(t.string()),
    text: t.string(),
  })
  .describe('One page of read mode (ReadService.Page).')
  .named('ReadPage');

const opt = <S extends Parameters<typeof t.nullable>[0]>(inner: S) => t.optional(t.nullable(inner));

// ── wiki (WikiService) ──
const wikiEntityPreview = t
  .object({
    id: id('Entity'),
    name: t.string(),
    type: t.string(),
    typeName: t.string().describe("The repository's display name (Character), not its slug."),
    status: t.string(),
    description: t.nullable(t.string()),
    aliases: t.array(t.string()),
    mentions: t.integer().describe('How many beats mention it, across the whole corpus.'),
  })
  .describe('The hover card for an entity chip (WikiService.EntityPreview).')
  .named('WikiEntityPreview');

const wikiEntityVersion = t
  .object({ sysStart: iso(), tables: t.array(t.string()) })
  .describe('One instant at which the entity changed, and which tables changed then (EntityVersion).')
  .named('WikiEntityVersion');

const wikiEntityPage = t
  .object({
    header: t
      .object({
        id: id('Entity'),
        type: t.string(),
        name: t.string(),
        slug: t.string(),
        status: t.string(),
        description: t.nullable(t.string()),
        grammarNote: t.nullable(t.string()),
        createdAt: iso(),
        modifiedAt: iso().describe('The concurrency token wiki.save expects back.'),
        universeId: id('Universe'),
        universeSlug: t.string(),
      })
      .named('WikiEntityHeader'),
    fields: t.record(t.nullable(t.string())).describe('The record flattened to field path and value.'),
    related: t.array(
      t
        .object({ id: id('Entity'), name: t.string(), type: t.string(), slug: t.string(), relation: t.nullable(t.string()), sentiment: t.string() })
        .named('WikiRelatedEntity'),
    ),
    appearances: t.array(
      t
        .object({ nodeTitle: t.string(), nodeSlug: t.string(), nodeId: id('Book node'), beatNumber: t.integer(), handle: t.string(), excerpt: t.string() })
        .named('WikiBeatMention'),
    ),
    versions: t.array(wikiEntityVersion),
    mentionCount: t.integer(),
    recordFound: t.boolean().describe('False when the entity has no stored record, or did not exist at asOf.'),
  })
  .describe('Everything one wiki page shows (WikiService.EntityPage).')
  .named('WikiEntityPage');

const wikiFieldChange = t
  .object({ field: t.string(), before: t.nullable(t.string()), after: t.nullable(t.string()), kind: t.enum(['added', 'removed', 'changed']).named('WikiFieldChangeKind') })
  .describe('One field-level difference between two versions (FieldChange).')
  .named('WikiFieldChange');

// ── texts (TextsUiService) ──
const textId = () => t.string().describe('Text id (its prose-text key id, not a GUID).');

const textsRow = t
  .object({
    id: textId(),
    kind: t.string(),
    key: t.string(),
    status: t.string(),
    version: t.integer(),
    liveVersion: t.nullable(t.integer()),
    draftVersion: t.nullable(t.integer()),
    title: t.string(),
    about: t.array(t.string()),
    speakers: t.array(t.string()),
    place: t.nullable(t.string()),
    order: t.nullable(t.number()),
    chapter: t.nullable(t.string()),
    openFindings: t.integer(),
    worstSeverity: t.nullable(t.string()),
  })
  .describe('One text in the browse list (TextsUiService.TextRow).')
  .named('TextsRow');

const textsFinding = t
  .object({ textId: textId(), version: t.integer(), family: t.string(), code: t.string(), category: t.string(), severity: t.string(), summary: t.string(), snippet: t.nullable(t.string()) })
  .describe('What a verifier found on one version of a text (ProseTextVerifier.TextFinding).')
  .named('TextsFinding');

const textsBulkItem = t
  .object({ id: textId(), kind: t.string(), key: t.string(), version: t.integer(), hash: t.string(), from: t.string(), to: t.string() })
  .named('TextsBulkItem');

const textsBulkResult = t
  .object({
    dryRun: t.boolean(),
    kind: t.string(),
    approved: t.array(textsBulkItem),
    published: t.array(textsBulkItem),
    refused: t.array(t.object({ id: textId(), key: t.string(), version: t.integer(), errors: t.array(t.string()) }).named('TextsBulkRefusal')),
    errors: t.array(t.string()),
    findings: t.array(textsFinding),
    success: t.boolean(),
  })
  .describe('The result of a bulk approve, or of its preview (ProseTextService.BulkResult).')
  .named('TextsBulkResult');

const textsBulkParams = () => t.object({ universe: t.string(), kind: t.string(), by: t.string() });

// ── discuss (DiscussionUiService) ──
const discussBlock = t
  .object({
    type: t.enum(['text', 'quote', 'choice', 'proposal', 'confirm', 'table', 'chart']).named('DiscussBlockType'),
    markdown: opt(t.string()).describe('text'),
    beatId: opt(id('Beat')).describe('quote'),
    excerpt: opt(t.string()).describe('quote'),
    label: opt(t.string()).describe('quote'),
    question: opt(t.string()).describe('choice'),
    options: opt(t.array(t.object({ label: t.string(), detail: t.nullable(t.string()) }).named('DiscussChoiceOption'))).describe('choice'),
    multiSelect: opt(t.boolean()).describe('choice'),
    proposalId: opt(id('Proposal')).describe('proposal'),
    restatement: opt(t.string()).describe('confirm'),
    steps: opt(t.array(t.string())).describe('confirm'),
    caution: opt(t.string()).describe('confirm'),
    columns: opt(t.array(t.string())).describe('table'),
    rows: opt(t.array(t.array(t.string()))).describe('table'),
    caption: opt(t.string()).describe('table'),
    title: opt(t.string()).describe('chart'),
    bars: opt(t.array(t.object({ label: t.string(), value: t.number() }).named('DiscussChartBar'))).describe('chart'),
    unit: opt(t.string()).describe('chart'),
  })
  .describe('One block of a turn (DiscussionBlock); type says which of the optional fields are set.')
  .named('DiscussBlock');

const discussThread = t
  .object({
    id: id('Thread'),
    bookNodeId: id('Book node'),
    targetKind: t.string(),
    targetId: id('Target'),
    targetField: t.nullable(t.string()),
    beatId: t.nullable(id('Beat')),
    anchorQuote: t.string(),
    anchorPrefix: t.string(),
    anchorSuffix: t.string(),
    anchorStart: t.integer(),
    anchorEnd: t.integer(),
    state: t.string().describe('live, detached or resolved.'),
    title: t.nullable(t.string()),
  })
  .describe('A discussion thread (DiscussionThread).')
  .named('DiscussThread');

const discussAskParams = () => ({
  question: t.string(),
  intent: t.string().describe('clarify, edit or auto.'),
  inputMode: opt(t.string().describe('typed (default) or voice.')),
  audioPath: opt(t.string()),
  requestId: opt(t.string().describe('When set, the answer streams to the calling session as discuss.delta events carrying this id.')),
});

// ── ledger (LedgerUiService) ──
const ledgerObligation = t
  .object({
    id: id('Obligation'),
    kind: t.string(),
    description: t.string(),
    state: t.string(),
    provenance: t.string(),
    originChapter: t.integer(),
    originBeatId: t.nullable(id('Beat')),
    originQuote: t.nullable(t.string()),
    originTrust: t.string(),
    closingChapter: t.nullable(t.integer()),
    closingBeatId: t.nullable(id('Beat')),
    closingQuote: t.nullable(t.string()),
    due: t.string(),
    overdue: t.boolean(),
    authorLocked: t.boolean(),
    entityName: t.nullable(t.string()),
    trigger: t.nullable(t.string()),
    authorNote: t.nullable(t.string()),
    droppedReason: t.nullable(t.string()),
    createdAt: iso(),
  })
  .describe('One narrative obligation (NarrativeObligationService.ObligationView).')
  .named('LedgerObligation');

// ── observer (IObserverQueries, DTOs in Prose.Hub.Contracts/ObservabilityDtos.cs) ──
const observerTake = (byDefault: number) => t.optional(t.integer().describe(`Most rows to return; defaults to ${byDefault}.`));

const observerDcmRun = t
  .object({
    runId: id('Run'),
    nodeId: id('Node'),
    nodeSlug: t.string(),
    label: t.string(),
    docContextEnabled: t.boolean(),
    startedAt: iso(),
    endedAt: t.nullable(iso()),
    baselineScore: t.number(),
    baselineFlow: t.number(),
    finalScore: t.number(),
    finalFlow: t.number(),
  })
  .describe('One Dynamic Context Memory run, without its beats (DcmRunDto).')
  .named('ObserverDcmRun');

const observerDcmBeat = t
  .object({
    runId: id('Run'),
    beatIndex: t.integer(),
    beatId: t.string(),
    beatTitle: t.string(),
    startedAt: iso(),
    durationMs: t.number(),
    proseChars: t.integer(),
    docs: t.array(t.object({ path: t.string(), tier: t.string(), reason: t.string(), score: t.number(), chars: t.integer() }).named('ObserverDcmDocLoad')),
    entities: t.array(t.object({ name: t.string(), type: t.string(), matchSource: t.string(), score: t.number(), depth: t.integer() }).named('ObserverDcmEntityLoad')),
  })
  .describe("One beat's working set in a run (DcmBeatDto).")
  .named('ObserverDcmBeat');

const observerLogLine = t.object({ at: iso(), level: t.string(), category: t.string(), message: t.string(), exception: t.nullable(t.string()) }).named('ObserverLogLine');

const observerGraphNode = t.object({ id: t.string(), name: t.string(), nodeType: t.string() }).named('ObserverGraphNode');

const observerGraphEdge = t
  .object({ source: t.string(), target: t.string(), relationType: t.string(), weight: t.number(), sentiment: t.string(), description: t.nullable(t.string()) })
  .named('ObserverGraphEdge');

const observerSubscriptions = t
  .object({ universes: t.array(t.string()).describe('The slugs this session is subscribed to.') })
  .named('ObserverSubscriptions');

const observerBeatArchive = t
  .object({
    beat: t.object({ id: id('Beat'), title: t.nullable(t.string()), kind: t.string(), text: t.string(), updatedAt: iso() }).named('ObserverArchiveBeat'),
    nodeId: id('Node'),
    asOf: iso(),
    mode: t.nullable(t.object({ mode: t.string(), confidence: t.number(), detectionMethod: t.string() }).named('ObserverArchiveMode')),
    serviceCoverage: t.array(
      t.object({ service: t.string(), wasApplicable: t.boolean(), wasActive: t.boolean(), blockSizeChars: t.integer() }).named('ObserverArchiveServiceCoverage'),
    ),
    contextTrace: t.nullable(t.string()),
    prompts: t.array(
      t
        .object({
          at: iso(),
          providerId: t.string(),
          model: t.string(),
          system: t.string(),
          user: t.string(),
          response: t.nullable(t.string()),
          elapsedMs: t.nullable(t.integer()),
        })
        .named('ObserverArchivePrompt'),
    ),
    entityRoster: t.array(
      t
        .object({
          entityId: id('Entity'),
          name: t.string(),
          entityType: t.string(),
          matchSource: t.string(),
          score: t.number(),
          isPov: t.boolean(),
          resolvedJson: t.nullable(t.string().describe('The entity as it was resolved, as JSON text.')),
        })
        .named('ObserverArchiveEntity'),
    ),
    edges: t.array(
      t
        .object({
          sourceId: id('Source entity'),
          sourceName: t.nullable(t.string()),
          targetId: id('Target entity'),
          targetName: t.nullable(t.string()),
          relationType: t.string(),
          sentiment: t.string(),
          weight: t.number(),
        })
        .named('ObserverArchiveEdge'),
    ),
    docs: t.array(t.object({ path: t.nullable(t.string()), tier: t.nullable(t.string()), content: t.nullable(t.string()) }).named('ObserverArchiveDoc')),
  })
  .describe('Everything recorded about how one beat was written (BeatArchiveDto).')
  .named('ObserverBeatArchive');

// ── kdp (KdpStore) ──
const kdpCode = () => t.string().describe("The book's node code, or its slug when it has none; case-sensitive.");

const kdpPublish = t
  .object({
    file: t.nullable(t.string().describe('The manuscript file that went live.')),
    version: t.nullable(t.integer()),
    asin: t.nullable(t.string()),
    publishedAt: t.nullable(iso().describe('When KDP confirmed it; null when it never did.')),
  })
  .describe('One confirmed publish (KdpPublishSnapshot); all null for a book never published.')
  .named('KdpPublishInfo');

const kdpSignOff = t
  .object({ ready: t.boolean(), changedAt: t.nullable(iso()), changedBy: t.nullable(t.string()) })
  .describe('The publish gate and who last changed it.')
  .named('KdpSignOffState');

const kdpBook = () => ({
  code: kdpCode(),
  signOff: kdpSignOff,
  lastPublish: kdpPublish,
  publishingDetectedAt: t.nullable(iso().describe('When KDP was last seen publishing updates; cleared by the next confirmed publish.')),
  updatedAt: iso(),
});

const kdpCounts = t
  .object({ titles: t.integer(), books: t.integer(), publishRecords: t.integer(), categoryTrees: t.integer(), runs: t.integer(), runLines: t.integer() })
  .describe('Rows per kind (KdpTransferCounts).')
  .named('KdpCounts');

const hubHealth = t
  .object({
    status: t.enum(['ok', 'unhealthy']).named('HubHealthStatus'),
    reason: t.nullable(t.string().describe('db_unreachable or db_error when unhealthy.')),
    detail: t.nullable(t.string()),
    checkedAt: t.string().describe('ISO 8601 UTC time.'),
  })
  .describe("hub.health's result: the same fail-closed contract as GET /api/health; ok means the Hub can reach its database.")
  .named('HubHealth');

export default defineContract({
  name: 'Prose',
  namespace: 'Prose.Hub.Bridge.Generated',
  methods: {
    'hub.health': {
      params: none(),
      result: hubHealth,
      description: 'Checks the database the way /api/health does and records the result in the hub slice.',
    },
    'hub.info': {
      params: none(),
      result: t
        .object({
          app: t.string(),
          host: t.string(),
          pid: t.integer(),
          build: t.nullable(t.string()),
          startedAt: t.string().describe('ISO 8601 UTC time.'),
          baseUrl: t.string(),
          bridge: t.string(),
        })
        .named('HubInfo'),
      description: 'Which Hub answered: process, build, start time and addresses.',
    },
    'hub.stop': {
      params: none(),
      result: t.object({ stopping: t.boolean() }).named('HubStopResult'),
      description: 'Stops the Hub, as the tray does: the answer goes out first, then every session is closed.',
    },
    'launch.kdpPublish': {
      params: none(),
      result: done,
      description: "Desktop app only: starts KdpPublish from the machine's Release folder; notFound when it is not deployed there.",
    },
    'launch.cli': {
      params: none(),
      result: done,
      description: 'Desktop app only: opens Claude Code in the Prose repo, in Windows Terminal or else a PowerShell window.',
    },
    'launch.browser': {
      params: none(),
      result: done,
      description: "Desktop app only: opens the Hub's dashboard (/app) in the default browser.",
    },
    'writer.books': {
      params: none(),
      result: t.object({ books: t.array(t.object({ id: id('Book node'), slug: t.string(), title: t.string(), nodeCode: t.nullable(t.string()) }).named('WriterBook')) }).named('WriterBooks'),
      description: 'The books the Writer can open (WriterService.ListBooksAsync).',
    },
    'writer.spine': {
      params: t.object({ bookNodeId: id('Book node') }),
      result: t
        .object({
          beats: t.array(
            t
              .object({
                beatId: id('Beat'),
                chapterNodeId: id('Chapter node'),
                ordinal: t.integer(),
                label: t.string(),
                chapterTitle: t.string(),
                summary: t.string(),
                words: t.integer(),
                empty: t.boolean(),
              })
              .named('WriterSpineItem'),
          ),
        })
        .named('WriterSpine'),
      description: "A book's beats in reading order (WriterService.GetSpineAsync).",
    },
    'writer.beat': {
      params: t.object({ beatId: id('Beat') }),
      result: t.object({ beat: t.nullable(writerOpenBeat) }).named('WriterBeatResult'),
      description: 'Opens one beat; beat is null when it is gone (WriterService.GetBeatAsync).',
    },
    'writer.save': {
      params: t.object({
        bookNodeId: id('Book node'),
        beatId: id('Beat'),
        text: t.string(),
        expectedUpdatedAt: iso().describe("The beat's updatedAt as it was opened; a newer one is a conflict."),
        deferAnalysis: t.boolean(),
      }),
      result: t
        .object({
          changed: t.boolean(),
          beat: writerOpenBeat,
          tagsAdded: t.array(t.string()),
          tagsRemoved: t.array(t.string()),
          problems: t.array(t.object({ offset: t.integer(), message: t.string() }).named('WriterMarkupProblem')),
        })
        .named('WriterSaveResult'),
      description: 'Saves a beat with its markup checked and its tags diffed (WriterService.SaveBeatAsync).',
    },
    'writer.setIntent': {
      params: t.object({ bookNodeId: id('Book node'), beatId: id('Beat'), intent: t.string() }),
      result: done,
      description: "Sets a beat's intent line (WriterService.SetBeatIntentAsync).",
    },
    'writer.saveGate': {
      params: t.object({ bookNodeId: id('Book node'), beatId: id('Beat') }),
      result: t.object({ blocking: t.array(writerMismatch), cost: t.number(), checked: t.string() }).named('WriterSaveGateResult'),
      description: 'Runs the save gate on a beat (WriterService.RunSaveGateAsync).',
    },
    'writer.checkBook': {
      params: t.object({ bookNodeId: id('Book node'), since: t.optional(t.nullable(iso())) }),
      result: t
        .object({
          checked: t.integer(),
          total: t.integer(),
          findings: t.array(t.object({ number: t.integer(), finding: writerMismatch }).named('WriterBookFinding')),
        })
        .named('WriterBookCheckResult'),
      description: 'Runs the save gate over a whole book, or the beats changed since a time (WriterService.CheckBookAsync).',
    },
    'writer.previousText': {
      params: t.object({ beatId: id('Beat') }),
      result: t.object({ text: t.nullable(t.string()) }).named('WriterPreviousText'),
      description: "The beat's text before its last save (WriterService.PreviousBeatTextAsync).",
    },
    'writer.dismissGateFinding': {
      params: t.object({ beatId: id('Beat'), mismatch: writerMismatch, note: t.optional(t.nullable(t.string())) }),
      result: done,
      description: 'Dismisses one save-gate finding on a beat (WriterService.DismissGateFindingAsync).',
    },
    'writer.sessions': {
      params: t.object({ bookNodeId: id('Book node') }),
      result: t
        .object({ sessions: t.array(t.object({ label: t.string(), kind: t.string(), startedAt: iso() }).named('WriterOtherSession')) })
        .named('WriterSessions'),
      description: 'Other sessions that have the book open (WriterService.OpenSessionsAsync).',
    },
    'writer.split': {
      params: t.object({ ...beatAt(), splitPosition: t.optional(t.nullable(t.integer().describe('Character offset; absent splits at the midpoint.'))) }),
      result: t.object({ beatId: id('New beat') }).named('WriterBeatCreated'),
      description: 'Splits a beat in two (WriterService.SplitBeatAsync).',
    },
    'writer.insert': {
      params: t.object({ bookNodeId: id('Book node'), chapterNodeId: id('Chapter node'), afterBeatId: t.nullable(id('Beat to insert after; null for first')) }),
      result: t.object({ beatId: id('New beat') }).named('WriterBeatInserted'),
      description: 'Inserts an empty beat (WriterService.InsertBeatAsync).',
    },
    'writer.move': {
      params: t.object({ ...beatAt(), afterBeatId: t.nullable(id('Beat to move after; null for first')) }),
      result: done,
      description: 'Moves a beat within its chapter (WriterService.MoveBeatAsync).',
    },
    'writer.join': {
      params: t.object(beatAt()),
      result: done,
      description: 'Joins a beat with the one before it (WriterService.JoinWithPreviousAsync).',
    },
    'writer.delete': {
      params: t.object(beatAt()),
      result: done,
      description: 'Deletes a beat (WriterService.DeleteBeatAsync).',
    },
    'writer.sweep': {
      params: t.object({ bookNodeId: id('Book node'), beatId: id('Beat') }),
      result: t
        .object({
          ran: t.boolean(),
          beatsChecked: t.integer(),
          findings: t.integer(),
          cost: t.number(),
          elapsedMs: t.number(),
          error: t.nullable(t.string()),
        })
        .named('WriterSweepReport'),
      description: 'Runs the analysis a deferred save skipped (WriterService.RunDeferredAnalysisAsync).',
    },
    'writer.searchEntities': {
      params: t.object({ bookNodeId: id('Book node'), query: t.string(), limit: t.optional(t.integer()) }),
      result: t
        .object({
          matches: t.array(
            t
              .object({
                id: id('Entity'),
                name: t.string(),
                slug: t.string(),
                entityType: t.string(),
                originNodeId: t.nullable(id('Origin node')),
                matchedAlias: t.nullable(t.string()),
              })
              .named('WriterEntityMatch'),
          ),
        })
        .named('WriterEntitySearch'),
      description: "Finds entities by name or alias for the book's universe (WriterService.SearchEntitiesAsync; limit defaults to 20).",
    },
    'writer.find': {
      params: t.object({
        bookNodeId: id('Book node'),
        query: t.string().describe('Exact text to find, not blank; entity markup in the beats is ignored.'),
        matchCase: t.optional(t.boolean()),
        wholeWord: t.optional(t.boolean()).describe("An apostrophe is part of a word: Kyle does not match in Kyle's."),
      }),
      result: t
        .object({
          hits: t.array(
            t
              .object({
                beatId: id('Beat'),
                number: t.integer(),
                chapterTitle: t.nullable(t.string()),
                placeName: t.nullable(t.string()),
                excerpt: t.string().describe('Reader-visible text around the first match in the beat.'),
                matchStart: t.integer().describe('Where that match begins in excerpt (UTF-16 offset).'),
                matchLength: t.integer(),
                matchesInBeat: t.integer(),
              })
              .named('WriterFindHit'),
          ),
          scanned: t.integer().describe('Beats searched; 0 means nothing could be searched, not that nothing matched.'),
          totalMatches: t.integer().describe('Matches in the whole book, including beats left out of hits.'),
          truncated: t.boolean().describe('More beats matched than hits lists.'),
        })
        .named('WriterFindResult'),
      description: 'Finds exact text across a book, one hit per beat in reading order, at most 200 (BeatSearchService.SearchAsync).',
    },
    'writer.findCoverage': {
      params: t.object({ bookNodeId: id('Book node') }),
      result: t
        .object({ indexed: t.integer(), total: t.integer() })
        .named('WriterFindCoverage'),
      description: "How many of a book's beats the meaning-based search index covers (BeatSearchService.CoverageAsync).",
    },
    'writer.export': {
      params: t.object({ bookNodeId: id('Book node') }),
      result: t.object({ directory: t.string(), files: t.array(t.string()), elapsedMs: t.number() }).named('WriterExportResult'),
      description: 'Exports the book (WriterService.ExportBookAsync).',
    },
    'read.books': {
      params: none(),
      result: t
        .object({ books: t.array(t.object({ id: id('Book node'), title: t.string(), slug: t.string(), beatCount: t.integer() }).named('ReadBook')) })
        .named('ReadBooks'),
      description: 'The books read mode can open (ReadService.BooksAsync).',
    },
    'read.pages': {
      params: t.object({ bookNodeId: id('Book node') }),
      result: t.object({ pages: t.array(readPage) }).named('ReadPages'),
      description: "A book's pages, one per beat (ReadService.PagesAsync).",
    },
    'read.mark': {
      params: t.object({ bookNodeId: id('Book node'), page: readPage }),
      result: done,
      description: 'Marks a page as read (ReadService.MarkAsync).',
    },
    'read.marks': {
      params: t.object({ bookNodeId: id('Book node') }),
      result: t.object({ byBeat: t.record(t.integer()).describe('Beat number to read count.') }).named('ReadMarks'),
      description: 'How often each beat has been read (ReadService.MarksByBeatAsync).',
    },
    'wiki.repositories': {
      params: none(),
      result: t
        .object({ repositories: t.array(t.object({ type: t.string(), name: t.string(), category: t.string(), icon: t.string(), count: t.integer() }).named('WikiRepository')) })
        .named('WikiRepositories'),
      description: 'Every repository (entity type) in the current universe, with counts (WikiService.ListRepositoriesAsync).',
    },
    'wiki.entities': {
      params: t.object({
        type: t.string(),
        search: opt(t.string()).describe('Text the name or description must contain.'),
        tags: opt(t.array(t.string())).describe('Tag names the entity must carry, all of them.'),
        sort: t.optional(t.enum(['name', 'status', 'created', 'modified']).named('WikiEntitySort')).describe('name when left out; ties fall back to name.'),
        descending: t.optional(t.boolean()),
        page: t.optional(t.integer()),
        pageSize: t.optional(t.integer()),
      }),
      result: t
        .object({
          rows: t.array(t.object({ id: id('Entity'), name: t.string(), slug: t.string(), status: t.string(), description: t.nullable(t.string()) }).named('WikiEntityListItem')),
          total: t.integer(),
        })
        .named('WikiEntityList'),
      description: 'One page of a repository index, optionally filtered by text and tags and sorted; page defaults to 1, pageSize to 50 (at most 500) (WikiService.ListEntitiesAsync).',
    },
    'wiki.resolve': {
      params: t.object({ type: t.string(), slug: t.string() }),
      result: t.object({ entityId: t.nullable(id('Entity')) }).named('WikiResolveResult'),
      description: 'Resolves type/slug to an entity id; the ambient universe wins a tie (WikiService.ResolveAsync).',
    },
    'wiki.route': {
      params: t.object({ entityId: id('Entity') }),
      result: t.object({ route: t.nullable(t.object({ type: t.string(), slug: t.string() }).named('WikiRoute')) }).named('WikiRouteResult'),
      description: "Where an entity chip's guid points (WikiService.GetRouteAsync).",
    },
    'wiki.preview': {
      params: t.object({ entityId: id('Entity') }),
      result: t.object({ preview: t.nullable(wikiEntityPreview) }).named('WikiPreviewResult'),
      description: 'The hover card for an entity chip; null when the entity is gone (WikiService.GetPreviewAsync).',
    },
    'wiki.page': {
      params: t.object({ entityId: id('Entity'), asOf: opt(iso().describe('Render the record as it stood then.')) }),
      result: t.object({ page: t.nullable(wikiEntityPage) }).named('WikiPageResult'),
      description: 'One wiki page, now or as of a past instant (WikiService.GetPageAsync).',
    },
    'wiki.versions': {
      params: t.object({ entityId: id('Entity') }),
      result: t.object({ versions: t.array(wikiEntityVersion) }).named('WikiVersions'),
      description: "An entity's version history (WikiService.GetVersionsAsync).",
    },
    'wiki.diff': {
      params: t.object({ entityId: id('Entity'), before: iso(), after: opt(iso().describe('Absent or null diffs against the record as it stands now.')) }),
      result: t.object({ changes: t.array(wikiFieldChange) }).named('WikiDiff'),
      description: 'Field changes between two versions, or a version and now (WikiService.DiffAsync / DiffAgainstCurrentAsync).',
    },
    'wiki.save': {
      params: t.object({
        entityId: id('Entity'),
        description: t.nullable(t.string()),
        status: t.nullable(t.string()),
        grammarNote: t.nullable(t.string()),
        expectedModifiedAt: opt(iso().describe("The header's modifiedAt as it was loaded; a newer one is a conflict.")),
      }),
      result: t
        .object({ changed: t.boolean(), beatsFlagged: t.integer(), modifiedAt: iso().describe('The new concurrency token.') })
        .named('WikiSaveOutcome'),
      description: "Saves an entity's description, status and grammar note; null leaves a field as it is. A save made elsewhere since expectedModifiedAt answers the Conflict error, whose data.header is the WikiEntityHeader as stored now (WikiService.SaveEntityAsync).",
    },
    'wiki.mentionCount': {
      params: t.object({ entityId: id('Entity') }),
      result: t.object({ beats: t.integer() }).named('WikiMentionCount'),
      description: 'How many beats a contradiction scan would examine; free (WikiService.CountMentioningBeatsAsync).',
    },
    'wiki.scanContradictions': {
      params: t.object({ entityId: id('Entity'), maxBeats: t.integer() }),
      result: t
        .object({
          checked: t.integer(),
          skipped: t.integer(),
          hits: t.array(t.object({ beatId: id('Beat'), beatNumber: t.integer(), reason: t.string(), snippet: t.string() }).named('WikiContradictionHit')),
          costUsd: t.number(),
          cancelled: t.boolean(),
        })
        .named('WikiContradictionScan'),
      timeoutMs: 600000,
      description: 'Runs the paid LLM contradiction scan; only from an explicit author action (WikiService.ScanForContradictionsAsync).',
    },
    'texts.universes': {
      params: none(),
      result: t
        .object({
          universes: t.array(
            t.object({ slug: t.string(), name: t.string(), total: t.integer(), byStatus: t.record(t.integer()), pending: t.integer() }).named('TextsUniverse'),
          ),
        })
        .named('TextsUniverses'),
      description: 'Every universe that has game texts, with counts by status (TextsUiService.ListUniversesAsync).',
    },
    'texts.list': {
      params: t.object({ universe: t.string(), kind: opt(t.string()), key: opt(t.string()), entity: opt(t.string()), status: opt(t.string().describe('all, draft, approved, published or retired.')) }),
      result: t.object({ texts: t.array(textsRow) }).named('TextsList'),
      description: "A universe's texts at their newest version, filtered (TextsUiService.ListTextsAsync).",
    },
    'texts.queue': {
      params: t.object({ universe: t.string() }),
      result: t
        .object({ groups: t.array(t.object({ kind: t.string(), drafts: t.array(textsRow), withFindings: t.integer() }).named('TextsQueueGroup')) })
        .named('TextsQueue'),
      description: 'The approval queue: every pending draft, grouped by kind (TextsUiService.QueueAsync).',
    },
    'texts.record': {
      params: t.object({ universe: t.string(), id: textId() }),
      result: t
        .object({
          record: t.nullable(
            t
              .object({
                id: textId(),
                universe: t.string(),
                kind: t.string(),
                retired: t.boolean(),
                retiredBy: t.nullable(t.string()),
                retiredAt: t.nullable(iso()),
                versions: t.array(
                  t
                    .object({
                      version: t.integer(),
                      status: t.string(),
                      key: t.string(),
                      about: t.array(t.string()),
                      speakers: t.array(t.string()),
                      context: t.nullable(
                        t
                          .object({ place: t.nullable(t.string()), chapter: t.nullable(t.string()), order: t.nullable(t.number()), trigger: t.nullable(t.string()), after: t.nullable(t.array(t.string())) })
                          .named('TextsContext'),
                      ),
                      payloadJson: t.string().describe("The version's payload as JSON text."),
                      hash: t.string(),
                      createdAt: iso(),
                      createdBy: t.nullable(t.string()),
                      batch: t.nullable(t.string()),
                      approvedBy: t.nullable(t.string()),
                      approvedAt: t.nullable(iso()),
                      publishedBy: t.nullable(t.string()),
                      publishedAt: t.nullable(iso()),
                    })
                    .named('TextsVersion'),
                ),
              })
              .named('TextsRecord'),
          ),
        })
        .named('TextsRecordResult'),
      description: 'Every version of one text, oldest first (TextsUiService.GetRecordAsync).',
    },
    'texts.findings': {
      params: t.object({ universe: t.string(), id: textId() }),
      result: t
        .object({
          findings: t.array(
            t
              .object({
                id: t.integer().describe('Finding id.'),
                textId: textId(),
                version: t.nullable(t.integer()),
                category: t.string(),
                severity: t.string(),
                status: t.string(),
                summary: t.string(),
                snippet: t.nullable(t.string()),
                detectedAt: iso(),
                resolvedAt: t.nullable(iso()),
              })
              .named('TextsFindingRow'),
          ),
        })
        .named('TextsFindings'),
      description: 'Every finding filed on one text, every version and status (TextsUiService.Findings).',
    },
    'texts.approve': {
      params: t.object({ universe: t.string(), id: textId(), version: t.integer(), by: t.string() }),
      result: t.object({ ids: t.array(t.string()), errors: t.array(t.string()), findings: t.array(textsFinding), success: t.boolean() }).named('TextsActionResult'),
      description: 'The author approves one version (TextsUiService.ApproveAsync).',
    },
    'texts.previewBulkApprove': {
      params: textsBulkParams(),
      result: textsBulkResult,
      description: 'What approving every pending draft of one kind would do, changing nothing (TextsUiService.PreviewBulkApproveAsync).',
    },
    'texts.bulkApprove': {
      params: textsBulkParams(),
      result: textsBulkResult,
      description: 'The author approves every pending draft of one kind, after a preview (TextsUiService.BulkApproveAsync).',
    },
    'texts.verify': {
      params: t.object({ universe: t.string(), id: opt(textId().describe('Absent or null verifies the whole universe.')) }),
      result: t
        .object({ universe: t.string(), textsChecked: t.integer(), versionsChecked: t.integer(), findings: t.array(textsFinding), errors: t.array(t.string()), success: t.boolean() })
        .named('TextsVerifyResult'),
      timeoutMs: 300000,
      description: 'Runs the verifiers and files what they find; writes findings only (TextsUiService.VerifyAsync).',
    },
    'texts.triage': {
      params: t.object({ findingId: t.integer() }),
      result: done,
      description: 'Marks a text finding triaged (TextsUiService.Triage).',
    },
    'texts.dismiss': {
      params: t.object({ findingId: t.integer() }),
      result: done,
      description: 'Dismisses a text finding (TextsUiService.Dismiss).',
    },
    'discuss.forBeat': {
      params: t.object({ bookNodeId: id('Book node'), beatId: id('Beat') }),
      result: t
        .object({
          threads: t.array(
            t
              .object({
                thread: discussThread,
                anchor: t
                  .object({ outcome: t.string().describe('How the anchor was found again (AnchorOutcome): exact, reanchored, ambiguous or detached.'), start: t.integer(), end: t.integer(), found: t.boolean() })
                  .named('DiscussAnchor'),
                turnCount: t.integer(),
                lastLine: t.nullable(t.string()),
              })
              .named('DiscussThreadRow'),
          ),
        })
        .named('DiscussThreads'),
      description: 'Every thread on a beat, re-anchored against the beat as it stands now (DiscussionUiService.ForBeatAsync).',
    },
    'discuss.turns': {
      params: t.object({ threadId: id('Thread') }),
      result: t
        .object({
          turns: t.array(
            t.object({ role: t.string(), blocks: t.array(discussBlock), at: iso(), cost: t.number(), spoken: t.boolean() }).named('DiscussTurn'),
          ),
        })
        .named('DiscussTurns'),
      description: "A thread's turns, oldest first (DiscussionUiService.TurnsAsync).",
    },
    'discuss.start': {
      params: t.object({
        bookNodeId: id('Book node'),
        beatId: id('Beat'),
        span: t.object({ quote: t.string(), prefix: t.string(), suffix: t.string() }).describe('The selection, in beat markup.').named('DiscussSpan'),
        ...discussAskParams(),
      }),
      result: t.object({ thread: t.nullable(discussThread) }).named('DiscussStartResult'),
      timeoutMs: 300000,
      description:
        'Opens a thread on a selected passage and answers its first question; thread is null when the selection is no longer in the beat. Error 2002 when no API key is configured (nothing is stored), 2003 when the model could not answer and -32800 when cancelled (the thread and question stay) (DiscussionUiService.StartAsync).',
    },
    'discuss.ask': {
      params: t.object({ bookNodeId: id('Book node'), beatId: id('Beat'), threadId: id('Thread'), ...discussAskParams() }),
      result: done,
      timeoutMs: 300000,
      description:
        'Asks a follow-up on a thread; discuss.turns then has the answer. Error 2002 when no API key is configured (nothing is stored), 2003 when the model could not answer and -32800 when cancelled (the question stays) (DiscussionUiService.AskAsync).',
    },
    'discuss.proposal': {
      params: t.object({ proposalId: id('Proposal') }),
      result: t
        .object({
          proposal: t.nullable(
            t.object({ id: id('Proposal'), replacement: t.string(), status: t.string().describe('proposed, applied, rejected or refused.'), applied: t.boolean(), blocker: t.nullable(t.string()) }).named('DiscussProposal'),
          ),
        })
        .named('DiscussProposalResult'),
      description: 'One proposal, with whether it was applied (DiscussionUiService.ProposalAsync).',
    },
    'discuss.approve': {
      params: t.object({ bookNodeId: id('Book node'), beatId: id('Beat'), threadId: id('Thread'), proposalId: id('Proposal') }),
      result: t
        .object({
          applied: t.boolean(),
          newText: t.nullable(t.string()).describe('The whole beat as written; null when refused.'),
          reason: t.string().describe('A sentence for the author, set on success too.'),
          refusal: t
            .string()
            .describe('none, passageGone, ambiguous, splitsMarkup, malformedReplacement, swallowsContext, noChange or outsideSpanChanged (SpanWriteRefusal).'),
          removedText: t.nullable(t.string()),
        })
        .named('DiscussSpanWriteOutcome'),
      timeoutMs: 120000,
      description:
        'Writes an approved proposal and adds a turn for what it left disagreeing. A beat that changed under it, or a proposal already handled, is a refusal (applied false), not an error; once started it is not cancelled (DiscussionUiService.ApproveAsync).',
    },
    'discuss.reject': {
      params: t.object({ bookNodeId: id('Book node'), proposalId: id('Proposal') }),
      result: done,
      description: 'Rejects a proposal; one already handled is left as it is (DiscussionUiService.RejectProposalAsync).',
    },
    'discuss.export': {
      params: t.object({ bookNodeId: id('Book node'), threadId: id('Thread') }),
      result: t.object({ markdown: t.nullable(t.string()) }).named('DiscussExport'),
      description: 'The whole conversation as markdown; null when the thread is gone (DiscussionUiService.ExportThreadAsync).',
    },
    'discuss.resolve': {
      params: t.object({ threadId: id('Thread') }),
      result: done,
      description: 'Marks a thread resolved (DiscussionUiService.ResolveAsync).',
    },
    'discuss.reopen': {
      params: t.object({ threadId: id('Thread') }),
      result: done,
      description: 'Reopens a resolved thread (DiscussionUiService.ReopenAsync).',
    },
    'findings.forBook': {
      params: t.object({ bookNodeId: id('Book node'), includeTriaged: t.optional(t.boolean()) }),
      result: t
        .object({
          findings: t.array(
            t
              .object({
                id: t.integer().describe('Finding id.'),
                category: t.string(),
                severity: t.string(),
                summary: t.string(),
                snippet: t.nullable(t.string()),
                detectedAt: iso(),
                beatId: t.nullable(id('Beat')),
                beatNumber: t.nullable(t.integer()),
              })
              .named('FindingsRow'),
          ),
        })
        .named('FindingsList'),
      description: "The open book's untriaged findings, most severe first (FindingsUiService.ForBookAsync).",
    },
    'findings.triage': {
      params: t.object({ id: t.integer().describe('Finding id.') }),
      result: done,
      description: 'Marks a finding triaged (FindingsUiService.Triage).',
    },
    'findings.dismiss': {
      params: t.object({ id: t.integer().describe('Finding id.') }),
      result: done,
      description: 'Dismisses a finding (FindingsUiService.Dismiss).',
    },
    'ledger.load': {
      params: t.object({ bookNodeId: id('Book node') }),
      result: t
        .object({
          balance: t
            .object({
              nodeId: id('Book node'),
              chapterOrdinal: t.nullable(t.integer()),
              chapterCount: t.integer(),
              totalBeats: t.integer(),
              scannedBeats: t.integer(),
              opened: t.integer(),
              advanced: t.integer(),
              closed: t.integer(),
              dropped: t.integer(),
              deferred: t.integer(),
              withdrawn: t.integer(),
              carriedForward: t.integer(),
              overdueWithoutDecision: t.array(ledgerObligation),
              openedHere: t.array(ledgerObligation),
              closedHere: t.array(ledgerObligation),
              staleClosures: t.array(ledgerObligation),
              danglingOrigins: t.array(ledgerObligation),
              balanced: t.boolean(),
              couldNotLook: t.boolean(),
            })
            .named('LedgerTrialBalance'),
          all: t.array(ledgerObligation),
          shapes: t.array(
            t
              .object({ obligation: ledgerObligation, plantedAt: t.nullable(t.integer()), paidAt: t.nullable(t.integer()), span: t.nullable(t.integer()), open: t.boolean() })
              .describe('How far the book held a promise open, in beats.')
              .named('LedgerShape'),
          ),
        })
        .named('LedgerLoad'),
      description: "A book's trial balance, its obligations and their shapes (LedgerUiService.LoadAsync).",
    },
    'speech.probe': {
      params: none(),
      result: t
        .object({ ready: t.boolean(), engine: t.string(), blocker: t.nullable(t.string().describe('What is missing when not ready.')) })
        .named('SpeechProbe'),
      description: 'Whether dictation can run now (SpeechUiService.Probe).',
    },
    'speech.transcribe': {
      params: t.object({
        bookNodeId: id('Book node'),
        base64: t.string().describe('The recording, base64.'),
        mimeType: t.string(),
        durationMs: t.integer(),
      }),
      result: t
        .object({
          text: t.string(),
          engine: t.string(),
          model: t.string(),
          cost: t.number(),
          recordingPath: t.nullable(t.string().describe('Where the audio was kept, relative to the recordings root; null when it was not kept.')),
          primed: t.integer().describe("Characters of the book's names given to the model; 0 means it guessed at every invented name."),
        })
        .named('SpeechHeard'),
      timeoutMs: 300000,
      description: "Turns a recording into words, primed with the book's own names; a paid call (SpeechUiService.TranscribeAsync).",
    },
    'speech.readAloudProbe': {
      params: none(),
      result: t
        .object({ localReady: t.boolean(), cloudReady: t.boolean(), localBlocker: t.nullable(t.string()), any: t.boolean().describe('Either voice is ready.') })
        .named('SpeechReadAloudProbe'),
      description: 'Which read-aloud voices can speak now (ReadAloudUiService.Probe).',
    },
    'speech.speak': {
      params: t.object({ text: t.string(), bookVoice: t.optional(t.boolean().describe("True uses the book's own paid voice; defaults to false, the free local one.")) }),
      result: t
        .object({ base64: t.string().describe('The audio, ready for a data: URL.'), mimeType: t.string(), engine: t.string(), free: t.boolean() })
        .named('SpeechSpoken'),
      timeoutMs: 300000,
      description: 'Reads a passage aloud; nothing is stored (ReadAloudUiService.SpeakAsync).',
    },
    'observer.subscribeUniverse': {
      params: t.object({ universe: t.string().describe('The universe slug.') }),
      result: observerSubscriptions,
      description: "Starts observer.graphDelta events for a universe, until this session unsubscribes or closes; subscribe again after a reconnect.",
    },
    'observer.unsubscribeUniverse': {
      params: t.object({ universe: t.string().describe('The universe slug.') }),
      result: observerSubscriptions,
      description: "Ends this session's subscription to a universe; no error when there is none.",
    },
    'observer.recentLogs': {
      params: t.object({ take: observerTake(200) }),
      result: t
        .object({
          lines: t.array(
            observerLogLine,
          ),
        })
        .named('ObserverRecentLogs'),
      description: "The Hub's live log tail (IObserverQueries.GetRecentLogsAsync).",
    },
    'observer.searchLogs': {
      params: t.object({
        since: opt(iso().describe('Absent or null searches the last day.')),
        severity: opt(t.string()),
        text: opt(t.string()),
        take: observerTake(200),
      }),
      result: t
        .object({
          entries: t.array(t.object({ timestamp: iso(), level: t.string(), message: t.string(), exception: t.nullable(t.string()) }).named('ObserverLogEntry')),
        })
        .named('ObserverLogSearch'),
      description: 'Searches the log files on disk (IObserverQueries.SearchLogsAsync).',
    },
    'observer.commandLog': {
      params: t.object({ take: observerTake(20) }),
      result: t
        .object({
          entries: t.array(
            t
              .object({
                id: id('Entry'),
                at: iso(),
                source: t.string(),
                handlerClass: t.string(),
                method: t.nullable(t.string()),
                universe: t.nullable(t.string()),
                exitCode: t.nullable(t.integer()),
                success: t.boolean(),
                durationMs: t.number(),
                outputSummary: t.nullable(t.string()),
                errorMessage: t.nullable(t.string()),
                actor: t.nullable(t.string()),
              })
              .named('ObserverCommand'),
          ),
        })
        .named('ObserverCommandLog'),
      description: 'The latest command ledger rows (IObserverQueries.GetCommandLogAsync).',
    },
    'observer.decisionLog': {
      params: t.object({ take: observerTake(20) }),
      result: t
        .object({
          entries: t.array(
            t
              .object({
                id: id('Entry'),
                at: iso(),
                sessionId: t.nullable(t.string()),
                summary: t.string(),
                rationale: t.nullable(t.string()),
                category: t.nullable(t.string()),
                actor: t.nullable(t.string()),
              })
              .named('ObserverDecision'),
          ),
        })
        .named('ObserverDecisionLog'),
      description: 'The latest decision ledger rows (IObserverQueries.GetDecisionLogAsync).',
    },
    'observer.dcmRuns': {
      params: t.object({ take: observerTake(50) }),
      result: t.object({ runs: t.array(observerDcmRun) }).named('ObserverDcmRuns'),
      description: 'The latest Dynamic Context Memory runs (IObserverQueries.GetDcmRunsAsync).',
    },
    'observer.dcmRunBeats': {
      params: t.object({ runId: id('Run') }),
      result: t.object({ beats: t.array(observerDcmBeat) }).named('ObserverDcmRunBeats'),
      description: "A run's beats and what each loaded (IObserverQueries.GetDcmRunBeatsAsync).",
    },
    'observer.dcmRunPayload': {
      params: t.object({ runId: id('Run') }),
      result: t
        .object({ payloadJson: t.nullable(t.string().describe('DcmVisualizationService.VizPayload as JSON text, as the live push sends it.')) })
        .named('ObserverDcmRunPayload'),
      description: "A run's visualization payload; null when the run does not exist (IObserverQueries.GetDcmRunPayloadAsync).",
    },
    'observer.readBeats': {
      params: t.object({ idOrSlug: t.string().describe('Node id (GUID) or slug.'), from: opt(t.integer()), to: opt(t.integer()) }),
      result: t
        .object({
          result: t.nullable(
            t
              .object({
                nodeId: id('Node'),
                slug: t.string(),
                total: t.integer(),
                beats: t.array(
                  t
                    .object({ position: t.integer(), id: id('Beat'), title: t.nullable(t.string()), kind: t.nullable(t.string()), text: t.nullable(t.string()) })
                    .named('ObserverBeatRow'),
                ),
              })
              .named('ObserverBeats'),
          ),
        })
        .named('ObserverReadBeatsResult'),
      description: "A node's beats, or a range of positions; null when the node is not found (IObserverQueries.ReadBeatsAsync).",
    },
    'observer.repositoryTypes': {
      params: none(),
      result: t.object({ types: t.array(t.object({ type: t.string(), count: t.integer() }).named('ObserverRepositoryType')) }).named('ObserverRepositoryTypes'),
      description: 'Every repository type with its entity count (IObserverQueries.ListRepositoryTypesAsync).',
    },
    'observer.browseRepository': {
      params: t.object({ type: t.string(), search: opt(t.string()), page: t.integer(), pageSize: t.integer() }),
      result: t
        .object({
          result: t.nullable(
            t
              .object({
                total: t.integer(),
                page: t.integer(),
                pageSize: t.integer(),
                rows: t.array(
                  t.object({ id: id('Entity'), name: t.string(), slug: t.string(), status: t.string(), description: t.nullable(t.string()) }).named('ObserverRepositoryRow'),
                ),
              })
              .named('ObserverRepositoryPage'),
          ),
        })
        .named('ObserverBrowseRepositoryResult'),
      description: 'One page of a repository; an unknown type has no rows (IObserverQueries.BrowseRepositoryAsync).',
    },
    'observer.beatArchive': {
      params: t.object({ beatId: id('Beat') }),
      result: t.object({ archive: t.nullable(observerBeatArchive) }).named('ObserverBeatArchiveResult'),
      description: 'How one beat was written; null when the beat is not found (IObserverQueries.GetBeatArchiveAsync).',
    },
    'codex.search': {
      params: t.object({
        query: t.string(),
        entityType: opt(t.string().describe('Absent or null searches every type.')),
        limit: t.optional(t.integer().describe('Defaults to 40; held between 1 and 200.')),
      }),
      result: t
        .object({
          matches: t.array(
            t
              .object({
                id: id('Entity'),
                name: t.string(),
                slug: t.string(),
                entityType: t.string(),
                originNodeId: t.nullable(id('Origin node')),
                matchedAlias: t.nullable(t.string().describe('The alias that matched; null when the name did.')),
              })
              .named('CodexMatch'),
          ),
        })
        .named('CodexSearchResult'),
      description: 'Finds entities by part of a name or character alias, best match first (EntityLookupService.FindAsync).',
    },
    'kdp.books': {
      params: none(),
      result: t.object({ books: t.array(t.object(kdpBook()).describe('One book without its publish history (KdpBook).').named('KdpBookRow')) }).named('KdpBooks'),
      description: 'Every book in the KDP store, without history (KdpStore.GetBooksAsync).',
    },
    'kdp.book': {
      params: t.object({ code: kdpCode() }),
      result: t
        .object({
          book: t.nullable(
            t
              .object({
                ...kdpBook(),
                history: t.array(
                  t
                    .object({ id: t.integer().describe('Publish record id.'), publish: kdpPublish, source: t.enum(['import', 'markPublished', 'operator']).named('KdpHistorySource'), recordedAt: iso() })
                    .named('KdpHistoryEntry'),
                ),
              })
              .describe('One book with every confirmed publish, oldest first (KdpBook).')
              .named('KdpBookDetail'),
          ),
        })
        .named('KdpBookResult'),
      description: 'One book with its publish history; null when the store has no such code (KdpStore.GetBookAsync).',
    },
    'kdp.signOff': {
      params: t.object({
        codes: t.array(kdpCode()),
        ready: t.boolean().describe('True signs the books off for publishing, false holds them back.'),
        changedBy: t.string(),
      }),
      result: t.object({ changed: t.integer().describe('How many books changed.') }).named('KdpSignOffResult'),
      description: 'Signs books off for publishing or holds them back (KdpStore.SetSignOffAsync).',
    },
    'kdp.runs': {
      params: t.object({ take: t.integer() }),
      result: t
        .object({
          runs: t.array(
            t
              .object({ id: id('Run'), startedAt: iso(), finishedAt: t.nullable(iso()), codes: t.array(kdpCode()), logFileName: t.nullable(t.string()) })
              .describe('One KdpPublish run, without its log lines (KdpRun).')
              .named('KdpRunRow'),
          ),
        })
        .named('KdpRuns'),
      description: 'The latest publish runs, newest first (KdpStore.GetRecentRunsAsync).',
    },
    'kdp.status': {
      params: none(),
      result: t
        .object({
          database: t.string().describe("The store's connection string, with any credentials removed."),
          counts: kdpCounts,
          imports: t.array(
            t
              .object({ id: t.integer().describe('Import id.'), at: iso(), kind: t.enum(['firstRun', 'manual']).named('KdpImportType'), source: t.string(), counts: kdpCounts })
              .describe('A JSON import that loaded the store (KdpImport).')
              .named('KdpImportRow'),
          ),
        })
        .named('KdpStatus'),
      description: 'Where the KDP store is, what it holds and what was imported (KdpStore.GetStatusAsync).',
    },
  },
  state: {
    hub: t
      .object({
        status: t.enum(['starting', 'running', 'stopping']).named('HubStatus'),
        pid: t.integer(),
        build: t.nullable(t.string()),
        startedAt: t.string().describe('ISO 8601 UTC time.'),
        baseUrl: t.string(),
        health: t.nullable(hubHealth),
      })
      .describe('The hub slice: whether the Hub is starting, running or stopping, which process and build it is, and the last health check.')
      .named('HubState'),
    observer: t
      .object({
        dcmRun: t.nullable(observerDcmRun),
        dcmBeatCount: t.integer().describe('Beats the current run has recorded; 0 when there is none.'),
        subscribedUniverses: t.array(t.string()).describe('The slugs any session is subscribed to.'),
      })
      .describe('The observer slice: the Dynamic Context Memory run in progress (null when there is none) and the universes whose graph changes are being sent.')
      .named('ObserverState'),
  },
  events: {
    'discuss.delta': t
      .object({ requestId: t.string().describe("The requestId the discuss.start or discuss.ask call sent."), text: t.string() })
      .describe('A piece of a discussion answer as it is generated, in order, sent only to the session that asked and before its result.'),
    'observer.log': t
      .object({ lines: t.array(observerLogLine) })
      .describe("New Hub log lines, oldest first, batched; in a burst the oldest are dropped (observer.recentLogs has them)."),
    'observer.dcmRunStarted': observerDcmRun,
    'observer.dcmBeat': observerDcmBeat,
    'observer.dcmPayload': t
      .object({ runId: id('Run'), payloadJson: t.string().describe('The visualization payload of the whole run so far, as JSON.') })
      .describe('Sent after each observer.dcmBeat.'),
    'observer.dcmRunEnded': observerDcmRun,
    'observer.graphDelta': t
      .object({
        universe: t.string().describe('The universe slug. Every session receives every published delta, so filter by it.'),
        kind: t.enum(['nodeAdded', 'nodeRemoved', 'edgeAdded', 'edgeInvalidated']).named('ObserverGraphDeltaKind'),
        node: t.nullable(observerGraphNode.describe('Set for nodeAdded.')),
        edge: t.nullable(observerGraphEdge.describe('Set for edgeAdded and edgeInvalidated.')),
        removedNodeId: t.nullable(t.string().describe('Set for nodeRemoved.')),
      })
      .describe('One change to the graph of a universe some session is subscribed to (GraphDeltaDto).'),
  },
});
