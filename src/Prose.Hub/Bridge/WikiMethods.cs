using Prose.Core.Ui;
using Prose.Hub.Bridge.Generated;

namespace Prose.Hub.Hosting;

/// <summary>
/// The wiki index and link methods of the generated <see cref="IProseMethods"/> contract (PRS-T1606):
/// wiki.repositories, wiki.entities, wiki.resolve and wiki.route, each a thin call into <see cref="WikiService"/>,
/// resolved from the call's own scope like WriterService.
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
}
