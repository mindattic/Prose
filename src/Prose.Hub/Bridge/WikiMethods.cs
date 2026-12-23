using MindAttic.Components.Electron.Host;
using Prose.Core.Services;
using Prose.Core.Ui;
using Prose.Hub.Bridge.Generated;

namespace Prose.Hub.Hosting;

/// <summary>
/// The wiki methods of the generated <see cref="IProseMethods"/> contract, each a thin call into
/// <see cref="WikiService"/>, resolved from the call's own scope like WriterService: index and links (PRS-T1606:
/// wiki.repositories, wiki.entities, wiki.resolve and wiki.route) and the entity page (PRS-T1609: wiki.page,
/// wiki.versions, wiki.diff, wiki.save, wiki.mentionCount and wiki.scanContradictions).
/// </summary>
public sealed partial class ProseBridgeMethods
{
    private WikiService Wiki => services.GetRequiredService<WikiService>();

    /// <summary>Every repository in the current universe, with counts (WikiService.ListRepositoriesAsync).</summary>
    public async Task<WikiRepositories> WikiRepositoriesAsync(WikiRepositoriesParams parameters, CancellationToken cancellationToken)
    {
        var repositories = await Wiki.ListRepositoriesAsync(cancellationToken);
        return new WikiRepositories(repositories.Select(r => new WikiRepository(r.Type, r.Name, r.Category, r.Icon, r.Count)).ToList());
    }

    /// <summary>One page of a repository index, filtered and sorted (WikiService.ListEntitiesAsync).</summary>
    public async Task<WikiEntityList> WikiEntitiesAsync(WikiEntitiesParams parameters, CancellationToken cancellationToken)
    {
        var sort = parameters.Sort switch
        {
            WikiEntitySort.Status => WikiService.EntitySort.Status,
            WikiEntitySort.Created => WikiService.EntitySort.Created,
            WikiEntitySort.Modified => WikiService.EntitySort.Modified,
            _ => WikiService.EntitySort.Name,
        };
        var (rows, total) = await Wiki.ListEntitiesAsync(
            parameters.Type, parameters.Search,
            // Bounded so a wild page number reads as an empty page, not an overflowed offset.
            (int)Math.Clamp(parameters.Page ?? 1, 1, int.MaxValue / WikiService.MaxPageSize),
            (int)Math.Clamp(parameters.PageSize ?? 50, 1, WikiService.MaxPageSize),
            parameters.Tags, sort, parameters.Descending ?? false, cancellationToken);
        return new WikiEntityList(
            rows.Select(e => new WikiEntityListItem(BridgeIds.Format(e.Id), e.Name, e.Slug, e.Status, e.Description)).ToList(),
            total);
    }

    /// <summary>Resolves type/slug to an entity id; entityId is null when nothing has it (WikiService.ResolveAsync).</summary>
    public async Task<WikiResolveResult> WikiResolveAsync(WikiResolveParams parameters, CancellationToken cancellationToken)
    {
        var entityId = await Wiki.ResolveAsync(parameters.Type, parameters.Slug, cancellationToken);
        return new WikiResolveResult(entityId is { } id ? BridgeIds.Format(id) : null);
    }

    /// <summary>Where an entity chip's guid points; route is null when the entity is gone (WikiService.GetRouteAsync).</summary>
    public async Task<WikiRouteResult> WikiRouteAsync(WikiRouteParams parameters, CancellationToken cancellationToken)
    {
        var entityId = BridgeIds.Parse(parameters.EntityId, "entityId");
        var route = await Wiki.GetRouteAsync(entityId, cancellationToken);
        return new WikiRouteResult(route is { } r ? new WikiRoute(r.Type, r.Slug) : null);
    }

    /// <summary>One wiki page, now or as of a past instant; page is null when the entity is gone (WikiService.GetPageAsync).</summary>
    public async Task<WikiPageResult> WikiPageAsync(WikiPageParams parameters, CancellationToken cancellationToken)
    {
        var entityId = BridgeIds.Parse(parameters.EntityId, "entityId");
        DateTime? asOf = parameters.AsOf is null ? null : BridgeTimes.Parse(parameters.AsOf, "asOf");
        var page = await Wiki.GetPageAsync(entityId, asOf, cancellationToken);
        return new WikiPageResult(page is null ? null : new WikiEntityPage(
            ToContract(page.Header),
            page.Fields,
            page.Related.Select(r => new WikiRelatedEntity(BridgeIds.Format(r.Id), r.Name, r.Type, r.Slug, r.Relation, r.Sentiment)).ToList(),
            page.Appearances.Select(a => new WikiBeatMention(a.NodeTitle, a.NodeSlug, BridgeIds.Format(a.NodeId), a.BeatNumber, a.Handle, a.Excerpt)).ToList(),
            page.Versions.Select(ToContract).ToList(),
            page.MentionCount,
            page.RecordFound));
    }

    /// <summary>An entity's version history (WikiService.GetVersionsAsync).</summary>
    public async Task<WikiVersions> WikiVersionsAsync(WikiVersionsParams parameters, CancellationToken cancellationToken)
    {
        var entityId = BridgeIds.Parse(parameters.EntityId, "entityId");
        var versions = await Wiki.GetVersionsAsync(entityId, cancellationToken);
        return new WikiVersions(versions.Select(ToContract).ToList());
    }

    /// <summary>
    /// Field changes between two instants, or between one and the record as it stands now when after is left out
    /// (WikiService.DiffAsync and DiffAgainstCurrentAsync).
    /// </summary>
    public async Task<WikiDiff> WikiDiffAsync(WikiDiffParams parameters, CancellationToken cancellationToken)
    {
        var entityId = BridgeIds.Parse(parameters.EntityId, "entityId");
        var before = BridgeTimes.Parse(parameters.Before, "before");
        var changes = parameters.After is null
            ? await Wiki.DiffAgainstCurrentAsync(entityId, before, cancellationToken)
            : await Wiki.DiffAsync(entityId, before, BridgeTimes.Parse(parameters.After, "after"), cancellationToken);
        return new WikiDiff(changes.Select(c => new WikiFieldChange(c.Field, c.Before, c.After, c.Kind switch
        {
            FieldChangeKind.Added => WikiFieldChangeKind.Added,
            FieldChangeKind.Removed => WikiFieldChangeKind.Removed,
            _ => WikiFieldChangeKind.Changed,
        })).ToList());
    }

    /// <summary>
    /// Saves an entity's description, status and grammar note; a null one is left as it is (WikiService.SaveEntityAsync).
    /// An entity saved elsewhere since expectedModifiedAt answers <see cref="JsonRpcErrorCodes.Conflict"/>, whose data
    /// carries the header as it is stored now, so the client can offer "keep mine or reload" without another call.
    /// </summary>
    public async Task<WikiSaveOutcome> WikiSaveAsync(WikiSaveParams parameters, CancellationToken cancellationToken)
    {
        var entityId = BridgeIds.Parse(parameters.EntityId, "entityId");
        DateTime? expected = parameters.ExpectedModifiedAt is null
            ? null
            : BridgeTimes.Parse(parameters.ExpectedModifiedAt, "expectedModifiedAt");

        var saved = await Wiki.SaveEntityAsync(entityId, parameters.Description, parameters.Status, parameters.GrammarNote,
            expected, cancellationToken);
        if (saved.Conflict is null)
        {
            return new WikiSaveOutcome(saved.Changed, saved.BeatsFlagged, BridgeTimes.Format(saved.ModifiedAt));
        }

        // The service reports a deleted entity through the same field, so a missing page tells the two apart.
        var current = await Wiki.GetPageAsync(entityId, ct: cancellationToken) ?? throw EntityGone(entityId);
        throw new HostMethodException(JsonRpcErrorCodes.Conflict, "The entity was changed elsewhere since it was opened.",
            new { header = ToContract(current.Header) });
    }

    /// <summary>How many beats a contradiction scan would examine; free (WikiService.CountMentioningBeatsAsync).</summary>
    public async Task<WikiMentionCount> WikiMentionCountAsync(WikiMentionCountParams parameters, CancellationToken cancellationToken)
    {
        var entityId = BridgeIds.Parse(parameters.EntityId, "entityId");
        return new WikiMentionCount(await Wiki.CountMentioningBeatsAsync(entityId, cancellationToken));
    }

    /// <summary>Runs the paid contradiction scan over at most maxBeats beats (WikiService.ScanForContradictionsAsync).</summary>
    public async Task<WikiContradictionScan> WikiScanContradictionsAsync(WikiScanContradictionsParams parameters, CancellationToken cancellationToken)
    {
        var entityId = BridgeIds.Parse(parameters.EntityId, "entityId");
        if (parameters.MaxBeats is < 1 or > int.MaxValue) throw BridgeParams.Invalid("maxBeats", "must be at least 1.");
        // Without this a deleted entity would come back as a clean scan.
        if (await Wiki.GetRouteAsync(entityId, cancellationToken) is null) throw EntityGone(entityId);

        var scan = await Wiki.ScanForContradictionsAsync(entityId, (int)parameters.MaxBeats, ct: cancellationToken);
        return new WikiContradictionScan(scan.Checked, scan.Skipped,
            scan.Hits.Select(h => new WikiContradictionHit(BridgeIds.Format(h.BeatId), h.BeatNumber, h.Reason, h.Snippet)).ToList(),
            scan.CostUsd, scan.Cancelled);
    }

    private static HostMethodException EntityGone(Guid entityId) =>
        new(JsonRpcErrorCodes.NotFound, "The entity no longer exists.", new { entityId = BridgeIds.Format(entityId) });

    private static WikiEntityVersion ToContract(EntityVersion version) =>
        new(BridgeTimes.Format(version.SysStart), version.Tables);

    /// <summary>modifiedAt keeps every tick, because wiki.save hands it back as the concurrency token.</summary>
    private static WikiEntityHeader ToContract(WikiService.EntityHeader header) => new(
        BridgeIds.Format(header.Id), header.Type, header.Name, header.Slug, header.Status, header.Description,
        header.GrammarNote, BridgeTimes.Format(header.CreatedAt), BridgeTimes.Format(header.ModifiedAt),
        BridgeIds.Format(header.UniverseId), header.UniverseSlug);
}
