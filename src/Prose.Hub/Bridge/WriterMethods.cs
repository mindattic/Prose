using System.Globalization;
using MindAttic.Components.Electron.Host;
using Prose.Core.Services;
using Prose.Core.Services.Discussion;
using Prose.Core.Ui;
using Prose.Hub.Bridge.Generated;

namespace Prose.Hub.Hosting;

/// <summary>
/// The writer methods of the generated <see cref="IProseMethods"/> contract, each a thin call into
/// <see cref="WriterService"/>: navigation (PRS-T1565: writer.books, writer.spine, writer.beat, writer.previousText
/// and writer.sessions) and editing (PRS-T1568: writer.save, writer.setIntent, writer.saveGate, writer.checkBook,
/// writer.dismissGateFinding, writer.split and writer.delete), plus find (PRS-T1715: writer.find and writer.findCoverage) over
/// <see cref="BeatSearchService"/>. WriterService is resolved from the call's own scope, so its flow-universe pin belongs
/// to this one call and the hub.* methods never build it.
/// </summary>
public sealed partial class ProseBridgeMethods
{
    private WriterService Writer => services.GetRequiredService<WriterService>();

    private BeatSearchService BeatSearch => services.GetRequiredService<BeatSearchService>();

    /// <summary>The books the Writer can open (WriterService.ListBooksAsync).</summary>
    public async Task<WriterBooks> WriterBooksAsync(WriterBooksParams parameters, CancellationToken cancellationToken)
    {
        var books = await Writer.ListBooksAsync(cancellationToken);
        return new WriterBooks(books.Select(b => new WriterBook(BridgeIds.Format(b.Id), b.Slug, b.Title, b.NodeCode)).ToList());
    }

    /// <summary>A book's beats in reading order (WriterService.GetSpineAsync).</summary>
    public async Task<WriterSpine> WriterSpineAsync(WriterSpineParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var spine = await Writer.GetSpineAsync(bookNodeId, cancellationToken);
        return new WriterSpine(spine.Select(s => new WriterSpineItem(
            BridgeIds.Format(s.BeatId), BridgeIds.Format(s.ChapterNodeId), s.Ordinal, s.Label, s.ChapterTitle,
            s.Summary, s.Words, s.Empty)).ToList());
    }

    /// <summary>Opens one beat; beat is null when it is gone (WriterService.GetBeatAsync).</summary>
    public async Task<WriterBeatResult> WriterBeatAsync(WriterBeatParams parameters, CancellationToken cancellationToken)
    {
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        var beat = await Writer.GetBeatAsync(beatId, cancellationToken);
        return new WriterBeatResult(beat is null ? null : ToContract(beat));
    }

    /// <summary>The beat's text before its last save (WriterService.PreviousBeatTextAsync).</summary>
    public async Task<WriterPreviousText> WriterPreviousTextAsync(WriterPreviousTextParams parameters, CancellationToken cancellationToken)
    {
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        return new WriterPreviousText(await Writer.PreviousBeatTextAsync(beatId, cancellationToken));
    }

    /// <summary>Other sessions that have the book open (WriterService.OpenSessionsAsync).</summary>
    public async Task<WriterSessions> WriterSessionsAsync(WriterSessionsParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var sessions = await Writer.OpenSessionsAsync(bookNodeId, cancellationToken);
        return new WriterSessions(sessions.Select(s => new WriterOtherSession(s.Label, s.Kind, BridgeTimes.Format(s.StartedAt))).ToList());
    }

    /// <summary>
    /// Saves a beat (WriterService.SaveBeatAsync). Malformed markup is a result (problems), not an error. A beat that
    /// was saved elsewhere since expectedUpdatedAt answers <see cref="JsonRpcErrorCodes.Conflict"/>, whose data
    /// carries the beat as it is stored now, so the client can offer "keep mine or reload" without another call.
    /// </summary>
    public async Task<WriterSaveResult> WriterSaveAsync(WriterSaveParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        // A missing text would otherwise be stored as an empty beat.
        var text = Required(parameters.Text, "text");
        var expected = BridgeTimes.Parse(parameters.ExpectedUpdatedAt, "expectedUpdatedAt");
        await RequireBeatAsync(beatId, cancellationToken);

        try
        {
            var saved = await Writer.SaveBeatAsync(bookNodeId, beatId, text, expected, parameters.DeferAnalysis, cancellationToken);
            return new WriterSaveResult(saved.Changed, ToContract(saved.Beat), saved.Tags.Added, saved.Tags.Removed,
                saved.Problems.Select(p => new WriterMarkupProblem(p.Offset, p.Message)).ToList());
        }
        catch (BeatConflictException)
        {
            var current = await RequireBeatAsync(beatId, cancellationToken);
            throw new HostMethodException(JsonRpcErrorCodes.Conflict, "The beat was changed elsewhere since it was opened.",
                new { beat = ToContract(current) });
        }
    }

    /// <summary>Sets a beat's intent line; a blank one clears it (WriterService.SetBeatIntentAsync).</summary>
    public async Task<ProseDone> WriterSetIntentAsync(WriterSetIntentParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        var intent = Required(parameters.Intent, "intent");
        await RequireBeatAsync(beatId, cancellationToken);
        await Writer.SetBeatIntentAsync(bookNodeId, beatId, intent, cancellationToken);
        return new ProseDone(true);
    }

    /// <summary>Runs the save gate on a beat; it may make one paid model call (WriterService.RunSaveGateAsync).</summary>
    public async Task<WriterSaveGateResult> WriterSaveGateAsync(WriterSaveGateParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        // Without this a deleted beat would come back as a clean gate.
        await RequireBeatAsync(beatId, cancellationToken);
        var gate = await Writer.RunSaveGateAsync(bookNodeId, beatId, cancellationToken);
        return new WriterSaveGateResult(gate.Blocking.Select(ToContract).ToList(), gate.Cost, gate.Checked);
    }

    /// <summary>Runs the free exact checks over a book, or the beats changed since a time (WriterService.CheckBookAsync).</summary>
    public async Task<WriterBookCheckResult> WriterCheckBookAsync(WriterCheckBookParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        DateTime? since = parameters.Since is null ? null : BridgeTimes.Parse(parameters.Since, "since");
        var check = await Writer.CheckBookAsync(bookNodeId, since, cancellationToken);
        return new WriterBookCheckResult(check.Checked, check.Total,
            check.Findings.Select(f => new WriterBookFinding(f.Number, ToContract(f.Finding))).ToList());
    }

    /// <summary>Dismisses one gate finding on a beat at its current wording (WriterService.DismissGateFindingAsync).</summary>
    public async Task<ProseDone> WriterDismissGateFindingAsync(WriterDismissGateFindingParams parameters, CancellationToken cancellationToken)
    {
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        var finding = Required(parameters.Mismatch, "mismatch");
        var mismatch = new Mismatch(Required(finding.Kind, "mismatch.kind"), Required(finding.Headline, "mismatch.headline"),
            finding.Detail, finding.Fork ?? []);
        await RequireBeatAsync(beatId, cancellationToken);
        await Writer.DismissGateFindingAsync(beatId, mismatch, parameters.Note, cancellationToken);
        return new ProseDone(true);
    }

    /// <summary>Splits a beat at an offset into its stored text, or near the middle without one (WriterService.SplitBeatAsync).</summary>
    public async Task<WriterBeatCreated> WriterSplitAsync(WriterSplitParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var chapterNodeId = BridgeIds.Parse(parameters.ChapterNodeId, "chapterNodeId");
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        if (parameters.SplitPosition is < 0 or > int.MaxValue)
        {
            throw BridgeParams.Invalid("splitPosition", "must be a character offset into the beat.");
        }

        await RequireBeatAsync(beatId, cancellationToken);
        try
        {
            var created = parameters.SplitPosition is { } position
                ? await Writer.SplitBeatAsync(bookNodeId, chapterNodeId, beatId, (int)position, cancellationToken)
                : await Writer.SplitBeatAsync(bookNodeId, chapterNodeId, beatId, cancellationToken);
            return new WriterBeatCreated(BridgeIds.Format(created.Id));
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            throw new HostMethodException(JsonRpcErrorCodes.Refused, ex.Message);
        }
    }

    /// <summary>Deletes a beat from its chapter (WriterService.DeleteBeatAsync).</summary>
    public async Task<ProseDone> WriterDeleteAsync(WriterDeleteParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var chapterNodeId = BridgeIds.Parse(parameters.ChapterNodeId, "chapterNodeId");
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        await RequireBeatAsync(beatId, cancellationToken);
        try
        {
            await Writer.DeleteBeatAsync(bookNodeId, chapterNodeId, beatId, cancellationToken);
            return new ProseDone(true);
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            throw new HostMethodException(JsonRpcErrorCodes.Refused, ex.Message);
        }
    }

    /// <summary>Finds exact text across a book for writer.find, one hit per beat (BeatSearchService.SearchAsync).</summary>
    public async Task<WriterFindResult> WriterFindAsync(WriterFindParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        // The service answers a blank query with "0 beats scanned", which reads as an empty book.
        if (string.IsNullOrWhiteSpace(parameters.Query)) throw BridgeParams.Invalid("query", "must not be blank.");

        var found = await BeatSearch.SearchAsync(bookNodeId, parameters.Query, parameters.MatchCase ?? false,
            parameters.WholeWord ?? false, ct: cancellationToken);
        return new WriterFindResult(
            found.Hits.Select(h => new WriterFindHit(BridgeIds.Format(h.BeatId), h.Number, h.ChapterTitle, h.PlaceName,
                h.Excerpt, h.MatchStart, h.MatchLength, h.MatchesInBeat)).ToList(),
            found.Scanned, found.TotalMatches, found.Truncated);
    }

    /// <summary>How much of a book the semantic index covers (BeatSearchService.CoverageAsync).</summary>
    public async Task<WriterFindCoverage> WriterFindCoverageAsync(WriterFindCoverageParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var coverage = await BeatSearch.CoverageAsync(bookNodeId, cancellationToken);
        return new WriterFindCoverage(coverage.Indexed, coverage.Total);
    }

    /// <summary>The beat as stored, or a typed <see cref="JsonRpcErrorCodes.NotFound"/> error when it is gone.</summary>
    private async Task<WriterService.OpenBeat> RequireBeatAsync(Guid beatId, CancellationToken cancellationToken) =>
        await Writer.GetBeatAsync(beatId, cancellationToken)
        ?? throw new HostMethodException(JsonRpcErrorCodes.NotFound, "The beat no longer exists.", new { beatId = BridgeIds.Format(beatId) });

    /// <summary>The structural edits refuse with a plain InvalidOperationException; its subclasses are real faults.</summary>
    private static bool IsRefusal(Exception ex) => ex.GetType() == typeof(InvalidOperationException);

    private static T Required<T>(T? value, string field) where T : class =>
        value ?? throw BridgeParams.Invalid(field, "is required.");

    private static WriterMismatch ToContract(Mismatch mismatch) =>
        new(mismatch.Kind, mismatch.Headline, mismatch.Detail, mismatch.Fork);

    /// <summary>
    /// The contract shape of an open beat. updatedAt keeps every tick (round-trip form), because writer.save hands
    /// it back as the concurrency token and a truncated time would read as a conflict.
    /// </summary>
    internal static WriterOpenBeat ToContract(WriterService.OpenBeat beat) => new(
        BridgeIds.Format(beat.Id),
        BridgeIds.Format(beat.ChapterNodeId),
        beat.Text,
        BridgeTimes.Format(beat.UpdatedAt),
        beat.Version,
        beat.Number,
        beat.Description,
        beat.DescriptionState);
}

/// <summary>GUID strings on the wire: written as plain lowercase "D" form, read back with a typed invalid-params error.</summary>
internal static class BridgeIds
{
    internal static string Format(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    /// <summary>Parses <paramref name="value"/> as a GUID; a bad one answers -32602 naming <paramref name="field"/>.</summary>
    internal static Guid Parse(string? value, string field) =>
        Guid.TryParse(value, out var id)
            ? id
            : throw BridgeParams.Invalid(field, "must be a GUID.");
}

/// <summary>The typed invalid-params error (-32602) every hand-checked parameter answers with.</summary>
internal static class BridgeParams
{
    internal static HostMethodException Invalid(string field, string problem) =>
        new(JsonRpcErrorCodes.InvalidParams, $"{field} {problem}", new { fields = new[] { field } });
}

/// <summary>Times on the wire: ISO 8601 UTC with full precision (a time stored without a kind is taken as UTC).</summary>
internal static class BridgeTimes
{
    /// <summary>Parses an ISO 8601 time as UTC (one without an offset is taken as UTC); a bad one answers -32602 naming <paramref name="field"/>.</summary>
    internal static DateTime Parse(string? value, string field) =>
        DateTime.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time)
            ? time
            : throw BridgeParams.Invalid(field, "must be an ISO 8601 time.");

    internal static string Format(DateTime time)
    {
        var utc = time.Kind switch
        {
            DateTimeKind.Utc => time,
            DateTimeKind.Local => time.ToUniversalTime(),
            _ => DateTime.SpecifyKind(time, DateTimeKind.Utc),
        };
        return utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
    }
}
