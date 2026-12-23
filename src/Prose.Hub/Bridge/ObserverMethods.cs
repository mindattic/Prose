using Prose.Hub.Bridge.Generated;
using Prose.Hub.Contracts;

namespace Prose.Hub.Hosting;

/// <summary>
/// The observer read methods of the generated <see cref="IProseMethods"/> contract (PRS-T1590), each a thin call into
/// <see cref="ObserverQueries"/>, resolved from the call's own scope. The live events and the subscription methods are
/// in ObservabilityEvents.cs.
/// </summary>
public sealed partial class ProseBridgeMethods
{
    private ObserverQueries Observer => services.GetRequiredService<ObserverQueries>();

    /// <summary>The Hub's live log tail (ObserverQueries.GetRecentLogsAsync).</summary>
    public async Task<ObserverRecentLogs> ObserverRecentLogsAsync(ObserverRecentLogsParams parameters, CancellationToken cancellationToken)
    {
        var lines = await Observer.GetRecentLogsAsync(ObserverCount(parameters.Take ?? 200, "take"));
        return new ObserverRecentLogs(lines.Select(ObserverContract.ToContract).ToList());
    }

    /// <summary>Searches the durable log history (ObserverQueries.SearchLogsAsync).</summary>
    public async Task<ObserverLogSearch> ObserverSearchLogsAsync(ObserverSearchLogsParams parameters, CancellationToken cancellationToken)
    {
        // The service falls back to the last day on a time it can't read, so a bad one is refused here.
        var since = parameters.Since is null ? null : BridgeTimes.Format(BridgeTimes.Parse(parameters.Since, "since"));
        var entries = await Observer.SearchLogsAsync(since, parameters.Severity, parameters.Text, ObserverCount(parameters.Take ?? 200, "take"));
        return new ObserverLogSearch(entries.Select(e =>
            new ObserverLogEntry(BridgeTimes.Format(e.Timestamp), e.Level, e.Message, e.Exception)).ToList());
    }

    /// <summary>The latest command ledger rows (ObserverQueries.GetCommandLogAsync).</summary>
    public async Task<ObserverCommandLog> ObserverCommandLogAsync(ObserverCommandLogParams parameters, CancellationToken cancellationToken)
    {
        var entries = await Observer.GetCommandLogAsync(ObserverCount(parameters.Take ?? 20, "take"));
        return new ObserverCommandLog(entries.Select(e => new ObserverCommand(
            BridgeIds.Format(e.Id), BridgeTimes.Format(e.At), e.Source, e.HandlerClass, e.Method, e.Universe, e.ExitCode,
            e.Success, e.DurationMs, e.OutputSummary, e.ErrorMessage, e.Actor)).ToList());
    }

    /// <summary>The latest decision ledger rows (ObserverQueries.GetDecisionLogAsync).</summary>
    public async Task<ObserverDecisionLog> ObserverDecisionLogAsync(ObserverDecisionLogParams parameters, CancellationToken cancellationToken)
    {
        var entries = await Observer.GetDecisionLogAsync(ObserverCount(parameters.Take ?? 20, "take"));
        return new ObserverDecisionLog(entries.Select(e => new ObserverDecision(
            BridgeIds.Format(e.Id), BridgeTimes.Format(e.At), e.SessionId, e.Summary, e.Rationale, e.Category, e.Actor)).ToList());
    }

    /// <summary>The latest Dynamic Context Memory runs (ObserverQueries.GetDcmRunsAsync).</summary>
    public async Task<ObserverDcmRuns> ObserverDcmRunsAsync(ObserverDcmRunsParams parameters, CancellationToken cancellationToken)
    {
        var runs = await Observer.GetDcmRunsAsync(ObserverCount(parameters.Take ?? 50, "take"));
        return new ObserverDcmRuns(runs.Select(ObserverContract.ToContract).ToList());
    }

    /// <summary>A run's beats and what each loaded; empty for an unknown run (ObserverQueries.GetDcmRunBeatsAsync).</summary>
    public async Task<ObserverDcmRunBeats> ObserverDcmRunBeatsAsync(ObserverDcmRunBeatsParams parameters, CancellationToken cancellationToken)
    {
        var beats = await Observer.GetDcmRunBeatsAsync(BridgeIds.Parse(parameters.RunId, "runId"));
        return new ObserverDcmRunBeats(beats.Select(ObserverContract.ToContract).ToList());
    }

    /// <summary>A run's visualization payload; null when there is no such run (ObserverQueries.GetDcmRunPayloadAsync).</summary>
    public async Task<ObserverDcmRunPayload> ObserverDcmRunPayloadAsync(ObserverDcmRunPayloadParams parameters, CancellationToken cancellationToken) =>
        new(await Observer.GetDcmRunPayloadAsync(BridgeIds.Parse(parameters.RunId, "runId")));

    /// <summary>A node's beats, or a range of positions; null when the node is not found (ObserverQueries.ReadBeatsAsync).</summary>
    public async Task<ObserverReadBeatsResult> ObserverReadBeatsAsync(ObserverReadBeatsParams parameters, CancellationToken cancellationToken)
    {
        int? from = parameters.From is { } f ? ObserverCount(f, "from") : null;
        int? to = parameters.To is { } l ? ObserverCount(l, "to") : null;
        var read = await Observer.ReadBeatsAsync(ObserverText(parameters.IdOrSlug, "idOrSlug"), from, to);
        return new ObserverReadBeatsResult(read is null ? null : new ObserverBeats(
            BridgeIds.Format(read.NodeId), read.Slug, read.Total,
            read.Beats.Select(b => new ObserverBeatRow(b.Position, BridgeIds.Format(b.Id), b.Title, b.Kind, b.Text)).ToList()));
    }

    /// <summary>Every repository type with its entity count (ObserverQueries.ListRepositoryTypesAsync).</summary>
    public async Task<ObserverRepositoryTypes> ObserverRepositoryTypesAsync(ObserverRepositoryTypesParams parameters, CancellationToken cancellationToken)
    {
        var types = await Observer.ListRepositoryTypesAsync();
        return new ObserverRepositoryTypes(types.Select(t => new ObserverRepositoryType(t.Type, t.Count)).ToList());
    }

    /// <summary>One page of a repository; an unknown type has no rows (ObserverQueries.BrowseRepositoryAsync).</summary>
    public async Task<ObserverBrowseRepositoryResult> ObserverBrowseRepositoryAsync(ObserverBrowseRepositoryParams parameters, CancellationToken cancellationToken)
    {
        // A blank type would make the tool answer the list of types instead of a page.
        var result = await Observer.BrowseRepositoryAsync(ObserverText(parameters.Type, "type"), parameters.Search,
            ObserverCount(parameters.Page, "page"), ObserverCount(parameters.PageSize, "pageSize"));
        return new ObserverBrowseRepositoryResult(result is null ? null : new ObserverRepositoryPage(
            result.Total, result.Page, result.PageSize,
            result.Rows.Select(r => new ObserverRepositoryRow(BridgeIds.Format(r.Id), r.Name, r.Slug, r.Status, r.Description)).ToList()));
    }

    /// <summary>How one beat was written; null when the beat is not found (ObserverQueries.GetBeatArchiveAsync).</summary>
    public async Task<ObserverBeatArchiveResult> ObserverBeatArchiveAsync(ObserverBeatArchiveParams parameters, CancellationToken cancellationToken)
    {
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        var archive = await Observer.GetBeatArchiveAsync(BridgeIds.Format(beatId));
        return new ObserverBeatArchiveResult(archive is null ? null : ToContract(archive));
    }

    private static string ObserverText(string? value, string field) =>
        string.IsNullOrWhiteSpace(value) ? throw BridgeParams.Invalid(field, "is required.") : value;

    /// <summary>A row count, page or 1-based position: the contract's integers are 64-bit, the queries' are 32-bit.</summary>
    private static int ObserverCount(long value, string field) =>
        value is >= 1 and <= int.MaxValue ? (int)value : throw BridgeParams.Invalid(field, "must be 1 or more, within 32 bits.");

    private static ObserverBeatArchive ToContract(BeatArchiveDto a) => new(
        new ObserverArchiveBeat(BridgeIds.Format(a.Beat.Id), a.Beat.Title, a.Beat.Kind, a.Beat.Text, BridgeTimes.Format(a.Beat.UpdatedAt)),
        BridgeIds.Format(a.NodeId),
        BridgeTimes.Format(a.AsOf),
        a.Mode is { } m ? new ObserverArchiveMode(m.Mode, m.Confidence, m.DetectionMethod) : null,
        a.ServiceCoverage.Select(s => new ObserverArchiveServiceCoverage(s.Service, s.WasApplicable, s.WasActive, s.BlockSizeChars)).ToList(),
        a.ContextTrace,
        a.Prompts.Select(p => new ObserverArchivePrompt(BridgeTimes.Format(p.At), p.ProviderId, p.Model, p.System, p.User, p.Response, p.ElapsedMs)).ToList(),
        a.EntityRoster.Select(e => new ObserverArchiveEntity(BridgeIds.Format(e.EntityId), e.Name, e.EntityType, e.MatchSource, e.Score, e.IsPov, e.ResolvedJson)).ToList(),
        a.Edges.Select(e => new ObserverArchiveEdge(BridgeIds.Format(e.SourceId), e.SourceName, BridgeIds.Format(e.TargetId), e.TargetName, e.RelationType, e.Sentiment, e.Weight)).ToList(),
        a.Docs.Select(d => new ObserverArchiveDoc(d.Path, d.Tier, d.Content)).ToList());
}
