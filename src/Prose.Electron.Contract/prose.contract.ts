import { defineContract, t } from '@mindattic/electron-bridge/contract';

// The Prose Electron contract (PRS-T1549, docs/SPEC.md section 9). One namespace per area: hub, writer and read
// here (writer and read over WriterService and ReadService in src/Prose.Core/Ui, PRS-T1681); wiki, texts, discuss,
// findings, ledger, speech, observer, codex and kdp are added by the tickets split from PRS-T1681. Ids are GUID
// strings and times ISO 8601 UTC strings. `npm run build` writes the C# into src/Prose.Hub/Bridge/Generated (Prose.Contract.g.cs records and
// constants, Prose.Methods.g.cs IProseMethods), which the Hub implements in Hosting/ProseBridgeMethods.cs.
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
  },
});
