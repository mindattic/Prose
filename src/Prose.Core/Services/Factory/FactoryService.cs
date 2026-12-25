using System.Text;
using Microsoft.EntityFrameworkCore;
using Prose.Core.Data;
using Prose.Core.Data.Entities;

namespace Prose.Core.Services.Factory;

public sealed record FactoryUnit(int Ordinal, Guid NodeId, string Heading, IReadOnlyList<Guid> BeatIds, int FirstPosition, int LastPosition, int Words);

/// <summary>One station's verdict. State: pass | fail | waiting (blocked on an earlier station,
/// not failing) | not-built.</summary>
public sealed record StationResult(string Code, string State, string Detail)
{
    public bool Pass => State == "pass";
    public static StationResult NotBuilt(string code) => new(code, "not-built", "this station is not built yet");
}

public sealed record UnitStatus(FactoryUnit Unit, IReadOnlyDictionary<string, StationResult> Stations);

public sealed record BookStatus(
    Guid BookId, string Slug, string? Code, string Title, int Beats, int Words,
    IReadOnlyList<UnitStatus> Units, IReadOnlyDictionary<string, StationResult> BookStations, MetricsResult? Metrics = null);

/// <summary>What the factory says to do next. Kind: order | station | none.</summary>
public sealed record NextAction(
    string Kind, string Title, string Detail, IReadOnlyList<string> Calls,
    Guid? OrderId = null, Guid? BookId = null, string? BookSlug = null, int? Unit = null, string? Station = null);

/// <summary>
/// The Novel Factory's line (RFC 0015 §4). Every verdict here is COMPUTED from the prose, the
/// world, the read receipts and the factory's own rows — nothing is maintained by hand and nothing
/// counts because anyone said so. A unit is one chapter as <see cref="BookSpineService"/> walks it
/// (the same boundaries the exporters print).
///
/// <para>Stations in execution order: F2 Planned → F3 Written → F4 Captured → F5 Read → F6 Clean →
/// F1 Verified, then F7 Pressed and A Audio for the whole book. A station that is not built yet
/// reports "not-built" — shown, never faked.</para>
/// </summary>
public sealed class FactoryService(IDbContextFactory<ProseDbContext> dbFactory, BookSpineService spine, ReadGateService gate,
    RulingService rulings, MetricsReport metrics, CaptureScanner capture)
{
    /// <summary>Unit stations in the order the line works them.</summary>
    public static readonly string[] UnitStationOrder = ["F2", "F3", "F4", "F5", "F6", "F1"];

    /// <summary>Book-level stations.</summary>
    public static readonly string[] BookStationOrder = ["F7", "A"];

    /// <summary>Stations whose evaluators exist. Grows one increment at a time (RFC 0015 §10).</summary>
    public static readonly HashSet<string> Built = ["F2", "F3", "F4", "F5", "F6", "F1", "F7", "A"];

    public static readonly IReadOnlyDictionary<string, string> StationNames = new Dictionary<string, string>
    {
        ["F2"] = "Planned", ["F3"] = "Written", ["F4"] = "Captured", ["F5"] = "Read",
        ["F6"] = "Clean", ["F1"] = "Verified", ["F7"] = "Pressed", ["A"] = "Audio",
    };

    /// <summary>The laws every session sees at start (RFC 0015 §8). Code, not a document, so there
    /// is one copy and it cannot drift from what the factory enforces.</summary>
    public static readonly string[] Laws =
    [
        "The book is its beats; the world is its entities. Nothing else is stored about the story.",
        "Every story change is a logged Hub call (MCP or prose CLI). Never raw SQL.",
        "Repo changes need an open engine work order whose paths cover them, and a commit that names it.",
        "Done is computed or Hub-validated. Claims do not count.",
        "A decision goes into the world the moment it is made: record_ruling or the entity record, with read-back.",
        "The book is read and written whole: a chapter is a unit of work, never a boundary of sight.",
        "Deterministic checks only. No LLM judges, no votes, no scores.",
        "A failed check is reported, never compensated with a new system.",
        "No override on the read gate. Export only what has been read as it stands.",
        "End every session with /quicksave (session_end): every decision must reference a ruling or order.",
    ];

    public const string Forbidden =
        "FORBIDDEN: new instruments, ledgers, outlines, spines, summaries, reconcilers, votes, LLM judges, --force; " +
        "repo changes outside an open engine order.";

    // ── status ────────────────────────────────────────────────────────────────

    public async Task<BookStatus> StatusAsync(Guid bookId, CancellationToken ct = default)
    {
        var ctx = await LoadAsync(bookId, ct);
        var units = new List<UnitStatus>();
        foreach (var u in ctx.Units)
        {
            var stations = new Dictionary<string, StationResult>();
            foreach (var code in UnitStationOrder)
                stations[code] = Built.Contains(code) ? EvaluateUnit(code, u, ctx) : StationResult.NotBuilt(code);
            units.Add(new UnitStatus(u, stations));
        }
        var book = new Dictionary<string, StationResult>();
        foreach (var code in BookStationOrder)
            book[code] = Built.Contains(code) ? EvaluateBook(code, ctx, units, book) : StationResult.NotBuilt(code);
        return new BookStatus(ctx.BookId, ctx.Slug, ctx.Code, ctx.Title, ctx.Beats.Count,
            ctx.Units.Sum(u => u.Words), units, book, ctx.Metrics);
    }

    /// <summary>For a work order's `factory` check: does <paramref name="station"/> pass for every
    /// unit (unit stations) or for the book (book stations)?</summary>
    public async Task<(bool Ok, string Detail)> StationPassesAsync(Guid bookId, string station, CancellationToken ct = default)
    {
        if (!Built.Contains(station)) return (false, $"{station} is not built.");
        var s = await StatusAsync(bookId, ct);
        if (BookStationOrder.Contains(station))
        {
            var r = s.BookStations[station];
            return (r.Pass, $"{station} {r.State}: {r.Detail}");
        }
        // No units is not "every unit passes": an empty book (no beats yet) closed factory checks
        // and was sent to the press instead of to planning.
        if (s.Units.Count == 0) return (false, $"{station}: {s.Code ?? s.Slug} has no units (no beats) yet.");
        var failing = s.Units.Where(u => !u.Stations[station].Pass).ToList();
        return failing.Count == 0
            ? (true, $"{station} passes for all {s.Units.Count} units of {s.Code ?? s.Slug}.")
            : (false, $"{station} fails for {failing.Count} of {s.Units.Count} units (first: unit {failing[0].Unit.Ordinal} {failing[0].Unit.Heading}).");
    }

    // ── next action ───────────────────────────────────────────────────────────

    public async Task<NextAction> NextAsync(Guid? bookId = null, CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var open = await db.WorkOrders.AsNoTracking().Where(o => o.Status == WorkOrderStatus.Open).ToListAsync(ct);

        if (bookId == null)
        {
            var blocking = FirstActionableBlocking(open);
            if (blocking != null)
            {
                var checks = WorkOrderService.ParseChecks(blocking.ChecksJson).Select(c => c?["type"]?.GetValue<string>()).ToList();
                return new NextAction("order", blocking.Title, blocking.Detail ?? "",
                    [$"work: {blocking.Title}",
                     $"close: prose --order close --id {blocking.Id} [--commit <hash>] [--trx <path>]  (checks: {string.Join(", ", checks)})"],
                    OrderId: blocking.Id);
            }
        }

        var books = bookId is { } only
            ? [only]
            : WorkOrderService.TreeOrder(open).Where(o => o.Kind == WorkOrderKinds.Author && o.NodeId != null)
                .Select(o => o.NodeId!.Value).Distinct().ToList();

        foreach (var b in books)
        {
            var status = await StatusAsync(b, ct);
            foreach (var u in status.Units)
                foreach (var code in UnitStationOrder)
                {
                    var r = u.Stations[code];
                    if (r.State != "fail") continue;
                    return new NextAction("station",
                        $"{status.Code ?? status.Slug} unit {u.Unit.Ordinal} ({u.Unit.Heading}): {code} {StationNames[code]}",
                        r.Detail, CallsFor(code, status, u.Unit), BookId: b, BookSlug: status.Slug, Unit: u.Unit.Ordinal, Station: code);
                }
            foreach (var code in BookStationOrder)
            {
                var r = status.BookStations[code];
                if (r.State != "fail") continue;
                return new NextAction("station", $"{status.Code ?? status.Slug}: {code} {StationNames[code]}", r.Detail,
                    CallsFor(code, status, null), BookId: b, BookSlug: status.Slug, Station: code);
            }
        }

        return new NextAction("none", "Nothing is on the line.",
            "Every open book passes every built station. Ask the author what to work on next (work_order_add, kind author).", []);
    }

    /// <summary>Depth-first through the open tree: the first order inside a blocking subtree that has
    /// no open children. A blocking parent is worked through its children, in SortOrder.</summary>
    public static WorkOrder? FirstActionableBlocking(IReadOnlyCollection<WorkOrder> open)
    {
        var children = open.ToLookup(o => o.ParentId);
        var ids = open.Select(o => o.Id).ToHashSet();
        WorkOrder? Walk(WorkOrder node, bool inBlocking)
        {
            var blocking = inBlocking || node.Blocking;
            var kids = children[node.Id].OrderBy(k => k.SortOrder).ThenBy(k => k.OpenedAt).ToList();
            if (kids.Count == 0) return blocking ? node : null;
            foreach (var k in kids) if (Walk(k, blocking) is { } hit) return hit;
            return null;
        }
        foreach (var root in open.Where(o => o.ParentId == null || !ids.Contains(o.ParentId.Value))
                                 .OrderBy(o => o.SortOrder).ThenBy(o => o.OpenedAt))
            if (Walk(root, false) is { } hit) return hit;
        return null;
    }

    private static IReadOnlyList<string> CallsFor(string code, BookStatus s, FactoryUnit? u) => code switch
    {
        "F2" => [$"plan every beat of unit {u!.Ordinal}: insert_beat(title, description) / update_beat_metadata"],
        "F3" => [$"write the empty beats of unit {u!.Ordinal} in-session and push them: update_beat_text (one door)",
                 "plan-first: restate each written beat's Description against its prose as it stands (update_beat_metadata stamps it current)",
                 "contributions gate: tag every pronoun (entity, or repo=\"none\" with the empty guid), then prose --universe <u> --beat contributions --id <beat> --file <lines.json>"],
        "F6" => [$"prose --universe <u> --read-note list --node {s.Slug}  (open defects) and prose --universe <u> --ruling violations --node {s.Slug}  (law hits)",
                 $"fix each by hand: prose --universe <u> --splice-beats --node {s.Slug} --file <docket.json> (dry run, then --apply)",
                 $"re-read what changed: prose --universe <u> --read-beats --slug {s.Slug} --from {u!.FirstPosition} --to {u.LastPosition} --mark-read --read-by claude",
                 $"resolve each note: prose --universe <u> --read-note resolve --node {s.Slug} --id <noteId>"],
        "F5" => [$"prose --universe <u> --read-beats --slug {s.Slug} --from {u!.FirstPosition} --to {u.LastPosition} --mark-read --read-by claude",
                 $"(MCP after restart) read_beats(idOrSlug:\"{s.Slug}\", from:{u.FirstPosition}, to:{u.LastPosition}, markRead:true, readBy:\"claude\")",
                 "read every beat against the entity records and the book's law; file defects with add_read_note"],
        "F4" => [$"prose --universe <u> --factory capture --node {s.Slug}  (every unresolved name and untagged mention, by beat)",
                 $"untagged mentions: prose --universe <u> --factory capture --node {s.Slug} --retag  (re-saves those beats through the one door; tags only)",
                 "each unresolved name: make it an entity (create_* then set_entity_fields), or record_ruling(kind: incidental, pattern: <the name>) when it intentionally has none"],
        "F1" => [$"prose --universe <u> --verify-entity begin --entity <id from the detail> --node {s.Slug}  (the record and its mention beats)",
                 "examine the record against the book as read; if it is wrong, fix the record (set_character_fields), re-read what that un-reads, begin again",
                 "prose --universe <u> --verify-entity commit --nonce <nonce from begin>"],
        "F7" => [$"metrics: prose --universe <u> --ruling metrics --node {s.Slug}  (cut tics by splice until every author ceiling holds)",
                 $"press: prose --universe <u> --export-node --slug {s.Slug}  (docx, epub, pdf — the read gate must pass; there is no override)"],
        "A" => [$"prose --universe <u> --export-mp3 --slug {s.Slug}  (one ElevenLabs pass, at the pressed book's fingerprint)"],
        _ => [$"see prose --factory status --node {s.Slug}"],
    };

    // ── rendering (hooks and CLI) ─────────────────────────────────────────────

    public static string RenderLine(NextAction a) =>
        a.Kind switch
        {
            "order" => $"FACTORY next: order {a.OrderId?.ToString()[..8]} — {a.Title} | {Forbidden}",
            "station" => $"FACTORY next: {a.Title} — {a.Calls.FirstOrDefault()} | {Forbidden}",
            _ => $"FACTORY: {a.Title} | {Forbidden}",
        };

    public static string RenderBlock(NextAction a, IReadOnlyList<BookStatus> books, SessionStartResult? session = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine("═══ NOVEL FACTORY (RFC 0015) — this is the plan; do not work from memory ═══");
        sb.AppendLine($"NEXT ACTION [{a.Kind}{(a.OrderId is { } oid ? " " + oid : "")}{(a.Station is { } st ? $" {st}" : "")}]: {a.Title}");
        if (!string.IsNullOrWhiteSpace(a.Detail)) sb.AppendLine($"  {a.Detail}");
        foreach (var c in a.Calls) sb.AppendLine($"  do: {c}");
        if (books.Count > 0)
        {
            sb.AppendLine("BOOKS ON THE LINE:");
            foreach (var b in books)
            {
                var parts = UnitStationOrder.Select(code =>
                {
                    if (!Built.Contains(code)) return $"{code} not built";
                    var pass = b.Units.Count(u => u.Stations[code].Pass);
                    return $"{code} {pass}/{b.Units.Count}";
                }).Concat(BookStationOrder.Select(code =>
                    Built.Contains(code) ? $"{code} {b.BookStations[code].State}" : $"{code} not built"));
                sb.AppendLine($"  {b.Code ?? b.Slug} ({b.Units.Count} units, {b.Beats} beats, {b.Words:N0} words): {string.Join(" · ", parts)}");
                if (b.Metrics is { Metrics.Count: > 0 } m)
                    sb.AppendLine("    metrics (book-wide): " + string.Join(" · ", m.Metrics.Select(x =>
                        $"{Short(x.Text)} {x.Count}/{x.Max} {(x.Pass ? "✓" : "✗")}")));
            }
        }
        if (session != null)
        {
            sb.AppendLine($"THIS SESSION: {session.SessionId}");
            if (session.LastSummaryJson != null) sb.AppendLine($"LAST SESSION (ended {session.LastEndedAt:u}): {session.LastSummaryJson}");
            foreach (var (id, at) in session.OtherOpenSessions)
                sb.AppendLine($"OTHER OPEN SESSION: {id} started {at:u} (another session may be working in this tree)");
        }
        sb.AppendLine("LAWS:");
        for (var i = 0; i < Laws.Length; i++) sb.AppendLine($"  {i + 1}. {Laws[i]}");
        sb.AppendLine(Forbidden);
        return sb.ToString();
    }

    /// <summary>The books an open author order has put on the line, in tree order.</summary>
    public async Task<IReadOnlyList<Guid>> BooksOnTheLineAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var open = await db.WorkOrders.AsNoTracking().Where(o => o.Status == WorkOrderStatus.Open).ToListAsync(ct);
        return WorkOrderService.TreeOrder(open).Where(o => o.Kind == WorkOrderKinds.Author && o.NodeId != null)
            .Select(o => o.NodeId!.Value).Distinct().ToList();
    }

    // ── evaluation ────────────────────────────────────────────────────────────

    private sealed record BeatRow(Guid Id, int Number, string Text, string? TextHash, string? Title, string? Description,
        string? DescriptionHash = null, string Kind = "prose")
    {
        public string? DescriptionState => Beat.SummaryTrustState(Description, DescriptionHash, TextHash);
    }

    /// <summary>A plan edge this book holds: a plant/payoff registered on the book (or under it), or on
    /// a series above it with an end in this book. An end is null until bound — and again when its beat
    /// is deleted (DeleteBeatsAsync clears it; the foreign key never lets an id dangle).</summary>
    private sealed record PlanEdge(Guid Id, string Plant, Guid? PlantBeatId, Guid? PayoffBeatId);

    private sealed class BookContext
    {
        public Guid BookId;
        public string Slug = "";
        public string? Code;
        public string Title = "";
        public List<FactoryUnit> Units = [];
        public Dictionary<Guid, BeatRow> Beats = [];
        public Dictionary<Guid, UnreadBeat> Unread = [];
        public Dictionary<Guid, int> OpenDefects = [];
        public ILookup<Guid, LawHit> LawHits = Array.Empty<LawHit>().ToLookup(h => h.BeatId);
        public MetricsResult? Metrics;
        // F1: what each beat tags (from its own text), the tagged entities as they stand, the
        // fingerprint of each one's mentions in this book, and the verifications on file.
        public Dictionary<Guid, List<Guid>> Tags = [];
        public Dictionary<Guid, (string Name, DateTime ModifiedAt)> Entities = [];
        public Dictionary<Guid, string> Fingerprints = [];
        public Dictionary<Guid, EntityVerification> Verified = [];
        public CaptureReport? Capture;
        // F7 / A: the book's fingerprint now, and the latest press of each format.
        public string Fingerprint = "";
        public Dictionary<string, ExportRecord> Exports = [];
        // F6 on a historical book: the note numbers a beat cites that have no entry, and the entry
        // number a Notes beat holds that nothing cites (docs/NONFICTION.md §1a). Empty for any other book.
        public bool Historical;
        public Dictionary<Guid, List<int>> CitedWithoutEntry = [];
        public Dictionary<Guid, int> UncitedEntries = [];
        // The plan-first gate (a `gate` ruling on the book, a series above it, or the universe):
        // strict F3, and the plan edges checked in F7 (an unbound end).
        public bool PlanFirst;
        public List<PlanEdge> Edges = [];
        // The contributions gate (WO:01a13278): each prose beat's pronouns and contribution lines.
        public bool Contributions;
        public Dictionary<Guid, ContributionCheck> ContributionChecks = [];
    }

    private async Task<BookContext> LoadAsync(Guid bookId, CancellationToken ct)
    {
        var ctx = new BookContext { BookId = bookId };
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            var node = await db.Nodes.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(n => n.Id == bookId, ct)
                       ?? throw new InvalidOperationException($"Node {bookId} not found.");
            ctx.Slug = node.Slug;
            ctx.Code = node.NodeCode;
            ctx.Title = node.Title;
            ctx.Historical = node.NarrativeMode == NarrativeModes.Historical;
        }

        var sp = await spine.GetAsync(bookId, ct);
        var ids = sp.Chapters.SelectMany(c => c.Beats.Select(b => b.BeatId)).ToList();
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            ctx.Beats = (await db.Beats.AsNoTracking().Where(b => ids.Contains(b.Id))
                    .Select(b => new { b.Id, b.Number, b.Text, b.TextHash, b.Title, b.Description, b.DescriptionHash, b.Kind }).ToListAsync(ct))
                .ToDictionary(b => b.Id, b => new BeatRow(b.Id, b.Number, b.Text ?? "", b.TextHash, b.Title, b.Description, b.DescriptionHash, b.Kind ?? "prose"));

            ctx.Tags = ctx.Beats.Values.ToDictionary(b => b.Id, b => BeatMarkup.ExtractEntityGuids(b.Text).ToList());
            var tagged = ctx.Tags.Values.SelectMany(t => t).Distinct().ToList();
            // Not archived: F1 demanded verification of a merged-away record whose old tag was stale.
            ctx.Entities = (await db.Entities.IgnoreQueryFilters().AsNoTracking().Where(e => tagged.Contains(e.Id) && e.Status != "archived")
                    .Select(e => new { e.Id, e.Name, e.ModifiedAt }).ToListAsync(ct))
                .ToDictionary(e => e.Id, e => (e.Name, e.ModifiedAt));
            ctx.Fingerprints = EntityVerificationService.Fingerprints(ctx.Beats.Values.Select(b => (b.Id, b.Text, b.TextHash)));
            ctx.Verified = await db.EntityVerifications.AsNoTracking().Where(v => v.BookId == bookId)
                .ToDictionaryAsync(v => v.EntityId, ct);
        }
        foreach (var ch in sp.Chapters)
        {
            if (ch.Beats.Count == 0) continue;
            ctx.Units.Add(new FactoryUnit(ch.Ordinal, ch.NodeId, ch.Heading, ch.Beats.Select(b => b.BeatId).ToList(),
                ch.Beats.Min(b => b.Ordinal), ch.Beats.Max(b => b.Ordinal), ch.WordCount));
        }

        if (ctx.Historical) MatchNotes(sp, ctx);

        var read = await gate.GetStatusAsync(bookId, ct);
        ctx.Unread = read.Unread.ToDictionary(u => u.BeatId);

        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            ctx.OpenDefects = (await db.BeatReadNotes.AsNoTracking()
                    .Where(n => ids.Contains(n.BeatId) && n.Kind == "defect" && n.Status == "open")
                    .GroupBy(n => n.BeatId).Select(g => new { g.Key, N = g.Count() }).ToListAsync(ct))
                .ToDictionary(x => x.Key, x => x.N);
        }
        ctx.PlanFirst = await rulings.GateOnAsync(bookId, RulingGates.PlanFirst, ct);
        if (ctx.PlanFirst) ctx.Edges = await LoadEdgesAsync(bookId, ids, ct);
        ctx.Contributions = await rulings.GateOnAsync(bookId, RulingGates.Contributions, ct);
        if (ctx.Contributions)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var taggedIds = ctx.Tags.Values.SelectMany(t => t).Distinct().ToList();
            // Same rule as BeatContributionService.TaggedCharactersAsync: a stray Character row
            // under a non-character entity (PRS-T186) must not demand a line.
            var characters = (await (from c in db.Set<Character>().AsNoTracking().IgnoreQueryFilters()
                                     join e in db.Set<Entity>().AsNoTracking().IgnoreQueryFilters() on c.Id equals e.Id
                                     where taggedIds.Contains(c.Id) && e.EntityType == "character"
                                     select c.Id).ToListAsync(ct)).ToHashSet();
            var rows = (await db.BeatContributions.AsNoTracking().Where(c => ids.Contains(c.BeatId))
                    .Select(c => new { c.BeatId, c.EntityId, c.TextHash }).ToListAsync(ct))
                .ToLookup(r => r.BeatId, r => (r.EntityId, r.TextHash));
            foreach (var b in ctx.Beats.Values.Where(b => b.Kind == "prose" && HasText(b)))
                ctx.ContributionChecks[b.Id] = BeatContributionService.Check(b.Text, b.TextHash,
                    ctx.Tags[b.Id].Where(characters.Contains).ToHashSet(), rows[b.Id].ToList());
        }
        ctx.LawHits = (await rulings.FindLawViolationsAsync(bookId, ct)).ToLookup(h => h.BeatId);
        ctx.Metrics = await metrics.ComputeAsync(bookId, ct);
        ctx.Capture = await capture.ScanAsync(bookId, ct);
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            ctx.Fingerprint = await BookFingerprint.ComputeAsync(db, bookId, ct);
            ctx.Exports = (await db.Exports.AsNoTracking().Where(e => e.BookId == bookId).ToListAsync(ct))
                .GroupBy(e => e.Format).ToDictionary(g => g.Key, g => g.OrderByDescending(e => e.At).First());
        }
        return ctx;
    }

    private static void MatchNotes(BookSpineService.BookSpine sp, BookContext ctx)
    {
        var entries = new Dictionary<Guid, int>();
        var citations = new Dictionary<Guid, HashSet<int>>();
        foreach (var ch in sp.Chapters)
        {
            var notes = NumberedNotes.IsNotesChapter(ch.Title) || NumberedNotes.IsNotesChapter(ch.Heading);
            foreach (var id in ch.Beats.Select(b => b.BeatId))
            {
                if (!ctx.Beats.TryGetValue(id, out var beat)) continue;
                if (notes && NumberedNotes.EntryNumber(beat.Text) is { } n) entries[id] = n;
                citations[id] = NumberedNotes.Citations(beat.Text, notes);
            }
        }
        var held = entries.Values.ToHashSet();
        var cited = citations.Values.SelectMany(c => c).ToHashSet();
        ctx.CitedWithoutEntry = citations.Select(c => (c.Key, Missing: c.Value.Where(n => !held.Contains(n)).Order().ToList()))
            .Where(x => x.Missing.Count > 0).ToDictionary(x => x.Key, x => x.Missing);
        ctx.UncitedEntries = entries.Where(e => !cited.Contains(e.Value)).ToDictionary(e => e.Key, e => e.Value);
    }

    /// <summary>The plan edges this book holds: every plant/payoff registered on the book or under
    /// it, plus those registered on an ancestor (a series) with an end among the book's beats.</summary>
    private async Task<List<PlanEdge>> LoadEdgesAsync(Guid bookId, List<Guid> bookBeatIds, CancellationToken ct)
    {
        var own = await new PlantPayoffService(dbFactory).GetByNodeAsync(bookId, ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var ancestors = new List<Guid>();
        var parent = await db.Nodes.IgnoreQueryFilters().AsNoTracking().Where(n => n.Id == bookId).Select(n => n.ParentNodeId).FirstOrDefaultAsync(ct);
        while (parent is { } p && !ancestors.Contains(p) && p != bookId)
        {
            ancestors.Add(p);
            parent = await db.Nodes.IgnoreQueryFilters().AsNoTracking().Where(n => n.Id == p).Select(n => n.ParentNodeId).FirstOrDefaultAsync(ct);
        }
        var inBook = bookBeatIds.ToHashSet();
        var series = ancestors.Count == 0 ? [] : await db.PlantPayoffs.AsNoTracking()
            .Where(pp => ancestors.Contains(pp.NodeId)).ToListAsync(ct);
        var pairs = own.Concat(series.Where(pp => (pp.PlantBeatId is { } a && inBook.Contains(a)) || (pp.PayoffBeatId is { } b && inBook.Contains(b))))
            .DistinctBy(pp => pp.Id).ToList();
        return pairs.Select(pp => new PlanEdge(pp.Id, pp.PlantDescription, pp.PlantBeatId, pp.PayoffBeatId)).ToList();
    }

    private static StationResult EvaluateUnit(string code, FactoryUnit u, BookContext ctx)
    {
        var beats = u.BeatIds.Select(id => ctx.Beats.GetValueOrDefault(id)).Where(b => b != null).Select(b => b!).ToList();
        switch (code)
        {
            case "F2":
            {
                if (beats.Count == 0) return new(code, "fail", "the unit has no beats.");
                var unplanned = beats.Where(b => !HasText(b) && (string.IsNullOrWhiteSpace(b.Title) || string.IsNullOrWhiteSpace(b.Description))).ToList();
                return unplanned.Count == 0
                    ? new(code, "pass", $"{beats.Count} beats planned or written.")
                    : new(code, "fail", $"{unplanned.Count} beat(s) have neither text nor a title and description (first #{unplanned[0].Number}).");
            }
            case "F3":
            {
                var empty = beats.Where(b => !HasText(b)).ToList();
                if (empty.Count > 0)
                    return new(code, "fail", $"{empty.Count} of {beats.Count} beat(s) have no prose yet (first #{empty[0].Number}).");
                // Plan-first: a beat is written only when it carries its plan, confirmed against its
                // prose as it stands (DescriptionState current). Front matter carries no plan.
                if (ctx.PlanFirst)
                {
                    var prose = beats.Where(b => b.Kind == "prose").ToList();
                    var missing = prose.Where(b => b.DescriptionState == null).ToList();
                    var unreconciled = prose.Where(b => b.DescriptionState == "unverified").ToList();
                    var stale = prose.Where(b => b.DescriptionState == "stale").ToList();
                    var bad = missing.Concat(unreconciled).Concat(stale).OrderBy(b => u.BeatIds.ToList().IndexOf(b.Id)).ToList();
                    if (bad.Count > 0)
                        return new(code, "fail", $"plan not reconciled with the prose in {bad.Count} of {prose.Count} beat(s): " +
                            $"{missing.Count} missing a plan, {unreconciled.Count} unreconciled, {stale.Count} stale (first #{bad[0].Number}). " +
                            "Restate each beat's Description against its prose: update_beat_metadata.");
                }
                // Contributions: every pronoun tagged, and one line per tagged character written
                // against the prose as it stands (WO:01a13278).
                if (ctx.Contributions)
                {
                    var checks = u.BeatIds.Where(ctx.ContributionChecks.ContainsKey)
                        .Select(id => (Beat: ctx.Beats[id], C: ctx.ContributionChecks[id])).ToList();
                    var bad = checks.Where(x => !x.C.Ok).ToList();
                    if (bad.Count > 0)
                        return new(code, "fail", $"contributions incomplete in {bad.Count} of {checks.Count} beat(s): " +
                            $"{bad.Sum(x => x.C.UntaggedPronouns.Count)} untagged pronoun(s), {bad.Sum(x => x.C.Missing.Count)} missing line(s), " +
                            $"{bad.Sum(x => x.C.Extra.Count)} extra, {bad.Sum(x => x.C.Stale.Count)} stale (first #{bad[0].Beat.Number}).");
                }
                return new(code, "pass", $"{beats.Count} beats written.");
            }
            case "F4":
            {
                var cap = ctx.Capture!;
                var unresolved = u.BeatIds.Sum(id => cap.ByBeat.GetValueOrDefault(id).Unresolved);
                var untagged = u.BeatIds.Sum(id => cap.ByBeat.GetValueOrDefault(id).Untagged);
                if (unresolved == 0 && untagged == 0) return new(code, "pass", "every name in the unit is an entity, a tag, or an incidental ruling.");
                var inUnit = u.BeatIds.ToHashSet();
                var parts = new List<string>();
                if (unresolved > 0)
                {
                    // By beat id: matching on beat Number named a name from another unit whose
                    // beat merely shared a number with one of this unit's.
                    var first = cap.Unresolved.First(n => n.BeatIds.Any(inUnit.Contains));
                    parts.Add($"{unresolved} unresolved name use(s), first \"{first.Name}\" ({first.Beats} beats in the book)");
                }
                if (untagged > 0)
                {
                    var first = cap.Untagged.First(t => inUnit.Contains(t.BeatId));
                    parts.Add($"{untagged} untagged mention(s) of known entities, first {first.EntityName} in #{first.Number}");
                }
                return new(code, "fail", string.Join("; ", parts) + ".");
            }
            case "F5":
            {
                var unread = u.BeatIds.Where(ctx.Unread.ContainsKey).Select(id => ctx.Unread[id]).ToList();
                if (unread.Count == 0) return new(code, "pass", $"all {u.BeatIds.Count} beats read as they stand.");
                var why = string.Join(", ", unread.GroupBy(x => x.Reason).Select(g => $"{g.Count()} {g.Key}"));
                return new(code, "fail", $"{unread.Count} of {u.BeatIds.Count} beats unread ({why}); positions {ReadGateService.Runs(unread.Select(x => x.Position))}.");
            }
            case "F6":
            {
                var defects = u.BeatIds.Sum(id => ctx.OpenDefects.GetValueOrDefault(id));
                var hits = u.BeatIds.SelectMany(id => ctx.LawHits[id]).ToList();
                var noEntry = u.BeatIds.SelectMany(id => (ctx.CitedWithoutEntry.GetValueOrDefault(id) ?? []).Select(n => (Note: n, BeatId: id))).ToList();
                var uncited = u.BeatIds.Where(ctx.UncitedEntries.ContainsKey).Select(id => ctx.UncitedEntries[id]).ToList();
                if (defects == 0 && hits.Count == 0 && noEntry.Count == 0 && uncited.Count == 0)
                    return new(code, "pass", ctx.Historical
                        ? "no open defects, no law violations, and every numbered note matches its entry."
                        : "no open defects and no law violations.");
                var parts = new List<string>();
                if (defects > 0) parts.Add($"{defects} open defect note(s)");
                if (hits.Count > 0) parts.Add($"{hits.Count} law hit(s), first #{hits[0].Number} \"{hits[0].Match}\" ({Short(hits[0].RulingText)})");
                if (noEntry.Count > 0)
                    parts.Add($"{noEntry.Count} note citation(s) with no entry in the Notes chapter, first [{noEntry[0].Note}] in #{ctx.Beats[noEntry[0].BeatId].Number}");
                if (uncited.Count > 0) parts.Add($"{uncited.Count} note entry(ies) that nothing cites, first [{uncited[0]}]");
                return new(code, "fail", string.Join("; ", parts) + ".");
            }
            case "F1":
            {
                var tagged = beats.SelectMany(b => ctx.Tags.GetValueOrDefault(b.Id) ?? []).Distinct()
                    .Where(ctx.Entities.ContainsKey).ToList();
                if (tagged.Count == 0) return new(code, "pass", "no entities are tagged in this unit.");
                var unverified = tagged.Where(e => !(ctx.Verified.TryGetValue(e, out var v)
                    && v.RecordModifiedAt == ctx.Entities[e].ModifiedAt
                    && v.MentionsFingerprint == ctx.Fingerprints.GetValueOrDefault(e))).ToList();
                if (unverified.Count == 0) return new(code, "pass", $"all {tagged.Count} tagged entities verified against the book as it stands.");
                // Verification follows the full read: a record is examined against every beat that
                // mentions it, so until the whole book reads as it stands this station waits. Waiting
                // is not failing — factory_next moves on to the reading instead of stalling here [RT#1].
                if (ctx.Unread.Count > 0)
                    return new(code, "waiting", $"{unverified.Count} of {tagged.Count} tagged entities unverified; verification follows the full read ({ctx.Unread.Count} beats of the book unread).");
                var first = unverified[0];
                return new(code, "fail", $"{unverified.Count} of {tagged.Count} tagged entities are not verified as they stand; first: {ctx.Entities[first].Name} ({first}). " +
                    $"Others: {string.Join(", ", unverified.Skip(1).Take(6).Select(e => ctx.Entities[e].Name))}{(unverified.Count > 7 ? ", …" : "")}");
            }
            default:
                return StationResult.NotBuilt(code);
        }
    }

    private static string Short(string s) => s.Length <= 70 ? s : s[..70] + "…";

    private static StationResult EvaluateBook(string code, BookContext ctx, IReadOnlyList<UnitStatus> units,
        IReadOnlyDictionary<string, StationResult> earlier)
    {
        switch (code)
        {
            case "F7":
            {
                if (units.Count == 0) return new(code, "waiting", "the book has no units (no beats) yet; plan it first.");
                // A plan promise that points at nothing is known before the line is through.
                if (ctx.PlanFirst && ctx.Edges.Where(e => e.PlantBeatId == null || e.PayoffBeatId == null).ToList() is { Count: > 0 } unbound)
                    return new(code, "fail", $"{unbound.Count} plan edge(s) have an unbound end (first: plant/payoff {unbound[0].Id}, \"{Short(unbound[0].Plant)}\"); " +
                        "bind it (link_plant_beat / link_payoff_beat) or bring it to the author to drop.");
                var red = units.Where(u => UnitStationOrder.Any(s => !u.Stations[s].Pass)).ToList();
                if (red.Count > 0)
                {
                    var first = red[0];
                    var station = UnitStationOrder.First(s => !first.Stations[s].Pass);
                    return new(code, "waiting", $"{red.Count} of {units.Count} units are not through the line yet (first: unit {first.Unit.Ordinal}, {station}).");
                }
                if (ctx.Metrics is { GatePasses: false } m)
                    return new(code, "fail", "the author's metric ceilings are exceeded: " + string.Join(" · ",
                        m.Metrics.Where(x => x.AuthorSourced && !x.Pass).Select(x => $"{Short(x.Text)} {x.Count}/{x.Max}")) + ".");
                var stale = ExportRecorder.BookFormats
                    .Where(f => !ctx.Exports.TryGetValue(f, out var e) || e.BookFingerprint != ctx.Fingerprint).ToList();
                if (stale.Count > 0)
                    return new(code, "fail", $"not pressed at the book as it stands: {string.Join(", ", stale)} missing or older than the current prose.");
                return new(code, "pass", $"V{ctx.Exports["docx"].Version} pressed at the current fingerprint (docx, epub, pdf).");
            }
            case "A":
            {
                if (!earlier.TryGetValue("F7", out var f7) || !f7.Pass)
                    return new(code, "waiting", "audio is pressed from a pressed book (F7).");
                var audio = new[] { "mp3", "wav" }.Select(f => ctx.Exports.GetValueOrDefault(f)).Where(e => e != null)
                    .OrderByDescending(e => e!.At).FirstOrDefault();
                return audio != null && audio.BookFingerprint == ctx.Fingerprint
                    ? new(code, "pass", $"audio V{audio.Version} at the current fingerprint: {Path.GetFileName(audio.Path)}.")
                    : new(code, "fail", "no audio at the current fingerprint.");
            }
            default:
                return StationResult.NotBuilt(code);
        }
    }

    private static bool HasText(BeatRow b) => !string.IsNullOrWhiteSpace(BeatMarkup.StripEntityTags(b.Text));
}
