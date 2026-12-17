using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using QuikGraph;
using Prose.Core.Data;
using Prose.Core.Interfaces;
using Prose.Core.Models.Canon;
using Prose.Core.Models.Graph;

namespace Prose.Core.Services;

/// <summary>
/// The in-memory QuikGraph of canon entities (nodes) and their relationships (edges), one graph per
/// universe keyed by <see cref="UniverseScope.EffectiveId"/>. Built from the SQL canon by
/// <see cref="Rebuild()"/>, cached to a JSON snapshot under <c>IPathProvider.GraphDir</c>, and
/// refreshed by a staleness probe; the resident copy lives in the Hub, and its node/edge events feed
/// the observability SignalR hub.
/// </summary>
public class UniverseGraphService : IUniverseGraphService
{
    private readonly IPathProvider paths;
    private readonly DatabaseService db;
    private readonly IDbContextFactory<ProseDbContext>? sql;

    /// <summary>
    /// Everything the old singular `_graph`/`_nodes`/index fields held, bundled per universe.
    /// One instance lives per distinct <see cref="UniverseScope.EffectiveId"/> this process has
    /// ever resolved — see <see cref="statesByUniverse"/>.
    /// </summary>
    private sealed class GraphState
    {
        public readonly Guid UniverseId;
        public readonly AdjacencyGraph<string, UniverseEdge> Graph = new();
        public readonly Dictionary<string, UniverseNode> Nodes = new();
        // Index: node type -> set of node IDs for fast type-based lookup
        public readonly Dictionary<string, HashSet<string>> TypeIndex = new(StringComparer.OrdinalIgnoreCase);
        // Index: territory/location -> set of node IDs for spatial queries
        public readonly Dictionary<string, HashSet<string>> TerritoryIndex = new(StringComparer.OrdinalIgnoreCase);
        // Index: nodeId -> total current edges incident to that node (out + in).
        // Populated by RebuildIndexes; lets /dashboard's "top connected" widget
        // skip the O(N×E) GetAllEdges loop and do a hash lookup instead.
        public readonly Dictionary<string, int> EdgeCountIndex = new(StringComparer.OrdinalIgnoreCase);
        // Index: Entities.Id -> node id. The node is keyed by entity, not by name (PRS-T916): two
        // same-named entities are two nodes, and an Edges row resolves its endpoints through this map.
        public readonly Dictionary<Guid, string> EntityNodes = new();
        public readonly object RebuildLock = new();
        public bool Loaded;
        public bool Loading;
        // Set while a Rebuild() is in flight so the DI-factory background RefreshIfStale (Task.Run)
        // doesn't pile a second, differently-scoped rebuild on top of an explicit one (the source of
        // the non-deterministic node/edge counts seen when a CLI --rebuild-graph raced the background probe).
        public volatile bool Rebuilding;

        public GraphState(Guid universeId) => UniverseId = universeId;
    }

    /// <summary>
    /// Per-universe graph cache. Keyed by <see cref="UniverseScope.EffectiveId"/> so a single
    /// long-running host serving concurrent requests scoped to DIFFERENT universes (e.g. Prose
    /// Hub, via <c>IUniverseContext.SetFlowUniverse</c> — an <c>AsyncLocal</c>-backed per-async-flow
    /// override) keeps each universe's graph independently loaded and independently fresh, instead
    /// of the old single-graph-per-process design.
    ///
    /// The old design rebuilt the ENTIRE graph whenever the process-wide <see cref="UniverseScope.Epoch"/>
    /// counter changed — correct only when a process works exactly one universe for its whole
    /// lifetime (the CLI/MCP model). <c>SetFlowUniverse</c> bumps that same epoch on every call
    /// regardless of which universe is being switched to, so under concurrent multi-universe
    /// requests the old design would thrash a full rebuild on literally every request — both wrong
    /// (concurrent readers could observe a mid-rebuild graph scoped to the WRONG universe) and slow.
    ///
    /// Two different universes' states simply coexist in this dictionary forever once each is
    /// loaded; there is no cross-invalidation between them and no reliance on
    /// <see cref="UniverseScope.Epoch"/> anywhere in this class any more — each <see cref="GraphState"/>
    /// is refreshed purely by its own <see cref="IsStale"/> SQL probe.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, GraphState> statesByUniverse = new();

    // Observability plan (2026-08-20), Part C: plain C# events so this service stays
    // transport-agnostic - only Prose.Hub's Program.cs subscribes, forwarding to the
    // relevant universe:{slug} SignalR group. The universe id rides explicitly in every
    // payload (this is a per-universe-state singleton with one shared event surface, so a
    // subscriber can never infer it from ambient scope). Fired during bulk load/rebuild too
    // (AddNode/AddEdge are the same low-level chokepoints either way) - harmless when nothing
    // is subscribed yet, and any future high-volume subscriber (Phase 4+) is responsible for
    // its own batching/throttling, not this service.
    public event Action<Guid, UniverseNode>? NodeAdded;
    public event Action<Guid, string>? NodeRemoved;
    public event Action<Guid, UniverseEdge>? EdgeAdded;
    public event Action<Guid, UniverseEdge>? EdgeInvalidated;

    private GraphState GetState()
    {
        var universeId = UniverseScope.EffectiveId;
        return statesByUniverse.GetOrAdd(universeId, id => new GraphState(id));
    }

    public UniverseGraphService(IPathProvider paths, DatabaseService db)
    {
        this.paths = paths;
        this.db = db;
        this.sql = null;
    }

    public UniverseGraphService(IPathProvider paths, DatabaseService db,
        IDbContextFactory<ProseDbContext> sql)
    {
        this.paths = paths;
        this.db = db;
        this.sql = sql;
    }

    public int NodeCount { get { var state = GetState(); EnsureLoaded(state); return state.Nodes.Count; } }
    public int EdgeCount { get { var state = GetState(); EnsureLoaded(state); return state.Graph.EdgeCount; } }

    public void EnsureLoaded() => EnsureLoaded(GetState());

    private void EnsureLoaded(GraphState state)
    {
        if (state.Loaded) return;
        // The same lock Rebuild takes: a second request during the first load used to see
        // Loading == true, skip, and read an empty or half-built graph. Monitor locks are
        // re-entrant, so the same-thread guard below still works.
        lock (state.RebuildLock)
        {
        if (state.Loaded) return;
        // Reentrance guard: Rebuild() invokes builders that read back through query
        // methods (e.g. GetRelationshipsBetween → EnsureLoaded). Without this, those
        // calls re-enter Rebuild and recurse until the stack overflows.
        if (state.Loading) return;
        state.Loading = true;
        try
        {
            Load(state);
            // Empty cache (first run) → must rebuild synchronously, there's no data
            // to serve. Otherwise we trust the cache and let RefreshIfStale handle
            // the SQL freshness probe in the background — that probe used to block
            // the startup path for 30-60 s on the eager-instantiate chain. Freshness
            // for an already-cached universe is driven entirely by IsStale(state),
            // never by any process-wide epoch counter (see class-level comment on
            // statesByUniverse) — each universe's state is independent.
            if (state.Nodes.Count == 0) Rebuild(state);
            RebuildIndexes(state);
            state.Loaded = true;
        }
        finally
        {
            state.Loading = false;
        }
        }
    }

    /// <summary>
    /// Background-safe freshness check. Probes SQL for canon updates more recent
    /// than the on-disk snapshot, and rebuilds the graph if so. Called from the
    /// DI factory on a Task.Run so the startup path doesn't pay the SQL probe +
    /// potential 6-table rebuild cost. Concurrent reads during the rebuild window
    /// may briefly observe partial state — accepted because canon updates are rare
    /// and the alternative is blocking startup for the full rebuild duration.
    /// </summary>
    public void RefreshIfStale()
    {
        var state = GetState();
        try
        {
            if (state.Rebuilding) return;   // an explicit Rebuild() is in flight — don't race it
            if (!state.Loaded) EnsureLoaded(state);
            if (IsStale(state))
            {
                Rebuild(state);
                RebuildIndexes(state);
            }
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Background WorldGraph freshness check failed");
        }
    }

    /// <summary>
    /// Force a freshness check now — useful after the user edits canon during a writing
    /// session and wants the graph re-aligned without restarting. Cheap when graph is fresh
    /// (just compares mtimes); rebuilds when drift is detected.
    /// </summary>
    public bool EnsureFresh()
    {
        var state = GetState();
        // Bug fix (found live, RFC 0007 EVE interchange re-import): the old code returned right
        // after EnsureLoaded(state) on a never-loaded GraphState WITHOUT ever calling IsStale() —
        // EnsureLoaded() trusts a non-empty on-disk graph cache file as-is regardless of age, so
        // the very first call in a fresh Hub process silently served however-stale that file
        // happened to be, contradicting this method's own doc comment ("cheap when graph is
        // fresh (just compares mtimes)" implies the staleness probe always runs). Now it does,
        // for both the first-ever load and every call after.
        if (!state.Loaded) EnsureLoaded(state);
        if (!IsStale(state)) return false;
        Rebuild(state);
        RebuildIndexes(state);
        return true;
    }

    /// <summary>
    /// Returns true when canon data has been modified more recently than the persisted
    /// graph snapshot. SQL Server is the canonical source — freshness is driven by
    /// <c>Records.UpdatedAt</c>. Any row newer than the graph snapshot file's mtime
    /// means canon moved and the QuikGraph in memory needs a rebuild.
    /// </summary>
    private bool IsStale(GraphState state)
    {
        try
        {
            var graphPath = Path.Combine(paths.GraphDir, GraphFileName(state));
            if (!File.Exists(graphPath)) return true;
            var graphTime = File.GetLastWriteTimeUtc(graphPath);

            if (sql == null)
            {
                // No SQL connection (test fixture) — graph cache, if present, is
                // considered authoritative; rebuilding requires a DB.
                return false;
            }

            using var ctx = sql.CreateDbContext();
            // Honest staleness probe. Canon no longer lives only in Records blobs: after the
            // relationalization program (RFC 0007) most attributes live in typed tables, and
            // renames / deactivations touch Entities.ModifiedAt — NOT Records.UpdatedAt. The old
            // Records-only probe therefore went blind to renames and relational edits, leaving the
            // graph silently stale (the class of bug that left phantom / old-name nodes around).
            // Probe the latest write across every surface a canon change can land on, so any of
            // them re-stamps the graph as stale and forces a rebuild. (SS-LAW-15 graph safeguard.)
            //
            // Scoped per-universe (this GraphState's own UniverseId) wherever the underlying table
            // carries a direct UniverseId column: Entities, Nodes, Edges. Now that multiple
            // GraphStates coexist (one per universe — see statesByUniverse), an edit in universe A
            // must not mark universe B's cache stale too. Guid.Empty means "no active universe
            // scoping" (tests / design-time / pre-migration DB) — in that mode every real row
            // still carries a real, non-empty UniverseId, so filtering by "= Guid.Empty" would
            // match nothing and the probe would never see real edits; those three sub-selects stay
            // unfiltered in that case instead.
            //
            // Records/Beats/Characters do NOT carry a direct UniverseId column (Records/Characters
            // key off EntityId → Entities; Beats key off BeatNodes → Nodes) — scoping them would
            // require an extra join that risks matching the wrong rows more than it's worth for a
            // freshness probe, so those three sub-selects are left global/unscoped intentionally.
            // Net effect: an edit in universe A can over-invalidate universe B's cache via these
            // three (wasteful, an extra rebuild) but never under-invalidate (never silently stale).
            //
            // Entities.SysStart is probed in addition to Entities.ModifiedAt: ModifiedAt is an
            // app-managed column only stamped by EF's SaveChanges, so a raw SQL UPDATE Entities
            // (outside the app) never touches it and was invisible to this check forever. Entities
            // is SQL Server system-versioned — SysStart is GENERATED ALWAYS and updates on every
            // write to a row regardless of path (EF or raw SQL), so it can never again miss an edit
            // made outside the app.
            var scope = state.UniverseId == Guid.Empty ? "" : $"WHERE UniverseId = '{state.UniverseId}'";
            var sqlText = $@"SELECT MAX(t) AS [Value] FROM (
                SELECT MAX(ModifiedAt) t FROM Entities {scope}
                UNION ALL SELECT MAX(SysStart) FROM Entities {scope}
                UNION ALL SELECT MAX(UpdatedAt) FROM Records
                UNION ALL SELECT MAX(UpdatedAt) FROM Beats
                UNION ALL SELECT MAX(UpdatedAt) FROM Nodes {scope}
                UNION ALL SELECT MAX(SysStart) FROM Edges {scope}
                UNION ALL SELECT MAX(SysStart) FROM Characters
            ) x";
            var maxUpdated = ctx.Database.SqlQueryRaw<DateTime?>(sqlText).AsEnumerable().FirstOrDefault();
            return maxUpdated.HasValue && DateTime.SpecifyKind(maxUpdated.Value, DateTimeKind.Utc) > graphTime;
        }
        catch (Exception ex)
        {
            Serilog.Log.Warning(ex, "Graph staleness check failed — assuming stale to be safe");
            return true;
        }
    }

    // ── Queries (current edges only by default) ───────────────

    public UniverseNode? GetNode(string id)
    {
        var state = GetState();
        EnsureLoaded(state);
        return state.Nodes.GetValueOrDefault(NodeIdFor(id));
    }

    /// <summary>
    /// Any id a caller holds -> the graph's node id (PRS-T1697): the node id itself, an Entities GUID (as
    /// find_entities and path_between hand out), a slug in either spelling (kyle_ellen_corbin or
    /// kyle-ellen-corbin), or a name or alias. Unknown input comes back unchanged, so callers keep their
    /// "no such node" behaviour. The exact node id is checked first, so graph-internal ids cost one lookup.
    /// </summary>
    public string NodeIdFor(string idOrName)
    {
        if (string.IsNullOrWhiteSpace(idOrName)) return idOrName;
        var state = GetState();
        EnsureLoaded(state);
        if (state.Nodes.ContainsKey(idOrName)) return idOrName;
        var s = idOrName.Trim();
        if (Guid.TryParse(s, out var entityId) && state.EntityNodes.TryGetValue(entityId, out var byEntity)) return byEntity;
        return ResolveId(s) ?? idOrName;
    }

    /// <summary>The node id of an Entities row, or null when the graph has no node for it.</summary>
    public string? GetNodeIdForEntity(Guid entityId)
    {
        var state = GetState();
        EnsureLoaded(state);
        return state.EntityNodes.GetValueOrDefault(entityId);
    }

    /// <summary>The node of an Entities row (keyed by entity, so a same-named entity is never confused).</summary>
    public UniverseNode? GetNodeForEntity(Guid entityId)
    {
        var id = GetNodeIdForEntity(entityId);
        return id == null ? null : GetNode(id);
    }

    public List<UniverseNode> GetNodesByType(string nodeType)
    {
        var state = GetState();
        EnsureLoaded(state);
        if (state.TypeIndex.TryGetValue(nodeType, out var ids))
            return ids.Select(id => state.Nodes.GetValueOrDefault(id)).Where(n => n != null).ToList()!;
        return [];
    }

    /// <summary>Get all nodes in a territory/location. Fast spatial query.</summary>
    public List<UniverseNode> GetNodesByTerritory(string territory)
    {
        var state = GetState();
        EnsureLoaded(state);
        if (state.TerritoryIndex.TryGetValue(territory, out var ids))
            return ids.Select(id => state.Nodes.GetValueOrDefault(id)).Where(n => n != null).ToList()!;
        return [];
    }

    public List<UniverseNode> AllNodes()
    {
        var state = GetState();
        EnsureLoaded(state);
        return state.Nodes.Values.ToList();
    }

    /// <summary>All edges including invalidated ones — for history views.</summary>
    public List<UniverseEdge> AllEdgesRaw() => GetState().Graph.Edges.ToList();

    public List<UniverseEdge> GetEdgesFrom(string nodeId)
    {
        var state = GetState();
        EnsureLoaded(state);
        nodeId = NodeIdFor(nodeId);
        return state.Graph.TryGetOutEdges(nodeId, out var edges)
            ? edges.Where(e => e.IsCurrent).ToList()
            : [];
    }

    public List<UniverseEdge> GetEdgesTo(string nodeId)
    {
        var state = GetState();
        EnsureLoaded(state);
        nodeId = NodeIdFor(nodeId);
        return state.Graph.Edges.Where(e => e.Target == nodeId && e.IsCurrent).ToList();
    }

    public List<UniverseEdge> GetAllEdges(string nodeId)
    {
        EnsureLoaded();
        var from = GetEdgesFrom(nodeId);
        var to = GetEdgesTo(nodeId);
        return from.Concat(to).ToList();
    }

    // ── Temporal queries ──────────────────────────────────

    /// <summary>
    /// Get edges valid at a specific story point. An edge is valid if:
    /// ValidFrom is empty or &lt;= storyPoint, AND ValidUntil is empty or &gt; storyPoint,
    /// AND not invalidated in the database.
    /// </summary>
    public List<UniverseEdge> GetEdgesAt(string nodeId, string storyPoint)
    {
        var state = GetState();
        EnsureLoaded(state);
        return state.Graph.Edges
            .Where(e => (e.Source == nodeId || e.Target == nodeId) && IsEdgeValidAt(e, storyPoint))
            .ToList();
    }

    /// <summary>
    /// Build entity brief filtered to a specific story point — uses historical
    /// property values and temporally-filtered edges.
    /// </summary>
    public string GetEntityBriefAt(string nodeId, string storyPoint)
    {
        EnsureLoaded();
        var node = GetNode(nodeId);
        if (node == null) return "";

        var lines = new List<string> { $"[{node.NodeType.ToUpperInvariant()}] {node.Name}" };

        // Use temporal property values
        foreach (var key in new[] { "gender", "pronouns", "role", "status", "age", "affiliation", "location",
                                     "category", "manufacturer", "sector", "tier_availability", "legality" })
        {
            var val = node.GetPropertyAt(key, storyPoint);
            if (val.Length > 0) lines.Add($"  {key}: {val}");
        }

        var desc = node.GetPropertyAt("description", storyPoint);
        if (desc.Length > 0)
            lines.Add($"  description: {(desc.Length > 400 ? desc[..397] + "..." : desc)}");

        // Temporally filtered edges
        var edges = GetEdgesAt(nodeId, storyPoint);
        if (edges.Count > 0)
        {
            lines.Add("  relationships:");
            foreach (var edge in edges.Take(15))
            {
                var other = edge.Source == nodeId ? edge.Target : edge.Source;
                var otherNode = GetNode(other);
                var dir = edge.Source == nodeId ? "->" : "<-";
                var desc2 = !string.IsNullOrEmpty(edge.Description) ? $" — {edge.Description}" : "";
                lines.Add($"    {dir} [{edge.RelationType}] {otherNode?.Name ?? other}{desc2}");
            }
        }

        // Recent history relevant to this story point
        var relevantHistory = node.History
            .Where(h => CompareStoryPoints(h.StoryPoint, storyPoint) <= 0)
            .OrderByDescending(h => h.StoryPoint, StoryPointOrder)
            .Take(3)
            .ToList();

        if (relevantHistory.Count > 0)
        {
            lines.Add("  recent_changes:");
            foreach (var change in relevantHistory)
                lines.Add($"    [{change.StoryPoint}] {change.Property}: {change.OldValue} -> {change.NewValue}");
        }

        return string.Join("\n", lines);
    }

    /// <summary>Numeric story-point order ("chapter:9" before "chapter:12"), for sorting.</summary>
    public static readonly IComparer<string> StoryPointOrder = Comparer<string>.Create(CompareStoryPoints);

    /// <summary>
    /// Compare two story points numerically. Handles "chapter:N" and "story:ID_NNNNN" formats.
    /// Returns negative if a &lt; b, zero if equal, positive if a &gt; b.
    /// </summary>
    public static int CompareStoryPoints(string a, string b)
    {
        if (string.IsNullOrEmpty(a) && string.IsNullOrEmpty(b)) return 0;
        if (string.IsNullOrEmpty(a)) return -1; // empty = from the beginning
        if (string.IsNullOrEmpty(b)) return 1;

        var numA = ExtractStoryPointNumber(a);
        var numB = ExtractStoryPointNumber(b);

        if (numA.HasValue && numB.HasValue) return numA.Value.CompareTo(numB.Value);
        return string.Compare(a, b, StringComparison.Ordinal);
    }

    private static int? ExtractStoryPointNumber(string sp)
    {
        // "chapter:12" -> 12
        if (sp.StartsWith("chapter:", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(sp[8..], out var n) ? n : null;
        // "SS_00045" -> 45
        var lastUnder = sp.LastIndexOf('_');
        if (lastUnder >= 0 && int.TryParse(sp[(lastUnder + 1)..], out var m)) return m;
        return null;
    }

    private static bool IsEdgeValidAt(UniverseEdge edge, string storyPoint)
    {
        if (edge.InvalidatedAt != null) return false;
        if (!string.IsNullOrEmpty(edge.ValidFrom) && CompareStoryPoints(edge.ValidFrom, storyPoint) > 0)
            return false; // not yet valid
        if (!string.IsNullOrEmpty(edge.ValidUntil) && CompareStoryPoints(edge.ValidUntil, storyPoint) <= 0)
            return false; // already expired
        return true;
    }

    /// <summary>Get ALL edges for a node including invalidated history.</summary>
    public List<UniverseEdge> GetEdgeHistory(string nodeId)
    {
        var state = GetState();
        EnsureLoaded(state);
        return state.Graph.Edges
            .Where(e => e.Source == nodeId || e.Target == nodeId)
            .OrderByDescending(e => e.CreatedAt)
            .ToList();
    }

    public List<UniverseEdge> GetRelationshipsBetween(string a, string b) =>
        GetRelationshipsBetween(GetState(), a, b);

    private List<UniverseEdge> GetRelationshipsBetween(GraphState state, string a, string b)
    {
        EnsureLoaded(state);
        return state.Graph.Edges
            .Where(e => (e.Source == a && e.Target == b) || (e.Source == b && e.Target == a))
            .Where(e => e.IsCurrent)
            .ToList();
    }

    public List<UniverseNode> GetNeighbors(string nodeId, int depth = 1)
    {
        var state = GetState();
        EnsureLoaded(state);
        nodeId = NodeIdFor(nodeId);
        var visited = new HashSet<string> { nodeId };
        var frontier = new Queue<(string id, int d)>();
        frontier.Enqueue((nodeId, 0));

        while (frontier.Count > 0)
        {
            var (current, d) = frontier.Dequeue();
            if (d >= depth) continue;

            // Only traverse current (non-invalidated) edges
            foreach (var edge in GetEdgesFrom(current).Concat(GetEdgesTo(current)))
            {
                var neighbor = edge.Source == current ? edge.Target : edge.Source;
                if (visited.Add(neighbor))
                    frontier.Enqueue((neighbor, d + 1));
            }
        }

        visited.Remove(nodeId);
        return visited.Select(id => state.Nodes.GetValueOrDefault(id)).Where(n => n != null).ToList()!;
    }

    public string GetContextForNode(string nodeId)
    {
        EnsureLoaded();
        var node = GetNode(nodeId);
        if (node == null) return "";

        var lines = new List<string> { $"{node.Name} ({node.NodeType})" };
        foreach (var edge in GetAllEdges(nodeId))
        {
            var other = edge.Source == nodeId ? edge.Target : edge.Source;
            var otherNode = GetNode(other);
            var direction = edge.Source == nodeId ? "->" : "<-";
            lines.Add($"  {direction} [{edge.RelationType}] {otherNode?.Name ?? other} (weight: {edge.Weight:F1}, {edge.Sentiment})");
            if (!string.IsNullOrEmpty(edge.Description))
                lines.Add($"     {edge.Description}");
        }
        return string.Join("\n", lines);
    }

    /// <summary>
    /// Resolve a name or alias to a node ID. Checks exact ID match,
    /// then slugified name, then scans node aliases.
    /// </summary>
    public string? ResolveId(string nameOrAlias)
    {
        var state = GetState();
        EnsureLoaded(state);
        var slug = Slugify(nameOrAlias);
        if (state.Nodes.ContainsKey(slug)) return slug;

        // Search by name
        var byName = state.Nodes.Values.FirstOrDefault(n =>
            n.Name.Equals(nameOrAlias, StringComparison.OrdinalIgnoreCase));
        if (byName != null) return byName.Id;

        // Search aliases in properties
        var byAlias = state.Nodes.Values.FirstOrDefault(n =>
            n.Properties.TryGetValue("aliases", out var aliases)
            && aliases.Split(',', StringSplitOptions.TrimEntries)
                .Any(a => a.Equals(nameOrAlias, StringComparison.OrdinalIgnoreCase)));
        return byAlias?.Id;
    }

    /// <summary>
    /// Build a compact context block for a single entity — its key properties
    /// and immediate relationships. Designed for LLM prompt injection.
    /// </summary>
    public string GetEntityBrief(string nodeId)
    {
        EnsureLoaded();
        var node = GetNode(nodeId);
        if (node == null) return "";

        var lines = new List<string> { $"[{node.NodeType.ToUpperInvariant()}] {node.Name}" };

        // Include key identity properties inline
        foreach (var key in new[] { "gender", "pronouns", "role", "status", "age", "affiliation", "location",
                                     "category", "manufacturer", "sector", "tier_availability", "legality" })
        {
            if (node.Properties.TryGetValue(key, out var val) && val.Length > 0)
                lines.Add($"  {key}: {val}");
        }

        // Description (truncated)
        if (node.Properties.TryGetValue("description", out var desc) && desc.Length > 0)
            lines.Add($"  description: {(desc.Length > 400 ? desc[..397] + "..." : desc)}");

        // Narration voice rules (character-specific, harvested from high-scoring nodes)
        if (node.Properties.TryGetValue("narration_voice", out var nv) && nv.Length > 0)
            lines.Add($"  narration_voice: {(nv.Length > 600 ? nv[..597] + "..." : nv)}");

        // Relationships (current only)
        var edges = GetAllEdges(nodeId);
        if (edges.Count > 0)
        {
            lines.Add("  relationships:");
            foreach (var edge in edges.Take(15))
            {
                var other = edge.Source == nodeId ? edge.Target : edge.Source;
                var otherNode = GetNode(other);
                var dir = edge.Source == nodeId ? "->" : "<-";
                var desc2 = !string.IsNullOrEmpty(edge.Description) ? $" — {edge.Description}" : "";
                var since = !string.IsNullOrEmpty(edge.ValidFrom) ? $" [since {edge.ValidFrom}]" : "";
                lines.Add($"    {dir} [{edge.RelationType}] {otherNode?.Name ?? other}{desc2}{since}");
            }
            if (edges.Count > 15) lines.Add($"    ... and {edges.Count - 15} more");
        }

        // Recent history (key state changes)
        if (node.History.Count > 0)
        {
            lines.Add("  history:");
            foreach (var change in node.History.OrderByDescending(h => h.StoryPoint, StoryPointOrder).Take(5))
                lines.Add($"    [{change.StoryPoint}] {change.Property}: {change.OldValue} → {change.NewValue}");
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// Build scene context for the LLM: given a list of entity names that will
    /// appear in a scene, pull their full briefs plus 1-hop neighbor briefs.
    /// This is the method the generation pipeline should call before every write.
    /// </summary>
    public string GetSceneContext(IEnumerable<string> entityNames, int neighborDepth = 1)
    {
        var state = GetState();
        EnsureLoaded(state);
        var sections = new List<string>();
        var included = new HashSet<string>();

        // Primary entities — full briefs
        foreach (var name in entityNames)
        {
            var id = ResolveId(name);
            if (id == null || !included.Add(id)) continue;
            sections.Add(GetEntityBrief(id));
        }

        if (neighborDepth <= 0) return string.Join("\n\n", sections);

        // Neighbor entities — shorter briefs for context
        var neighborIds = new HashSet<string>();
        foreach (var id in included.ToList())
        {
            foreach (var neighbor in GetNeighbors(id, neighborDepth))
            {
                if (included.Contains(neighbor.Id)) continue;
                neighborIds.Add(neighbor.Id);
            }
        }

        if (neighborIds.Count > 0)
        {
            var neighborLines = new List<string> { "--- NEARBY ENTITIES ---" };
            foreach (var nid in neighborIds.Take(30))
            {
                var n = state.Nodes.GetValueOrDefault(nid);
                if (n == null) continue;
                var brief = $"[{n.NodeType.ToUpperInvariant()}] {n.Name}";
                if (n.Properties.TryGetValue("gender", out var g) && g.Length > 0) brief += $" ({g})";
                if (n.Properties.TryGetValue("role", out var r) && r.Length > 0) brief += $" — {r}";
                else if (n.Properties.TryGetValue("description", out var d) && d.Length > 0)
                    brief += $" — {(d.Length > 120 ? d[..117] + "..." : d)}";
                neighborLines.Add(brief);
            }
            sections.Add(string.Join("\n", neighborLines));
        }

        return string.Join("\n\n", sections);
    }

    /// <summary>
    /// Get graph statistics for diagnostics.
    /// </summary>
    public GraphStats GetStats()
    {
        var state = GetState();
        EnsureLoaded(state);
        var typeCounts = state.Nodes.Values
            .GroupBy(n => n.NodeType)
            .ToDictionary(g => g.Key, g => g.Count());
        var relCounts = state.Graph.Edges
            .GroupBy(e => e.RelationType)
            .ToDictionary(g => g.Key, g => g.Count());
        return new GraphStats { NodesByType = typeCounts, EdgesByType = relCounts };
    }

    public List<UniverseNode> Search(string query)
    {
        var state = GetState();
        EnsureLoaded(state);
        var q = query.ToLowerInvariant();
        return state.Nodes.Values
            .Where(n => n.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                     || n.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                     || n.Properties.Values.Any(v => v.Contains(q, StringComparison.OrdinalIgnoreCase)))
            .ToList();
    }

    // ── Mutations ───────────────────────────────────────────

    public void AddNode(UniverseNode node) => AddNode(GetState(), node);

    private void AddNode(GraphState state, UniverseNode node)
    {
        if (string.IsNullOrWhiteSpace(node.Id) || string.IsNullOrWhiteSpace(node.Name)) return;
        state.Nodes[node.Id] = node;
        if (node.EntityId is Guid entityId) state.EntityNodes[entityId] = node.Id;
        if (!state.Graph.ContainsVertex(node.Id))
            state.Graph.AddVertex(node.Id);

        // Maintain type index
        if (!string.IsNullOrWhiteSpace(node.NodeType))
        {
            if (!state.TypeIndex.TryGetValue(node.NodeType, out var typeSet))
            {
                typeSet = [];
                state.TypeIndex[node.NodeType] = typeSet;
            }
            typeSet.Add(node.Id);
        }

        // Maintain territory index — extract location from properties
        IndexNodeTerritory(state, node);

        NodeAdded?.Invoke(state.UniverseId, node);
    }

    private void IndexNodeTerritory(GraphState state, UniverseNode node)
    {
        var locationKeys = new[] { "location", "territory", "sovereign_territory", "home_turf" };
        foreach (var key in locationKeys)
        {
            if (node.Properties.TryGetValue(key, out var loc) && !string.IsNullOrWhiteSpace(loc))
            {
                // Extract known territory names
                var territories = ExtractTerritories(loc);
                foreach (var t in territories)
                {
                    if (!state.TerritoryIndex.TryGetValue(t, out var terrSet))
                    {
                        terrSet = [];
                        state.TerritoryIndex[t] = terrSet;
                    }
                    terrSet.Add(node.Id);
                }
            }
        }
    }

    private static readonly string[] KnownTerritories = [
        "The Shelf", "The Circuit", "The Clybourn Corridor", "Old Harbor", "Geartown",
        "The Spires", "The Core", "The Underworld", "The Gulch", "The Grind",
        "Mirror Mile", "The Threshold", "Dearborn Forge", "The Arcade"
    ];

    private static List<string> ExtractTerritories(string text)
    {
        var found = new List<string>();
        var lower = text.ToLowerInvariant();
        foreach (var t in KnownTerritories)
        {
            if (lower.Contains(t.ToLowerInvariant()))
                found.Add(t);
        }
        return found;
    }

    public void RemoveNode(string nameOrAlias)
    {
        var state = GetState();
        var id = ResolveId(nameOrAlias);
        if (id == null) return;

        // Clean indexes
        var node = state.Nodes.GetValueOrDefault(id);
        if (node != null)
        {
            if (state.TypeIndex.TryGetValue(node.NodeType, out var typeSet)) typeSet.Remove(id);
            foreach (var terrSet in state.TerritoryIndex.Values) terrSet.Remove(id);
            if (node.EntityId is Guid entityId) state.EntityNodes.Remove(entityId);
        }

        state.Nodes.Remove(id);
        state.Graph.RemoveVertex(id);
        Save();
        NodeRemoved?.Invoke(state.UniverseId, id);
    }

    public void AddEdge(UniverseEdge edge) => AddEdge(GetState(), edge);

    private void AddEdge(GraphState state, UniverseEdge edge)
    {
        if (string.IsNullOrWhiteSpace(edge.Source) || string.IsNullOrWhiteSpace(edge.Target)) return;
        if (edge.Source == edge.Target) return;  // a thing is never linked to itself (PRS-T1688)
        if (!state.Graph.ContainsVertex(edge.Source)) state.Graph.AddVertex(edge.Source);
        if (!state.Graph.ContainsVertex(edge.Target)) state.Graph.AddVertex(edge.Target);
        state.Graph.AddEdge(edge);
        EdgeAdded?.Invoke(state.UniverseId, edge);
    }

    /// <summary>
    /// Evolve a relationship — if one exists of the same type, invalidate it
    /// and create a new version. The old edge stays in the graph with an
    /// InvalidatedAt timestamp so we can query "what was true at chapter N".
    /// </summary>
    public void EvolveRelationship(string sourceId, string targetId, string storyId, string relationType, string description, double weight = 1.0, string sentiment = "neutral", string storyPoint = "")
    {
        var state = GetState();
        var existing = GetRelationshipsBetween(state, sourceId, targetId)
            .FirstOrDefault(e => e.RelationType == relationType);

        if (existing != null)
        {
            // Invalidate old edge (don't remove — keep for history)
            state.Graph.RemoveEdge(existing);
            var invalidated = existing with
            {
                InvalidatedAt = DateTime.UtcNow,
                ValidUntil = storyPoint,
            };
            state.Graph.AddEdge(invalidated);
            EdgeInvalidated?.Invoke(state.UniverseId, invalidated);

            // Create new version
            AddEdge(state, new UniverseEdge
            {
                Source = sourceId,
                Target = targetId,
                RelationType = relationType,
                Weight = Math.Clamp(existing.Weight + weight * 0.2, 0, 10),
                Sentiment = sentiment,
                Description = description,
                ModifiedBy = storyId,
                ValidFrom = storyPoint,
                CreatedAt = DateTime.UtcNow,
            });
        }
        else
        {
            AddEdge(state, new UniverseEdge
            {
                Source = sourceId,
                Target = targetId,
                RelationType = relationType,
                Weight = weight,
                Sentiment = sentiment,
                Description = description,
                ModifiedBy = storyId,
                ValidFrom = storyPoint,
                CreatedAt = DateTime.UtcNow,
            });
        }
    }

    /// <summary>
    /// Record a property change on a node with temporal tracking.
    /// E.g. character status changes from "alive" to "dead" at chapter 12.
    /// The current property value is updated AND the change is recorded in history.
    /// </summary>
    public void RecordPropertyChange(string nodeId, string property, string newValue, string storyPoint, string source = "")
    {
        var state = GetState();
        var node = state.Nodes.GetValueOrDefault(nodeId);
        if (node == null) return;

        var oldValue = node.Properties.GetValueOrDefault(property, "");
        if (oldValue == newValue) return;

        // Record the change
        var history = new List<PropertyChange>(node.History)
        {
            new()
            {
                Property = property,
                OldValue = oldValue,
                NewValue = newValue,
                StoryPoint = storyPoint,
                Source = source,
            }
        };

        // Update current value
        var props = new Dictionary<string, string>(node.Properties) { [property] = newValue };
        state.Nodes[nodeId] = node with { Properties = props, History = history };
    }

    /// <summary>
    /// Get the timeline of changes for a node — useful for displaying
    /// "what happened to this character" in the UI.
    /// </summary>
    public List<(string storyPoint, string description)> GetNodeTimeline(string nodeId)
    {
        var node = GetNode(nodeId);
        if (node == null) return [];

        var events = new List<(string storyPoint, string description)>();

        // Property changes
        foreach (var change in node.History.OrderBy(h => h.StoryPoint, StoryPointOrder))
            events.Add((change.StoryPoint, $"{change.Property}: {change.OldValue} → {change.NewValue}"));

        // Relationship history (including invalidated)
        foreach (var edge in GetEdgeHistory(nodeId).Where(e => !string.IsNullOrEmpty(e.ValidFrom)))
        {
            var other = edge.Source == nodeId ? edge.Target : edge.Source;
            var otherNode = GetNode(other);
            var otherName = otherNode?.Name ?? other;

            if (edge.InvalidatedAt != null)
                events.Add((edge.ValidUntil.Length > 0 ? edge.ValidUntil : "?",
                    $"[ended] {edge.RelationType} with {otherName}: {edge.Description}"));
            else
                events.Add((edge.ValidFrom, $"{edge.RelationType} with {otherName}: {edge.Description}"));
        }

        // StoryPointOrder, not ordinal: "chapter:12" sorted before "chapter:9".
        return events.OrderBy(e => e.storyPoint, StoryPointOrder).ToList();
    }

    // ── Maintenance ────────────────────────────────────────

    /// <summary>
    /// Deduplicate edges — merge edges between the same source/target with the same
    /// relation type. Keeps the highest-weight version. Returns count of removed duplicates.
    /// </summary>
    public int DeduplicateEdges() => DeduplicateEdges(GetState());

    private int DeduplicateEdges(GraphState state)
    {
        var allEdges = state.Graph.Edges.ToList();
        var seen = new Dictionary<string, UniverseEdge>();
        var toRemove = new List<UniverseEdge>();

        foreach (var edge in allEdges)
        {
            // An invalidated or ended edge is history, not a duplicate of the current one: without
            // the validity in the key, a superseded edge listed first (or heavier) deleted the live
            // edge between the same pair.
            var key = $"{edge.Source}|{edge.Target}|{edge.RelationType}|{(edge.IsCurrent ? "current" : $"{edge.InvalidatedAt:O}|{edge.ValidFrom}|{edge.ValidUntil}")}";
            if (seen.TryGetValue(key, out var existing))
            {
                // Keep the one with higher weight
                if (edge.Weight > existing.Weight)
                {
                    toRemove.Add(existing);
                    seen[key] = edge;
                }
                else
                {
                    toRemove.Add(edge);
                }
            }
            else
            {
                seen[key] = edge;
            }
        }

        foreach (var edge in toRemove)
            state.Graph.RemoveEdge(edge);

        if (toRemove.Count > 0) Save(state);
        return toRemove.Count;
    }

    /// <summary>Rebuild all indexes from current node data.</summary>
    public void RebuildIndexes() => RebuildIndexes(GetState());

    private void RebuildIndexes(GraphState state)
    {
        state.TypeIndex.Clear();
        state.TerritoryIndex.Clear();
        state.EdgeCountIndex.Clear();
        foreach (var node in state.Nodes.Values)
        {
            if (!string.IsNullOrWhiteSpace(node.NodeType))
            {
                if (!state.TypeIndex.TryGetValue(node.NodeType, out var typeSet))
                {
                    typeSet = [];
                    state.TypeIndex[node.NodeType] = typeSet;
                }
                typeSet.Add(node.Id);
            }
            IndexNodeTerritory(state, node);
        }
        // One pass over edges populates incident-count for every node — turns
        // the dashboard "top connected" loop from O(N×E) to O(N+E) build +
        // O(1) lookup. Only counts current edges to match GetAllEdges semantics.
        foreach (var e in state.Graph.Edges)
        {
            if (!e.IsCurrent) continue;
            if (!string.IsNullOrEmpty(e.Source))
                state.EdgeCountIndex[e.Source] = state.EdgeCountIndex.GetValueOrDefault(e.Source) + 1;
            if (!string.IsNullOrEmpty(e.Target) && !string.Equals(e.Source, e.Target, StringComparison.OrdinalIgnoreCase))
                state.EdgeCountIndex[e.Target] = state.EdgeCountIndex.GetValueOrDefault(e.Target) + 1;
        }
    }

    /// <summary>
    /// O(1) lookup for the total current incident-edge count for a node. Equivalent
    /// to <c>GetAllEdges(nodeId).Count</c> but uses the precomputed index from
    /// <see cref="RebuildIndexes"/> — required for the /dashboard "top connected"
    /// widget which would otherwise be O(N×E).
    /// </summary>
    public int GetEdgeCount(string nodeId)
    {
        var state = GetState();
        EnsureLoaded(state);
        return state.EdgeCountIndex.GetValueOrDefault(nodeId);
    }

    /// <summary>Get territory index stats for display.</summary>
    public Dictionary<string, int> GetTerritoryStats() =>
        GetState().TerritoryIndex.ToDictionary(kv => kv.Key, kv => kv.Value.Count);

    /// <summary>Get type index stats for display.</summary>
    public Dictionary<string, int> GetTypeStats() =>
        GetState().TypeIndex.ToDictionary(kv => kv.Key, kv => kv.Value.Count);

    // ── Persistence ─────────────────────────────────────────

    /// <summary>
    /// Per-universe cache filename. The world graph is universe-scoped at build time
    /// (SS-LAW-15) — a single shared <c>world_graph.json</c> was clobbered on every
    /// universe switch, dropping the other universe's nodes. Key the file on the
    /// scoped universe slug so each universe keeps its own cache side-by-side:
    /// <c>glmz_universe_graph.json</c>, <c>scry_universe_graph.json</c>, …
    /// Falls back to the universe id (or "world" when unscoped) if no slug is available.
    /// Derived from <paramref name="state"/>'s own UniverseId (not the ambient
    /// <see cref="UniverseScope"/>) so the filename is always correct for the state
    /// actually being saved/loaded/probed, independent of whichever universe happens
    /// to be ambient at the moment this is called.
    /// </summary>
    private string GraphFileName(GraphState state)
    {
        var slug = UniverseScope.Current?.ListUniverses()
            .FirstOrDefault(u => u.Id == state.UniverseId)?.Slug;
        if (string.IsNullOrWhiteSpace(slug))
            slug = state.UniverseId == Guid.Empty ? "world" : "u-" + state.UniverseId.ToString("N")[..8];
        return $"{slug}_v{BuilderVersion}_universe_graph.json";
    }

    /// <summary>
    /// Bump whenever the Build* code changes what a graph contains (PRS-T1688). The cache file name carries it, so a
    /// Hub running new builder code rebuilds instead of serving a graph the old code built: staleness otherwise
    /// only looks at data writes, and a deploy changes no data.
    /// </summary>
    private const int BuilderVersion = 22;

    public void Save() => Save(GetState());

    private void Save(GraphState state)
    {
        var snapshot = new GraphSnapshot
        {
            Format = GraphSnapshot.CurrentFormat,
            Nodes = state.Nodes.Values.ToList(),
            Edges = state.Graph.Edges.ToList(),
            LastSaved = DateTime.UtcNow,
        };

        // Mirror the Load() workaround: STJ recurses through Nodes/Edges/Properties
        // and blows the default 1 MB thread stack on the fully-built graph. Serialize
        // on a thread with a generous stack so Rebuild() can persist.
        Exception? error = null;
        var writer = new Thread(() =>
        {
            try
            {
                var json = JsonSerializer.Serialize(snapshot, JsonDefaults.Indented);
                var name = GraphFileName(state);
                File.WriteAllText(Path.Combine(paths.GraphDir, name), json);
                // Caches an older builder wrote for this universe are dead weight (about 40 MB each for GLMZ).
                var prefix = name[..name.IndexOf("_v", StringComparison.Ordinal)] + "_v";
                foreach (var old in Directory.GetFiles(paths.GraphDir, prefix + "*_universe_graph.json"))
                    if (!string.Equals(Path.GetFileName(old), name, StringComparison.OrdinalIgnoreCase))
                        try { File.Delete(old); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
            catch (Exception ex) { error = ex; }
        }, maxStackSize: 16 * 1024 * 1024);
        writer.Start();
        writer.Join();
        // The cache is regenerable; if disk is read-only (e.g. RealDataTests' guard,
        // a locked container volume) treat the write as best-effort. SQL is the
        // source of truth; the in-memory graph is already populated.
        if (error is UnauthorizedAccessException || error is IOException)
        {
            Serilog.Log.Debug(error, "universe graph cache write failed — continuing with in-memory graph");
            return;
        }
        if (error != null) throw error;
    }

    public void Load() => Load(GetState());

    private void Load(GraphState state)
    {
        var path = Path.Combine(paths.GraphDir, GraphFileName(state));
        if (!File.Exists(path)) return;

        GraphSnapshot? snapshot = null;
        Exception? error = null;

        // STJ recurses through Nodes/Edges/Properties and can blow the default 1 MB
        // thread stack on a fully-built world graph (~24 MB snapshot). StackOverflow
        // is uncatchable, so isolate the deserialize on a thread with a generous stack.
        var loader = new Thread(() =>
        {
            try
            {
                using var stream = File.OpenRead(path);
                snapshot = JsonSerializer.Deserialize<GraphSnapshot>(stream);
            }
            catch (Exception ex) { error = ex; }
        }, maxStackSize: 16 * 1024 * 1024);
        loader.Start();
        loader.Join();

        if (error != null)
        {
            Serilog.Log.Warning(error, "Corrupt graph file, will be rebuilt");
            return;
        }
        if (snapshot == null) return;
        // A cache from before per-entity nodes (PRS-T916) holds same-named entities merged into one
        // node; serving it would keep the merge until the next canon write. Ignore it: the empty graph
        // makes EnsureLoaded rebuild from SQL.
        if (snapshot.Format < GraphSnapshot.CurrentFormat)
        {
            Serilog.Log.Information("Graph cache {Path} predates per-entity nodes (format {Format}), rebuilding", path, snapshot.Format);
            return;
        }

        state.Graph.Clear();
        state.Nodes.Clear();
        state.EntityNodes.Clear();

        foreach (var node in snapshot.Nodes)
            AddNode(state, node);
        foreach (var edge in snapshot.Edges)
            AddEdge(state, edge);
    }

    public void Rebuild() => Rebuild(GetState());

    private void Rebuild(GraphState state)
    {
        lock (state.RebuildLock)
        {
          state.Rebuilding = true;
          // The builders read back through query methods (InferCorpRelationships →
          // GetNodesByType → EnsureLoaded). On a universe never loaded in this process that
          // re-entered Load, which cleared the half-built graph, loaded the old on-disk cache and
          // marked it loaded; this method then saved that old content as fresh. Loading=true
          // makes EnsureLoaded a no-op for the duration, and a finished rebuild IS loaded.
          var wasLoading = state.Loading;
          state.Loading = true;
          try
          {
            state.Graph.Clear();
            state.Nodes.Clear();
            state.EntityNodes.Clear();
            state.TypeIndex.Clear();
            state.TerritoryIndex.Clear();

            BuildFromDatabase(state);
            InferCorpRelationships(state);
            ResolvePlaceholders(state);
            StandardizeRelations(state);

            // Optimize: deduplicate edges and rebuild indexes
            var deduped = DeduplicateEdges(state);
            RebuildIndexes(state);

            System.Diagnostics.Debug.WriteLine($"[WorldGraph] Rebuild complete: {state.Nodes.Count} nodes, {state.Graph.EdgeCount} edges, {deduped} duplicates removed, {state.TypeIndex.Count} type indexes, {state.TerritoryIndex.Count} territory indexes");

            Save(state);
            state.Loaded = true;
          }
          finally { state.Rebuilding = false; state.Loading = wasLoading; }
        }
    }

    // ── Reference fields of every other record type (PRS-T1688) ─────────

    /// <summary>A reference field of a record type the bespoke builders do not model: the link it makes, whether the
    /// link points from the named thing to the record (Reversed), and the type of a node made for a name that matches
    /// no record ("character?" = a character when it reads as a personal name, else a group).</summary>
    private sealed record ReferenceField(string Key, string Relation, bool Reversed, string NewNodeType, string[]? OnlyTypes = null);

    private static readonly ReferenceField[] ReferenceFields =
    [
        new("manufacturer", "manufactured_by", false, EntityTypes.Organization),
        new("developers", "manufactured_by", false, EntityTypes.Organization),
        new("distributor", "distributed_by", false, EntityTypes.Organization),
        new("parent_corponation", "subsidiary_of", false, EntityTypes.Organization),
        new("owner", "owned_by", false, "character?"),
        new("source", "published_by", false, EntityTypes.Organization, ["news"]),
        new("reporter", "attributed_to", false, "character?", ["news"]),
        new("attribution", "attributed_to", false, "character?", ["quote"]),
        new("creator", "attributed_to", false, "character?", ["entertainment", "document"]),
        // Audience, place and user lists are free text ("dock workers", "All Tier 1 zones"): they link only what exists.
        new("location", "located_at", false, ""),
        new("locations", "located_at", false, ""),
        new("worn_by", "wears", true, ""),
        new("known_users", "uses", true, "", ["cyberware"]),
        new("entities_involved", "mentioned_in", true, ""),
        // An archetype names its near and opposite kinds; a slang term the dialect it comes from ("Harbor Patois —
        // from the dangerous water conditions"); a synthetic mind where it lives. Only what exists is linked.
        new("similar_to[].archetype", "associated_with", false, "", ["archetype"]),
        new("opposite_of", "associated_with", false, "", ["archetype"]),
        new("origin", "part_of", false, "", ["vocabulary"]),
        new("habitat", "located_at", false, "", ["synthetic"]),
    ];

    /// <summary>
    /// The entity tags in the books are the world's hyperlinks (author 2026-12-16): every record tagged in a canon
    /// book's prose (its inline entity tags) is linked to that book ("mentioned_in"), so two things that share a story reach each other through
    /// it. One node per book on the timeline (id <c>book~{nodeId:N}</c>, type "book"); drafts and archived books are left out.
    /// </summary>
    private void BuildBookAppearances(GraphState state)
    {
        if (sql == null) return;
        using var ctx = sql.CreateDbContext();
        var nodes = ctx.Nodes.IgnoreQueryFilters().AsNoTracking()
            .Where(n => state.UniverseId == Guid.Empty || n.UniverseId == state.UniverseId)
            .Select(n => new { n.Id, n.ParentNodeId, IsBook = n is Prose.Core.Data.Entities.BookNode,
                n.Title, n.Timeline, n.IsArchived }).ToList();
        var byId = nodes.ToDictionary(n => n.Id);
        // The node type is the structure; Kind is only a display label (Node.cs). A book is part of the world when it
        // has a place on the universe's timeline; drafts have none (a draft can sit in a series, so that is no test).
        // IsCanon is the author's voice gold-standard flag, not this.
        var books = nodes.Where(n => n.IsBook && !n.IsArchived && n.Timeline != null).ToDictionary(n => n.Id);
        if (books.Count == 0) return;
        var bookOf = new Dictionary<Guid, Guid?>();
        Guid? BookOf(Guid id)
        {
            if (bookOf.TryGetValue(id, out var known)) return known;
            Guid? found = null;
            var cur = id;
            for (var depth = 0; depth < 32 && byId.TryGetValue(cur, out var n); depth++)
            {
                if (books.ContainsKey(n.Id)) { found = n.Id; break; }
                if (n.ParentNodeId is not Guid parent) break;
                cur = parent;
            }
            return bookOf[id] = found;
        }
        // The tags are inline in the beat text (<entity guid="…">); BeatMarkup reads them as every writer does.
        var inBooks = nodes.Where(n => BookOf(n.Id) != null).Select(n => n.Id).ToList();
        var pairs = new HashSet<(Guid Entity, Guid Book)>();
        foreach (var chunk in inBooks.Chunk(500))
            foreach (var bn in ctx.BeatNodes.AsNoTracking().Where(b => chunk.Contains(b.NodeId))
                         .Select(b => new { b.NodeId, b.Beat!.Text }).ToList())
                if (BookOf(bn.NodeId) is Guid book)
                    foreach (var entity in BeatMarkup.ExtractEntityGuids(bn.Text)) pairs.Add((entity, book));
        foreach (var book in pairs.Select(p => p.Book).Distinct())
            AddNode(state, new UniverseNode { Id = $"book~{book:N}", Name = books[book].Title, NodeType = "book" });
        foreach (var (entity, book) in pairs)
            if (state.EntityNodes.TryGetValue(entity, out var node))
                AddEdge(state, new UniverseEdge { Source = node, Target = $"book~{book:N}", RelationType = "mentioned_in", Weight = 0.3 });
    }

    /// <summary>Node of the "Unattributed" record: every quote, joke or saying with no speaker on record.</summary>
    private const string UnattributedNode = "unattributed";

    /// <summary>The record types the bespoke Build* methods do not model, each with its typed load-all.</summary>
    private static readonly (string Type, Func<ProseDbContext, System.Collections.IEnumerable> LoadAll)[] ReferenceRecordLoaders =
    [
        ("apparel", db => ApparelMapper.LoadAll(db)),
        ("consumer_good", db => ConsumerGoodMapper.LoadAll(db)),
        ("cyberware", db => CyberwareMapper.LoadAll(db)),
        ("pharmaceutical", db => PharmaceuticalMapper.LoadAll(db)),
        ("genemod", db => GenemodMapper.LoadAll(db)),
        ("transportation", db => TransportationMapper.LoadAll(db)),
        ("ammunition", db => AmmunitionMapper.LoadAll(db)),
        ("material", db => MaterialMapper.LoadAll(db)),
        ("subsidiary", db => SubsidiaryMapper.LoadAll(db)),
        ("news", db => NewsMapper.LoadAll(db)),
        ("quote", db => QuoteMapper.LoadAll(db)),
        ("entertainment", db => EntertainmentMapper.LoadAll(db)),
        ("document", db => DocumentMapper.LoadAll(db)),
        ("contract", db => ContractMapper.LoadAll(db)),
        ("synthetic", db => SyntheticMapper.LoadAll(db)),
        ("automaton", db => AutomatonMapper.LoadAll(db)),
        ("archetype", db => ArchetypeMapper.LoadAll(db)),
        ("vocabulary", db => VocabularyMapper.LoadAll(db)),
    ];

    /// <summary>Values that say there is no single named thing ("various", "self-released").</summary>
    private static readonly Regex NoNamedThing = new(@"^(various|unknown|n/?a|none|self[- ]\w+|fully self[- ]\w+|widespread|multiple|street[ -]custom|custom|assembled|no label|unbranded|homemade|hand-?made|shrine-made|issued by\b.*|pirate[_ ]feed|anonymous|unattributed|classified|varies|\?)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Every record type the bespoke builders skip (apparel, consumer goods, cyberware, news, quotes, contracts,
    /// entertainment, subsidiaries, materials ...) names other things in its fields: who makes it, who sells it,
    /// its parent company, the outlet a story ran in, who said a quote, where it is. Those fields become standard
    /// links. A name that is not yet a node becomes an Unknown node with a "role" hint; ResolvePlaceholders then folds
    /// it into the record it names (alias, old name ...) or types it by that hint. "entities_involved" only links
    /// names that already exist: a story naming a corporation does not make one.
    /// </summary>
    private void BuildReferenceFields(GraphState state)
    {
        if (sql == null) return;
        using var ctx = sql.CreateDbContext();
        // The typed tables are the record (Records.Json is a stale relic for these types): each type's own LoadAll,
        // the same projection CanonRecordLoader serves one record from.
        foreach (var (entityType, loadAll) in ReferenceRecordLoaders)
        foreach (var record in loadAll(ctx))
        {
            var root = JsonSerializer.SerializeToElement(record, record.GetType());
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("id", out var idEl)
                || !Guid.TryParse(idEl.GetString(), out var entityId)) continue;
            var row = (EntityId: entityId, EntityType: entityType);
            if (!state.EntityNodes.TryGetValue(row.EntityId, out var self)) continue;
            {
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                // A quote nobody is on record as saying belongs to the one blanket speaker (author 2026-12-16).
                if (entityType == "quote" && state.Nodes.ContainsKey(UnattributedNode)
                    && !(root.TryGetProperty("attribution", out var said) && FieldNames(said).Any(n => CleanReference(n) != null)))
                    AddEdge(state, new UniverseEdge { Source = self, Target = UnattributedNode, RelationType = "attributed_to" });
                foreach (var field in ReferenceFields)
                {
                    if (field.OnlyTypes != null && !field.OnlyTypes.Contains(row.EntityType, StringComparer.OrdinalIgnoreCase)) continue;
                    foreach (var value in FieldValues(root, field.Key))
                    foreach (var raw in FieldNames(value))
                    {
                        var name = CleanReference(raw);
                        if (name == null || !seen.Add(field.Relation + "|" + name)) continue;
                        var nodeId = Slugify(name);
                        if (nodeId.Length == 0 || nodeId == self) continue;
                        if (!state.Nodes.ContainsKey(nodeId))
                        {
                            // A missing maker, seller, outlet or parent becomes a stub; a speaker only when it is a person's name.
                            if (field.NewNodeType.Length == 0) continue;
                            var role = field.NewNodeType;
                            if (role == "character?")
                                role = CompanyWord.IsMatch(name) ? EntityTypes.Organization
                                    : PersonalName.IsMatch(name) ? EntityTypes.Character : "";
                            if (role.Length == 0) continue;
                            var props = new Dictionary<string, string> { ["role"] = role };
                            AddNode(state, new UniverseNode { Id = nodeId, Name = name, NodeType = EntityTypes.Unknown, Properties = props });
                        }
                        AddEdge(state, new UniverseEdge
                        {
                            Source = field.Reversed ? nodeId : self,
                            Target = field.Reversed ? self : nodeId,
                            RelationType = field.Relation,
                            Description = name == raw.Trim() ? "" : raw.Trim(),
                        });
                    }
                }
            }
        }
    }

    /// <summary>Records on the folded-into node each placeholder name folded into it ("folded_names", '|'-separated),
    /// so the merge can be reviewed and its spellings made aliases.</summary>
    private static void NoteFold(GraphState state, string target, string name)
    {
        if (!state.Nodes.TryGetValue(target, out var node) || string.Equals(node.Name, name, StringComparison.OrdinalIgnoreCase)) return;
        var names = (node.Properties.GetValueOrDefault("folded_names") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries).ToList();
        if (names.Contains(name, StringComparer.OrdinalIgnoreCase)) return;
        names.Add(name.Trim());
        node.Properties["folded_names"] = string.Join('|', names);
    }

    private static string Compact(string name)
    {
        var k = new string(name.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        return k.EndsWith('s') ? k[..^1] : k;
    }

    private static bool RoleFits(string? role, string targetType) => role switch
    {
        null => true,
        EntityTypes.Organization => targetType is EntityTypes.Organization or EntityTypes.Faction or "corponation" or "subsidiary",
        EntityTypes.Character => targetType is EntityTypes.Character or "synthetic" or "archetype",
        _ => true,
    };

    /// <summary>A word that makes a name a company or a group, not a person ("Axiom Corponation", "Ghost Frequency Network").</summary>
    private static readonly Regex CompanyWord = new(@"\b(Corponation|Corporation|Corp|Inc|Industries|Systems|Media|Network|Networks|Labs|Group|Consortium|Collective|Foundation|Holdings|Solutions|Press|News|Broadcasting|Radio|Times|Journal|Review|Gazette|Signal|Wire|Monitor|Studios|Records|Society|Institute|University|Council|Authority|Agency|Syndicate|Coalition|Union)\b", RegexOptions.Compiled);

    private static readonly Regex DesignatedName = new(@"^\p{Lu}[\p{L}'’.-]+(?: \p{Lu}[\p{L}'’.-]+){1,3}-\d+$", RegexOptions.Compiled);
    private static readonly Regex GroupWord = new(@"\b(Coalition|Collective|Syndicate|Union|Group|Society|Alliance|Cooperative|Guild)\b", RegexOptions.Compiled);

    private static readonly Regex PersonalName = new(@"^\p{Lu}[\p{L}'’.-]+(?: \p{Lu}[\p{L}'’.-]+){1,3}$", RegexOptions.Compiled);

    /// <summary>The names a field holds: a string, a JSON array, or a list written as text ("['a', 'b']").</summary>
    /// <summary>The values at a field path: "a" is a top field, "a.b" a field inside it, "a[].b" that field in each
    /// object of a list ("similar_to[].archetype").</summary>
    private static IEnumerable<JsonElement> FieldValues(JsonElement root, string key)
    {
        IEnumerable<JsonElement> cur = [root];
        foreach (var step in key.Split('.'))
        {
            var each = step.EndsWith("[]");
            var name = each ? step[..^2] : step;
            cur = cur.SelectMany(e => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
                ? each && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().ToList() : [v]
                : (IEnumerable<JsonElement>)[]).ToList();
        }
        return cur;
    }

    private static IEnumerable<string> FieldNames(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } s) yield return s;
            yield break;
        }
        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { Length: > 0 } text) yield break;
        var t = text.Trim();
        if (t.StartsWith('[') && t.EndsWith(']'))
        {
            foreach (var part in t[1..^1].Split(',', StringSplitOptions.TrimEntries))
                if (part.Trim('\'', '"', ' ') is { Length: > 0 } p) yield return p;
            yield break;
        }
        // "Goretek (trousers); Sable Freight (henley); Dockmaster (boots)": one maker per part.
        foreach (var part in t.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            yield return part;
    }

    /// <summary>The thing a reference value names, or null for filler and prose: the text before a parenthesis,
    /// dash, slash, semicolon or comma, at most 60 characters.</summary>
    private static string? CleanReference(string raw)
    {
        var v = raw.Trim().Trim('\'', '"');
        // Wiki markup that leaked into a field: "[[NeoCortex Industries|5d2d…]]" names NeoCortex Industries.
        var wiki = Regex.Match(v, @"^\[\[([^|\]]+)(?:\|[^\]]*)?\]\]$");
        if (wiki.Success) v = wiki.Groups[1].Value.Trim();
        v = Regex.Replace(v, @"^(probably|possibly|likely|allegedly)\s+", "", RegexOptions.IgnoreCase);
        if (v.Length < 2 || NoNamedThing.IsMatch(v)) return null;
        // A field code ("oral_tradition", "underground_only"), or a description ending in a lowercase word
        // ("the Gray Zone chemist") rather than a name.
        if (v.Contains('_') && !v.Contains(' ')) return null;
        if (v.StartsWith("Unnamed ", StringComparison.OrdinalIgnoreCase)) return null;
        var cut = v.IndexOfAny(['(', ';', '—', '–']);
        foreach (var sep in new[] { " / ", " - ", ", " })
        {
            var i = v.IndexOf(sep, StringComparison.Ordinal);
            if (i > 0 && (cut < 0 || i < cut)) cut = i;
        }
        if (cut > 0) v = v[..cut].Trim();
        // A sentence, not a name: two or more lowercase words ("Base suit is surplus Crucible industrial workwear").
        var lower = v.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Count(w => char.IsLower(w[0]) && w is not ("and" or "of" or "the" or "de" or "la" or "du" or "von" or "van" or "da"));
        if (v.Length == 0) return null;
        var last = v.Split(' ', StringSplitOptions.RemoveEmptyEntries)[^1];
        if (char.IsLower(last[0]) && !Regex.IsMatch(last, @"^(corponation|inc\.?|co\.?|ltd\.?|llc)$")) return null;
        return v.Length is >= 2 and <= 60 && lower < 2 && !NoNamedThing.IsMatch(v) ? v : null;
    }

    // ── Placeholders and the standard vocabulary (PRS-T1688) ─────────────

    /// <summary>
    /// A name typed into another record's list field (a place's related list, a weapon's known users, a character's
    /// relationships) became its own Unknown node whenever its spelling missed the record it names: an alias ("Kyle"),
    /// an old name from a rename (DeprecatedEntityNames), a parenthetical ("Hansei BioSystems (sabbatical funder)"),
    /// or a name ExtractPlaceName cut at 30 characters. A placeholder that names exactly one record that way is
    /// folded into it: its links move over and the placeholder goes. One that names nothing keeps its node and takes
    /// a type from its role: a group that carries or uses a thing is an archetype, a personal name a character.
    /// </summary>
    private void ResolvePlaceholders(GraphState state)
    {
        var owners = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        void Index(string? name, string nodeId)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            var k = name.Trim();
            if (k.Length < 3) return;
            if (!owners.TryGetValue(k, out var set)) owners[k] = set = [];
            set.Add(nodeId);
        }
        foreach (var n in state.Nodes.Values.Where(n => n.EntityId != null))
        {
            Index(n.Name, n.Id);
            // A title is often named without its subtitle: "Counters" for "Counters (They Count Everything)".
            var untitled = Regex.Replace(n.Name, @"\s*\([^)]*\)\s*$", "").Trim();
            if (untitled.Length >= 6 && untitled != n.Name) Index(untitled, n.Id);
            if (n.Properties.TryGetValue("aliases", out var aliases))
                foreach (var a in aliases.Split(',', StringSplitOptions.TrimEntries)) Index(a, n.Id);
        }
        if (sql != null)
        {
            using var ctx = sql.CreateDbContext();
            var renamed = ctx.DeprecatedEntityNames.AsNoTracking();
            if (state.UniverseId != Guid.Empty) renamed = renamed.Where(d => d.UniverseId == state.UniverseId);
            foreach (var d in renamed.Select(d => new { d.DeprecatedName, d.CanonicalName, d.EntityId }).ToList())
            {
                var target = d.EntityId is Guid g && state.EntityNodes.TryGetValue(g, out var byEntity) ? byEntity
                    : owners.TryGetValue(d.CanonicalName.Trim(), out var s) && s.Count == 1 ? s.First() : null;
                if (target != null) Index(d.DeprecatedName, target);
            }
        }
        var uniqueNames = owners.Where(kv => kv.Value.Count == 1).Select(kv => (Name: kv.Key, Node: kv.Value.First())).ToList();
        string? Unique(string name) => owners.TryGetValue(name.Trim(), out var s) && s.Count == 1 ? s.First() : null;
        var companyNodes = state.Nodes.Values.Where(n => n.EntityId != null && n.NodeType is EntityTypes.Organization
            or EntityTypes.Faction or "corponation" or "subsidiary").Select(n => n.Id).ToHashSet();
        string? Resolve(string name, string? role = null)
        {
            // A field that holds an entity id instead of a name ("lives at 01a13706-...").
            if (Guid.TryParse(name.Trim(), out var named) && state.EntityNodes.TryGetValue(named, out var byId)) return byId;
            var hit = Unique(name);
            if (hit != null) return hit;
            var bare = Regex.Replace(name, @"\s*\([^)]*\)", "").Trim();
            if (bare.Length >= 3 && bare != name && (hit = Unique(bare)) != null) return hit;
            // "The Lotus Syndicate / Lotus Syndicate": either spelling.
            foreach (var part in name.Split(" / ", StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Skip(name.Contains(" / ") ? 0 : 1))
                if (part.Length >= 3 && (hit = Unique(part)) != null) return hit;
            if (role == EntityTypes.Organization)
            {
                // A company named short, shouted or with a trailing word ("ARCTURUS DEFENSE", "Zheng",
                // "Vantablack Media subsidiary") is the one company whose name it begins.
                var core = Regex.Replace(bare, @"\s+(subsidiary|division|corp\.?|corporation|inc\.?|ltd\.?|llc|co\.?)$", "", RegexOptions.IgnoreCase).Trim();
                if (core.Length >= 3 && core != bare && (hit = Unique(core)) != null) return hit;
                var companies = uniqueNames.Where(x => companyNodes.Contains(x.Node) && x.Name.Length > core.Length
                        && x.Name.StartsWith(core, StringComparison.OrdinalIgnoreCase) && x.Name[core.Length] is ' ' or '-')
                    .Select(x => x.Node).Distinct().Take(2).ToList();
                if (core.Length >= 4 && companies.Count == 1) return companies[0];
                // Spelled without the hyphen or the plural ("ZHENGDAO BIOELECTRIC", "LAZARUS PHARMACEUTICAL"): the one
                // company whose letters are the same.
                var key = Compact(core);
                if (key.Length >= 6)
                {
                    var twins = uniqueNames.Where(x => companyNodes.Contains(x.Node) && Compact(x.Name) == key)
                        .Select(x => x.Node).Distinct().Take(2).ToList();
                    if (twins.Count == 1) return twins[0];
                }
            }
            // A product named under another maker keeps its model and nickname: "Meridian Munitions Holdout-380
            // 'Ankle Biter'" is the one record ending "Holdout-380 'Ankle Biter'".
            var model = Regex.Match(name, @"\S+-\d+\S* ['‘’""][^'‘’""]+['‘’""]$");
            if (model.Success)
            {
                var same = uniqueNames.Where(x => x.Name.EndsWith(model.Value, StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Node).Distinct().Take(2).ToList();
                if (same.Count == 1) return same[0];
            }
            if (name.Length is >= 28 and <= 30)  // ExtractPlaceName's 30-character cut
            {
                var prefixed = uniqueNames.Where(x => x.Name.Length > name.Length && x.Name.StartsWith(name, StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Node).Distinct().Take(2).ToList();
                if (prefixed.Count == 1) return prefixed[0];
            }
            return null;
        }

        var incoming = state.Graph.Edges.GroupBy(e => e.Target).ToDictionary(g => g.Key, g => g.ToList());
        int folded = 0, typed = 0;
        foreach (var p in state.Nodes.Values.Where(n => n.EntityId == null
                     && (n.NodeType is EntityTypes.Unknown or EntityTypes.Organization || Guid.TryParse(n.Name.Trim(), out _))).ToList())
        {
            // A company another builder left as a name (a weapon's maker) folds by the same company rules.
            var role = p.Properties.GetValueOrDefault("role") ?? (p.NodeType == EntityTypes.Organization ? EntityTypes.Organization : null);
            var target = Resolve(p.Name, role);
            if (target == null || target == p.Id || !state.Nodes.ContainsKey(target)) continue;
            // A role says what kind of thing the name is: a maker never folds into a TV show, a person never into a
            // company ("Chef Bastian Olusegun-Vreeland" is not his show; "Stratum" the maker is not the anthology).
            if (!RoleFits(role, state.Nodes[target].NodeType)) continue;
            var outs = state.Graph.TryGetOutEdges(p.Id, out var o) ? o.ToList() : [];
            var ins = incoming.GetValueOrDefault(p.Id) ?? [];
            NoteFold(state, target, p.Name);
            state.Nodes.Remove(p.Id);
            state.Graph.RemoveVertex(p.Id);
            foreach (var e in outs)
                if (e.Target != target && state.Nodes.ContainsKey(e.Target)) AddEdge(state, e with { Source = target });
            foreach (var e in ins)
                if (e.Source != target && state.Nodes.ContainsKey(e.Source)) AddEdge(state, e with { Target = target });
            folded++;
        }

        // Company stubs that are one maker spelled several ways ("SynapTech", "SYNAPTECH SENSORY SYSTEMS",
        // "VoltCloud Inc."): fold a stub into the one other stub whose name it begins or equals without a suffix.
        static string CompanyCore(string n) => Regex.Replace(n.Trim(), @"[\s,]+(subsidiary|division|corp\.?|corporation|inc\.?|ltd\.?|llc|co\.?)$", "", RegexOptions.IgnoreCase).Trim();
        var stubs = state.Nodes.Values.Where(n => n.EntityId == null && n.NodeType == EntityTypes.Unknown
                && n.Properties.GetValueOrDefault("role") == EntityTypes.Organization)
            .Select(n => (Node: n, Core: CompanyCore(n.Name))).ToList();
        incoming = state.Graph.Edges.GroupBy(e => e.Target).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var (stub, core) in stubs.OrderBy(x => x.Core.Length))
        {
            if (core.Length < 4 || !state.Nodes.ContainsKey(stub.Id)) continue;
            var into = stubs.Where(x => x.Node.Id != stub.Id && state.Nodes.ContainsKey(x.Node.Id)
                    && (string.Equals(x.Core, core, StringComparison.OrdinalIgnoreCase) && x.Node.Name.Length < stub.Name.Length
                        || x.Core.Length > core.Length && x.Core.StartsWith(core, StringComparison.OrdinalIgnoreCase) && x.Core[core.Length] is ' ' or '-'))
                .Select(x => x.Node.Id).Distinct().Take(2).ToList();
            if (into.Count != 1) continue;
            var target = into[0];
            var outs = state.Graph.TryGetOutEdges(stub.Id, out var o) ? o.ToList() : [];
            var ins = incoming.GetValueOrDefault(stub.Id) ?? [];
            NoteFold(state, target, stub.Name);
            foreach (var earlier in (stub.Properties.GetValueOrDefault("folded_names") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries))
                NoteFold(state, target, earlier);
            state.Nodes.Remove(stub.Id);
            state.Graph.RemoveVertex(stub.Id);
            foreach (var e in outs) if (e.Target != target && state.Nodes.ContainsKey(e.Target)) AddEdge(state, e with { Source = target });
            foreach (var e in ins) if (e.Source != target && state.Nodes.ContainsKey(e.Source)) AddEdge(state, e with { Target = target });
            incoming = state.Graph.Edges.GroupBy(e => e.Target).ToDictionary(g => g.Key, g => g.ToList());
            folded++;
        }

        var personalName = PersonalName;
        incoming = state.Graph.Edges.GroupBy(e => e.Target).ToDictionary(g => g.Key, g => g.ToList());
        foreach (var p in state.Nodes.Values.Where(n => n.EntityId == null && n.NodeType == EntityTypes.Unknown).ToList())
        {
            var outs = state.Graph.TryGetOutEdges(p.Id, out var o) ? o.ToList() : [];
            var ins = incoming.GetValueOrDefault(p.Id) ?? [];
            string? role = p.Properties.TryGetValue("role", out var hinted) ? hinted
                : outs.Any(e => e.RelationType is "wields" or "uses") ? "archetype"
                : personalName.IsMatch(p.Name.Trim()) ? EntityTypes.Character
                : ins.Any(e => state.Nodes.TryGetValue(e.Source, out var src) && src.NodeType == EntityTypes.Character) ? "archetype"
                // A clone or synthetic designation on a person's name ("Elena Vasquez-9").
                : DesignatedName.IsMatch(p.Name.Trim()) ? EntityTypes.Character
                : GroupWord.IsMatch(p.Name) ? EntityTypes.Organization
                // A model designation ("GCE-3", "IBK-0441") names a made thing.
                : Regex.IsMatch(p.Name, @"\b[A-Z]{2,}-\d+\b") ? EntityTypes.Equipment
                // A described group of people ("Criminal betting syndicates", "the Gray Zone communities").
                : p.Name.Split(' ').Count(w => w.Length > 3 && char.IsLower(w[0])) >= 1 ? "archetype"
                : null;
            if (role == null) continue;
            state.Nodes[p.Id] = p with { NodeType = role, Properties = new(p.Properties) { ["stub"] = "derived" } };
            typed++;
        }
        System.Diagnostics.Debug.WriteLine($"[WorldGraph] placeholders: {folded} folded into the records they name, {typed} typed by role");
    }

    /// <summary>
    /// Puts every link on the standard vocabulary (<see cref="RelationVocabulary"/>), as prose --normalize-edges does
    /// for the Edges table: a wording resolves through the RelationTypeAliases registry, an inverse name turns the link
    /// around, and a hand-written wording stays as the description. A place's "related" list says what kind of tie it
    /// is by what it names: a product is available there, a person frequents it, an organization is located there, a
    /// material is what it is made of, another place adjoins it.
    /// </summary>
    private void StandardizeRelations(GraphState state)
    {
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        if (sql != null)
        {
            using var ctx = sql.CreateDbContext();
            foreach (var a in ctx.RelationTypeAliases.AsNoTracking().Select(a => new { a.Alias, a.CanonicalRelationType }).ToList())
                aliases[RelationVocabulary.Normalize(a.Alias)] = RelationVocabulary.Normalize(a.CanonicalRelationType);
        }
        foreach (var e in state.Graph.Edges.ToList())
        {
            (string Type, bool Reversed)? std =
                RelationVocabulary.Normalize(e.RelationType) == "related_to"
                && state.Nodes.TryGetValue(e.Source, out var from) && from.NodeType == EntityTypes.Place
                && state.Nodes.TryGetValue(e.Target, out var to)
                    ? PlaceTie(to.NodeType)
                    : RelationVocabulary.Resolve(e.RelationType, aliases);
            if (std is not { } s || (s.Type == e.RelationType && !s.Reversed)) continue;
            var description = RelationVocabulary.IsHandWritten(e.RelationType) && !e.Description.Contains(e.RelationType, StringComparison.OrdinalIgnoreCase)
                ? (e.Description.Length == 0 ? e.RelationType : $"{e.RelationType}: {e.Description}")
                : e.Description;
            state.Graph.RemoveEdge(e);
            AddEdge(state, e with
            {
                Source = s.Reversed ? e.Target : e.Source,
                Target = s.Reversed ? e.Source : e.Target,
                RelationType = s.Type,
                Description = description,
            });
        }
    }

    static (string Type, bool Reversed) PlaceTie(string namedType) => namedType switch
    {
        EntityTypes.Weapon or EntityTypes.Equipment or "apparel" or "consumer_good" or "cyberware" or "pharmaceutical"
            or "transportation" or "genemod" or "ammunition" => ("available_at", true),
        "material" => ("made_of", false),
        EntityTypes.Character or "archetype" or "synthetic" => ("frequents", true),
        EntityTypes.Faction or EntityTypes.Organization or "corponation" or "subsidiary" => ("located_at", true),
        EntityTypes.Place => ("adjacent_to", false),
        _ => ("associated_with", false),
    };

    // ── Graph Builders (from canon.json) ────────────────────

    private void BuildFromDatabase(GraphState state)
    {
        BuildCharacters(state);
        BuildDistricts(state);
        BuildFactions(state);
        BuildCorponations(state);
        BuildWeaponry(state);
        BuildEquipment(state);
        BuildTechnology(state);
        LinkDistrictFrequentedBy(state);
        BuildRemainingEntities(state);
        BuildReferenceFields(state);
        BuildBookAppearances(state);
        BuildEdgesFromSqlTable(state);
    }

    /// <summary>
    /// Loads the real typed <c>Edges</c> SQL table (RFC 0007 relationalization) and wires those
    /// rows into the graph, additive to every narrative-text-derived edge the bespoke Build*
    /// methods above already produced. Before this, the graph's only source of edges was regex
    /// parsing of free-text fields (e.g. <see cref="BuildCorponations"/> deriving
    /// <c>controls_territory</c> from <c>SovereignTerritory</c>) — real relationship rows created
    /// via <c>create_relationship</c>/MCP (owns, made_by, makes, based_in, etc.) were completely
    /// invisible to <see cref="GetNeighbors"/>/<see cref="GetAllEdges"/> no matter how often the
    /// graph rebuilt. Runs LAST in <see cref="BuildFromDatabase"/> so as many Source/Target
    /// entities as possible already have graph vertices from the node-building passes above.
    /// Deliberately does not deduplicate against narrative-derived edges itself — the exact-match
    /// pass in <see cref="DeduplicateEdges(GraphState)"/> (called right after <c>BuildFromDatabase</c>
    /// in <see cref="Rebuild"/>) already covers Source|Target|RelationType collisions.
    /// </summary>
    private void BuildEdgesFromSqlTable(GraphState state)
    {
        if (sql == null) return;
        using var ctx = sql.CreateDbContext();

        // Same Guid.Empty guard as IsStale(): Guid.Empty means "no active universe scoping"
        // (tests / design-time) where every real row still carries a real, non-empty
        // UniverseId, so filtering by "= Guid.Empty" would match nothing — load everything
        // instead. When scoped, the Edges DbSet also carries its own ambient HasQueryFilter
        // keyed on UniverseScope.EffectiveId, so this is belt-and-suspenders with that filter,
        // not a replacement for it.
        var edgesQuery = ctx.Edges.AsNoTracking();
        if (state.UniverseId != Guid.Empty)
            edgesQuery = edgesQuery.Where(e => e.UniverseId == state.UniverseId);

        var edges = edgesQuery
            .Select(e => new { e.SourceId, e.TargetId, e.RelationType, e.Weight, e.Sentiment, e.Description, e.InvalidatedAt })
            .ToList();
        if (edges.Count == 0) return;

        // Endpoints resolve by entity id to the entity's own node (PRS-T916): BuildRemainingEntities
        // mapped every Entities row in this universe. Keying by name sent a live entity's edges to
        // whichever same-named node won (an archived one, after a prune) and merged the two entities.
        // An endpoint the map lacks (an entity outside the universe scope) falls back to its name.
        var idsNeeded = edges.Select(e => e.SourceId).Concat(edges.Select(e => e.TargetId))
            .Distinct().Where(id => !state.EntityNodes.ContainsKey(id)).ToList();
        var idToSlug = idsNeeded.Count == 0 ? new Dictionary<Guid, string>() : ctx.Entities.AsNoTracking()
            .Where(en => idsNeeded.Contains(en.Id))
            .Select(en => new { en.Id, en.Name })
            .ToList()
            .ToDictionary(en => en.Id, en => Slugify(en.Name));
        string? NodeOf(Guid entityId) =>
            state.EntityNodes.TryGetValue(entityId, out var nodeId) ? nodeId : idToSlug.GetValueOrDefault(entityId);

        foreach (var edge in edges)
        {
            var sourceSlug = NodeOf(edge.SourceId);
            var targetSlug = NodeOf(edge.TargetId);
            // Skip edges whose endpoint entity has no resolvable name, or whose endpoint
            // isn't already a node the graph knows about (only wire edges between nodes the
            // graph actually has — AddEdge would silently auto-vertex an unknown slug, which
            // would put a nameless/typeless phantom node in the graph).
            if (string.IsNullOrEmpty(sourceSlug) || string.IsNullOrEmpty(targetSlug)) continue;
            if (!state.Nodes.ContainsKey(sourceSlug) || !state.Nodes.ContainsKey(targetSlug)) continue;

            AddEdge(state, new UniverseEdge
            {
                Source = sourceSlug,
                Target = targetSlug,
                RelationType = edge.RelationType,
                Weight = edge.Weight,
                Sentiment = edge.Sentiment,
                Description = edge.Description ?? "",
                InvalidatedAt = edge.InvalidatedAt,
            });
        }
    }

    /// <summary>
    /// Node every entity the bespoke builders above didn't cover, one node per entity (see
    /// <see cref="AddEntityNodes"/>), and map every entity to its node for the Edges pass:
    /// cyberware, ammunition, materials, pharmaceuticals, transport, synthetics,
    /// automatons, subsidiaries, consumer goods, genemods, apparel, psionics,
    /// documents, etc. They get a basic node (name + type + description) so they
    /// are reachable by neighbor-traversal and the type index, ending the
    /// "graph only sees 7 types" gap. Rich types already added above win (the
    /// node already holding the name slug is stamped with its entity, never
    /// replaced), so this never clobbers a character/place node.
    ///
    /// No longer filters out stub-status rows: a stub-status entity of one of these
    /// types (e.g. a Transportation entity like "Kyle's motorcycle") used to be
    /// invisible to the graph forever, even after a full rebuild, because this was
    /// the only builder with a `.Where(e => e.Status != "stub")` filter — the
    /// bespoke builders above have no such filter. Real Status is now threaded onto
    /// the node so stub vs. canon is represented honestly instead of every node
    /// silently defaulting to UniverseNode's "canon" default.
    /// </summary>
    private void BuildRemainingEntities(GraphState state)
    {
        if (sql == null) return;
        using var ctx = sql.CreateDbContext();
        // Explicit filter, belt-and-suspenders alongside the ambient EF query filter, same
        // reasoning as BuildEdgesFromSqlTable below (docs/rfc/0007-universe-interchange.md bug #3).
        var entitiesQuery = ctx.Entities.AsNoTracking();
        if (state.UniverseId != Guid.Empty)
            entitiesQuery = entitiesQuery.Where(e => e.UniverseId == state.UniverseId);
        var rows = entitiesQuery
            .Select(e => new GraphEntityRow(e.Id, e.Name, e.EntityType, e.Description, e.Status, e.OriginNodeId, e.CreatedAt, e.Slug))
            .ToList();
        AddEntityNodes(state, rows);
    }

    /// <summary>An Entities row as the graph needs it.</summary>
    internal sealed record GraphEntityRow(
        Guid Id, string Name, string EntityType, string? Description, string Status, Guid? OriginNodeId, DateTime CreatedAt,
        string? Slug = null);

    /// <summary>
    /// One node per entity (PRS-T916). The node id stays <c>Slugify(Name)</c> for a name only one entity
    /// has, exactly as before, so every name lookup (ResolveId, GetNode(Slugify(name)), the Writer, the
    /// books) is unchanged. When several entities share a name, the primary one keeps the name slug and
    /// each other gets <c>{nameSlug}~{entityId:N}</c>. The primary is the one a bespoke builder already
    /// modeled (same type first), else a live entity over a retired one, canon over stub, universe-wide
    /// over book-scoped, then the oldest. Previously the rest were skipped, so same-named entities merged
    /// into one node (SpaceGod: 4,823 entities, 3,549 nodes) and a pruned entity's archived twin could
    /// hide a live entity's edges.
    ///
    /// <para>PRS-T925: among live entities, a game text (type <c>prose-text</c>, named after its glossary term or
    /// title) never takes the name slug, and an entity whose own slug IS the name slug wins it over an older
    /// namesake. Before, GridGame's imported glossary concept <c>concept-essence</c> ("Essence", the Herald's
    /// healing mechanic) was older than the Prose-authored canon concept <c>essence</c> ("Essence", the living
    /// light), so node <c>essence</c> was the glossary term and the canon entity was <c>essence~{id}</c>: looking
    /// up <c>essence</c> showed the glossary definition. A glossary term and a canon concept of one name now
    /// coexist, each on its own node, and the slug a caller asks for is the entity it gets.</para>
    /// </summary>
    private void AddEntityNodes(GraphState state, IEnumerable<GraphEntityRow> rows)
    {
        static bool Retired(GraphEntityRow e) => e.Status is "archived" or "retired";
        foreach (var group in rows.Where(e => !string.IsNullOrWhiteSpace(e.Name))
                     .GroupBy(e => Slugify(e.Name))
                     .Where(g => g.Key.Length > 0)
                     .OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var nameSlug = group.Key;
            var ordered = group
                .OrderBy(e => Retired(e) ? 1 : 0)
                .ThenBy(e => e.Status == "stub" ? 1 : 0)
                .ThenBy(e => e.EntityType == ProseTextService.EntityType ? 1 : 0)
                .ThenBy(e => string.Equals(e.Slug, nameSlug, StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(e => e.OriginNodeId == null ? 0 : 1)
                .ThenBy(e => e.CreatedAt)
                .ThenBy(e => e.Id)
                .ToList();

            List<GraphEntityRow> rest;
            if (state.Nodes.TryGetValue(nameSlug, out var existing))
            {
                // A bespoke builder (or a free-text placeholder) already holds the name slug: it IS the
                // entity of that name, or the best match of several. Stamp the entity on it and give
                // every other same-named entity its own node.
                var claimed = ordered.FirstOrDefault(e => string.Equals(e.EntityType, existing.NodeType, StringComparison.OrdinalIgnoreCase))
                              ?? ordered[0];
                if (existing.EntityId == null)
                    // A placeholder from a list field holds no type of its own: the record it turns out to be decides.
                    AddNodeQuiet(state, existing with
                    {
                        EntityId = claimed.Id,
                        NodeType = existing.NodeType == EntityTypes.Unknown && !string.IsNullOrWhiteSpace(claimed.EntityType)
                            ? claimed.EntityType : existing.NodeType,
                    });
                else
                    state.EntityNodes.TryAdd(claimed.Id, nameSlug);
                rest = ordered.Where(e => e.Id != claimed.Id).ToList();
            }
            else
            {
                AddNode(state, EntityNode(ordered[0], nameSlug));
                rest = ordered.Skip(1).ToList();
            }

            foreach (var e in rest)
                AddNode(state, EntityNode(e, $"{nameSlug}~{e.Id:N}"));
        }
    }

    private static UniverseNode EntityNode(GraphEntityRow e, string id)
    {
        var props = new Dictionary<string, string>();
        if (!string.IsNullOrWhiteSpace(e.Description)) props["description"] = e.Description!;
        return new UniverseNode
        {
            Id = id,
            EntityId = e.Id,
            Name = e.Name,
            NodeType = string.IsNullOrWhiteSpace(e.EntityType) ? EntityTypes.Unknown : e.EntityType,
            Properties = props,
            Status = string.IsNullOrWhiteSpace(e.Status) ? "canon" : e.Status,
        };
    }

    /// <summary>Replace a node in place (the same id) without re-firing NodeAdded.</summary>
    private static void AddNodeQuiet(GraphState state, UniverseNode node)
    {
        state.Nodes[node.Id] = node;
        if (node.EntityId is Guid entityId) state.EntityNodes[entityId] = node.Id;
    }

    private void BuildCharacters(GraphState state)
    {
        foreach (var c in db.Characters)
        {
            var id = Slugify(c.Name);
            var props = new Dictionary<string, string>();
            if (c.Gender.Length > 0) props["gender"] = c.Gender;
            if (c.Pronouns.Length > 0) props["pronouns"] = c.Pronouns;
            if (c.Description.Length > 0) props["description"] = c.Description;
            if (c.Aliases.Any()) props["aliases"] = string.Join(", ", c.Aliases);
            if (c.Role.Length > 0) props["role"] = c.Role;
            if (c.Age > 0) props["age"] = c.Age.ToString();
            if (c.Status.Length > 0) props["status"] = c.Status;
            if (c.Location.Length > 0) props["location"] = c.Location;
            if (c.NarrativeFunction.Length > 0) props["narrative_function"] = c.NarrativeFunction;
            if (c.NarrationVoice.Length > 0) props["narration_voice"] = c.NarrationVoice;
            if (c.Augmentations.Length > 0) props["augmentations"] = c.Augmentations;
            if (c.Psychology.CoreFears.Any()) props["core_fears"] = string.Join("; ", c.Psychology.CoreFears);
            if (c.Psychology.CoreDesires.Any()) props["core_desires"] = string.Join("; ", c.Psychology.CoreDesires);
            if (c.Psychology.CopingMechanisms.Any()) props["coping_mechanisms"] = string.Join("; ", c.Psychology.CopingMechanisms);
            if (c.Psychology.BlindSpots.Any()) props["blind_spots"] = string.Join("; ", c.Psychology.BlindSpots);
            if (c.Psychology.Secret.Length > 0) props["secret"] = c.Psychology.Secret;
            if (c.StoryHooks.Any()) props["story_hooks"] = string.Join("; ", c.StoryHooks);
            if (c.Affiliation.Length > 0) props["affiliation"] = c.Affiliation;
            if (c.SpeechPatterns.Vocabulary.Length > 0) props["vocabulary"] = c.SpeechPatterns.Vocabulary;
            if (c.SpeechPatterns.Cadence.Length > 0) props["cadence"] = c.SpeechPatterns.Cadence;
            if (c.SpeechPatterns.ExampleLines.Any()) props["example_dialogue"] = string.Join(" | ", c.SpeechPatterns.ExampleLines);

            AddNode(state, new UniverseNode { Id = id, Name = c.Name, NodeType = EntityTypes.Character, Properties = props, SourceFile = "characters.json" });

            foreach (var r in c.Relationships)
            {
                var targetId = Slugify(r.Name);
                if (!state.Nodes.ContainsKey(targetId))
                    AddNode(state, new UniverseNode { Id = targetId, Name = r.Name, NodeType = EntityTypes.Unknown });
                AddEdge(state, new UniverseEdge
                {
                    Source = id, Target = targetId,
                    RelationType = r.Type, Description = r.Description,
                    Sentiment = InferSentiment(r.Type, r.Description),
                });
            }

            if (c.Affiliation.Length > 0)
            {
                var affId = Slugify(c.Affiliation);
                AddEdge(state, new UniverseEdge { Source = id, Target = affId, RelationType = "member_of",
                    Description = $"{c.Name} is affiliated with {c.Affiliation}" });
            }

            // Home turf (operating territory) is where a person is found: linked when it names a place on record.
            if (c.Territory.HomeTurf is { Length: > 0 } turf && Slugify(ExtractPlaceName(turf)) is var turfId
                && turfId != id && state.Nodes.TryGetValue(turfId, out var turfNode) && turfNode.NodeType == EntityTypes.Place)
                AddEdge(state, new UniverseEdge { Source = id, Target = turfId, RelationType = "frequents",
                    Description = $"home turf: {turf}" });
            // The archetypes a person scores high on are the behavior patterns they show (0.6 and over).
            foreach (var (arch, score) in c.Archetypes)
                if (score >= 0.6 && Slugify(arch) is var archId && state.Nodes.TryGetValue(archId, out var archNode)
                    && archNode.NodeType == "archetype")
                    AddEdge(state, new UniverseEdge { Source = id, Target = archId, RelationType = "associated_with",
                        Description = $"shows the {arch} archetype ({score:0.##})" });

            if (c.Location.Length > 0)
            {
                // c.Location comes from EntityStateEvents (AspectKey="location"); a 2026-migration
                // ("migration:static-vs-dynamic-split") wrote full narrative "home turf"
                // descriptions into this field for most characters rather than a clean place
                // name ("Shallowgrave — sleeps in a shared squat off Burnside Pocket, runs
                // routes through the market corridors, near Ashland and Division") — confirmed
                // 2026-08-09: 1137 of 1209 live rows (94%) are over 40 chars. Promoting the raw
                // string verbatim created one throwaway, effectively-orphaned graph "Place" node
                // per character (largely responsible for the 68% weakly-connected-node rate
                // graph-health found). Extract just the leading place-name-like segment for the
                // node identity; keep the full text as the edge's description so the narrative
                // detail isn't lost, just not misused as a node name.
                var placeName = ExtractPlaceName(c.Location);
                var locId = Slugify(placeName);
                if (!state.Nodes.ContainsKey(locId))
                    AddNode(state, new UniverseNode { Id = locId, Name = placeName, NodeType = EntityTypes.Place });
                // A character's Location is their home turf (PRS-T1688: people get homes).
                AddEdge(state, new UniverseEdge { Source = id, Target = locId, RelationType = "lives_at",
                    Description = placeName == c.Location ? "" : c.Location });
            }
        }
    }

    /// <summary>
    /// A location string that reads as narrative ("Placename — does X, near Y and Z") rather
    /// than a clean place name gets truncated to its leading segment (split on the first em/en
    /// dash or hyphen-surrounded-by-spaces) so it doesn't become the literal name of a graph
    /// node. Short, already-clean location strings pass through unchanged.
    /// </summary>
    internal static string ExtractPlaceName(string location, int cleanThreshold = 30)
    {
        if (location.Length <= cleanThreshold) return location;

        var cutIdx = location.IndexOfAny(['—', '–', '(', ';']);
        if (cutIdx < 0)
        {
            var dashIdx = location.IndexOf(" - ", StringComparison.Ordinal);
            if (dashIdx > 0) cutIdx = dashIdx;
        }
        if (cutIdx < 0)
        {
            var commaIdx = location.IndexOf(',');
            if (commaIdx > 0) cutIdx = commaIdx;
        }

        var leading = (cutIdx > 0 ? location[..cutIdx] : location).Trim();
        if (leading.Length == 0) leading = location;
        return leading.Length > cleanThreshold ? leading[..cleanThreshold].TrimEnd() : leading;
    }

    private void BuildDistricts(GraphState state)
    {
        foreach (var d in db.Districts)
        {
            var id = Slugify(d.Name);
            var props = new Dictionary<string, string>();
            if (d.Description.Length > 0) props["description"] = d.Description;
            if (d.Aliases.Any()) props["aliases"] = string.Join(", ", d.Aliases);
            if (d.Demographics.Length > 0) props["demographics"] = d.Demographics;
            if (d.Economy.Length > 0) props["economy"] = d.Economy;
            if (d.PowerStructure.Length > 0) props["power_structure"] = d.PowerStructure;
            if (d.Dangers.Any()) props["dangers"] = string.Join("; ", d.Dangers);
            if (d.Opportunities.Any()) props["opportunities"] = string.Join("; ", d.Opportunities);
            if (d.StoryHooks.Any()) props["story_hooks"] = string.Join("; ", d.StoryHooks);
            if (d.Atmosphere.Sights.Any()) props["sights"] = string.Join("; ", d.Atmosphere.Sights);
            if (d.Atmosphere.Sounds.Any()) props["sounds"] = string.Join("; ", d.Atmosphere.Sounds);
            if (d.Atmosphere.Smells.Any()) props["smells"] = string.Join("; ", d.Atmosphere.Smells);
            if (d.Atmosphere.Feel.Length > 0) props["feel"] = d.Atmosphere.Feel;

            AddNode(state, new UniverseNode { Id = id, Name = d.Name, NodeType = EntityTypes.Place, Properties = props, SourceFile = "districts.json" });

            foreach (var adj in d.Connections.AdjacentTo)
            {
                var parenIdx = adj.IndexOf('(');
                var adjName = parenIdx > 0 ? adj[..parenIdx].Trim() : adj.Trim();
                var adjDesc = parenIdx > 0 ? adj[(parenIdx + 1)..].TrimEnd(')').Trim() : "";
                var adjId = Slugify(adjName);

                if (!state.Nodes.ContainsKey(adjId))
                    AddNode(state, new UniverseNode { Id = adjId, Name = adjName, NodeType = EntityTypes.Place });
                AddEdge(state, new UniverseEdge { Source = id, Target = adjId, RelationType = "adjacent_to", Description = adjDesc });
            }

            foreach (var loc in d.NotableLocations)
            {
                // Same malformation as the Character.Location field fixed above: loc.Name is
                // meant to hold just the location's own name (it already has its own separate
                // Description field), but some rows carry a full narrative sentence instead.
                var locName = ExtractPlaceName(loc.Name);
                var locId = Slugify(locName);
                var locProps = new Dictionary<string, string>();
                if (loc.Description.Length > 0) locProps["description"] = loc.Description;
                AddNode(state, new UniverseNode { Id = locId, Name = locName, NodeType = EntityTypes.Place, Properties = locProps });
                AddEdge(state, new UniverseEdge { Source = locId, Target = id, RelationType = "located_in", Description = $"{loc.Name} is inside {d.Name}" });
            }

            foreach (var exit in d.Connections.Exits)
            {
                if (string.IsNullOrWhiteSpace(exit.Destination)) continue;
                var destId = Slugify(exit.Destination);
                if (!state.Nodes.ContainsKey(destId))
                    AddNode(state, new UniverseNode { Id = destId, Name = exit.Destination, NodeType = EntityTypes.Place });
                var exitDesc = string.IsNullOrWhiteSpace(exit.Description)
                    ? $"{exit.Direction} exit from {d.Name} to {exit.Destination} ({exit.Type})"
                    : exit.Description;
                AddEdge(state, new UniverseEdge { Source = id, Target = destId, RelationType = "connected_via_exit",
                    Description = exitDesc, Weight = exit.Restricted ? 0.5 : 1.0 });
            }

            foreach (var related in d.RelatedEntities)
            {
                if (string.IsNullOrWhiteSpace(related)) continue;
                var relName = ExtractPlaceName(related, 80);  // product names run long; 30 cut them in half
                var relId = Slugify(relName);
                if (!state.Nodes.ContainsKey(relId))
                    AddNode(state, new UniverseNode { Id = relId, Name = relName, NodeType = EntityTypes.Unknown });
                AddEdge(state, new UniverseEdge { Source = id, Target = relId, RelationType = "related_to", Weight = 0.5,
                    Description = relName == related ? "" : related });
            }
        }
    }

    private void BuildFactions(GraphState state)
    {
        foreach (var f in db.Factions)
        {
            var id = Slugify(f.Name);
            var props = new Dictionary<string, string>();
            if (f.Description.Length > 0) props["description"] = f.Description;
            if (f.Aliases.Any()) props["aliases"] = string.Join(", ", f.Aliases);
            if (f.Motto.Length > 0) props["motto"] = f.Motto;
            if (f.Ideology.Length > 0) props["ideology"] = f.Ideology;
            if (f.Leadership.Length > 0) props["leadership"] = f.Leadership;
            if (f.Methods.Any()) props["methods"] = string.Join("; ", f.Methods);
            if (f.Resources.Any()) props["resources"] = string.Join("; ", f.Resources);
            if (f.Goals.Any()) props["goals"] = string.Join("; ", f.Goals);
            if (f.NarrativeFunction.Length > 0) props["narrative_function"] = f.NarrativeFunction;
            if (f.StoryHooks.Any()) props["story_hooks"] = string.Join("; ", f.StoryHooks);

            AddNode(state, new UniverseNode { Id = id, Name = f.Name, NodeType = EntityTypes.Faction, Properties = props, SourceFile = "factions.json" });

            foreach (var r in f.Relationships)
            {
                var targetId = Slugify(r.Name);
                if (!state.Nodes.ContainsKey(targetId))
                    AddNode(state, new UniverseNode { Id = targetId, Name = r.Name, NodeType = EntityTypes.Unknown });
                AddEdge(state, new UniverseEdge
                {
                    Source = id, Target = targetId,
                    RelationType = r.Type, Description = r.Description,
                    Sentiment = InferSentiment(r.Type, r.Description),
                });
            }

            if (f.Territory.Length > 0)
            {
                // Same malformation as Character.Location: some Territory values are a full
                // narrative description (confirmed live in SCRY, e.g. "The Quarantine Wall
                // perimeter around the Sinter zone; Descent Corps operations within the zone")
                // rather than a clean place name.
                var terrName = ExtractPlaceName(f.Territory);
                var terrId = Slugify(terrName);
                if (!state.Nodes.ContainsKey(terrId))
                    AddNode(state, new UniverseNode { Id = terrId, Name = terrName, NodeType = EntityTypes.Place });
                AddEdge(state, new UniverseEdge { Source = id, Target = terrId, RelationType = "operates_in",
                    Description = terrName == f.Territory ? "" : f.Territory });
            }
        }
    }

    private void BuildCorponations(GraphState state)
    {
        foreach (var c in db.Corponations)
        {
            var id = Slugify(c.Name);
            var props = new Dictionary<string, string>();
            if (c.FullLegalName.Length > 0) props["full_legal_name"] = c.FullLegalName;
            if (c.CommonNames.Any()) props["aliases"] = string.Join(", ", c.CommonNames);
            if (c.StockDesignation.Length > 0) props["stock_designation"] = c.StockDesignation;
            if (c.Sector.Length > 0) props["sector"] = c.Sector;
            if (c.Valuation.Length > 0) props["valuation"] = c.Valuation;
            if (c.Employees.Length > 0) props["employees"] = c.Employees;
            if (c.FoundingStory.Length > 0) props["founding_story"] = c.FoundingStory;
            if (c.SecurityForce.Length > 0) props["security_force"] = c.SecurityForce;
            if (c.KeyDetail.Length > 0) props["key_detail"] = c.KeyDetail;
            if (c.RelationshipToBig20.Length > 0) props["relationship_to_big_20"] = c.RelationshipToBig20;

            AddNode(state, new UniverseNode { Id = id, Name = c.Name, NodeType = EntityTypes.Organization, Properties = props, SourceFile = "corponations.json" });

            if (c.SovereignTerritory.Length > 0)
            {
                // Same malformation as Character.Location/Faction.Territory/Weapon.Manufacturer:
                // 79 of 81 live SovereignTerritory values are a full narrative description
                // ("The Drift Yards - a sovereign archipelago of 34 semi-permanent floating
                // platforms..."), not a clean place name.
                var terrName = ExtractPlaceName(c.SovereignTerritory);
                var terrId = Slugify(terrName);
                if (!state.Nodes.ContainsKey(terrId))
                    AddNode(state, new UniverseNode { Id = terrId, Name = terrName, NodeType = EntityTypes.Place });
                AddEdge(state, new UniverseEdge { Source = id, Target = terrId, RelationType = "controls_territory",
                    Description = terrName == c.SovereignTerritory ? "" : c.SovereignTerritory });
            }
        }
    }

    private void BuildWeaponry(GraphState state)
    {
        foreach (var w in db.Weaponry)
        {
            var id = Slugify(w.Name);
            var props = new Dictionary<string, string>();
            if (w.Description.Length > 0) props["description"] = w.Description;
            if (w.Aliases.Any()) props["aliases"] = string.Join(", ", w.Aliases);
            if (w.Category.Length > 0) props["category"] = w.Category;
            if (w.Manufacturer.Length > 0) props["manufacturer"] = w.Manufacturer;
            if (w.TierAvailability.Length > 0) props["tier_availability"] = w.TierAvailability;
            if (w.Legality.Length > 0) props["legality"] = w.Legality;
            if (w.Specifications.Length > 0) props["specifications"] = w.Specifications;
            if (w.TacticalUse.Length > 0) props["tactical_use"] = w.TacticalUse;
            if (w.CulturalContext.Length > 0) props["cultural_context"] = w.CulturalContext;
            if (w.StoryHooks.Any()) props["story_hooks"] = string.Join("; ", w.StoryHooks);

            AddNode(state, new UniverseNode { Id = id, Name = w.Name, NodeType = EntityTypes.Weapon, Properties = props, SourceFile = "weaponry.json" });

            // Link to manufacturer
            if (w.Manufacturer.Length > 0)
            {
                // Same malformation as Character.Location/Faction.Territory: some Manufacturer
                // values are a full narrative note (confirmed live in SCRY, e.g. "House Vulcanus
                // (primary); licensed variants from Houses Corvus and Noctua"), not a clean org name.
                var mfgName = ExtractPlaceName(w.Manufacturer);
                var mfgId = Slugify(mfgName);
                if (!state.Nodes.ContainsKey(mfgId))
                    AddNode(state, new UniverseNode { Id = mfgId, Name = mfgName, NodeType = EntityTypes.Organization });
                AddEdge(state, new UniverseEdge { Source = id, Target = mfgId, RelationType = "manufactured_by",
                    Description = mfgName == w.Manufacturer ? "" : w.Manufacturer });
            }

            // Link to known users
            foreach (var user in w.KnownUsers)
            {
                var userId = Slugify(user);
                if (!state.Nodes.ContainsKey(userId))
                    AddNode(state, new UniverseNode { Id = userId, Name = user, NodeType = EntityTypes.Unknown });
                AddEdge(state, new UniverseEdge { Source = userId, Target = id, RelationType = "wields" });
            }

            // Link to base technologies
            foreach (var tech in w.BaseTechnologies)
            {
                var techId = Slugify(tech);
                if (!state.Nodes.ContainsKey(techId))
                    AddNode(state, new UniverseNode { Id = techId, Name = tech, NodeType = EntityTypes.Technology });
                AddEdge(state, new UniverseEdge { Source = id, Target = techId, RelationType = "built_on" });
            }
        }
    }

    private void BuildEquipment(GraphState state)
    {
        foreach (var e in db.Equipment)
        {
            var id = Slugify(e.Name);
            var props = new Dictionary<string, string>();
            if (e.Description.Length > 0) props["description"] = e.Description;
            if (e.Aliases.Any()) props["aliases"] = string.Join(", ", e.Aliases);
            if (e.Category.Length > 0) props["category"] = e.Category;
            if (e.Manufacturer.Length > 0) props["manufacturer"] = e.Manufacturer;
            if (e.TierAvailability.Length > 0) props["tier_availability"] = e.TierAvailability;
            if (e.Legality.Length > 0) props["legality"] = e.Legality;
            if (e.TacticalUse.Length > 0) props["tactical_use"] = e.TacticalUse;
            if (e.CulturalContext.Length > 0) props["cultural_context"] = e.CulturalContext;
            if (e.Specifications.Any()) props["specifications"] = string.Join("; ", e.Specifications.Select(kv => $"{kv.Key}: {kv.Value}"));
            if (e.StoryHooks.Any()) props["story_hooks"] = string.Join("; ", e.StoryHooks);

            AddNode(state, new UniverseNode { Id = id, Name = e.Name, NodeType = EntityTypes.Equipment, Properties = props, SourceFile = "equipment.json" });

            if (e.Manufacturer.Length > 0)
            {
                // Same malformation as Weapon.Manufacturer (already fixed): some values are a
                // narrative note ("Multiple specialty manufacturers; custom builds common among
                // experienced operators", "The Liturgy (alien origin; distributed, not
                // manufactured)"), not a clean org name.
                var mfgName = ExtractPlaceName(e.Manufacturer);
                var mfgId = Slugify(mfgName);
                if (!state.Nodes.ContainsKey(mfgId))
                    AddNode(state, new UniverseNode { Id = mfgId, Name = mfgName, NodeType = EntityTypes.Organization });
                AddEdge(state, new UniverseEdge { Source = id, Target = mfgId, RelationType = "manufactured_by",
                    Description = mfgName == e.Manufacturer ? "" : e.Manufacturer });
            }

            foreach (var user in e.KnownUsers)
            {
                var userId = Slugify(user);
                if (!state.Nodes.ContainsKey(userId))
                    AddNode(state, new UniverseNode { Id = userId, Name = user, NodeType = EntityTypes.Unknown });
                AddEdge(state, new UniverseEdge { Source = userId, Target = id, RelationType = "uses" });
            }

            foreach (var tech in e.BaseTechnologies)
            {
                var techId = Slugify(tech);
                if (!state.Nodes.ContainsKey(techId))
                    AddNode(state, new UniverseNode { Id = techId, Name = tech, NodeType = EntityTypes.Technology });
                AddEdge(state, new UniverseEdge { Source = id, Target = techId, RelationType = "built_on" });
            }
        }
    }

    private void BuildTechnology(GraphState state)
    {
        foreach (var t in db.Technology)
        {
            var id = Slugify(t.Name);
            var props = new Dictionary<string, string>();
            if (t.Description.Length > 0) props["description"] = t.Description;
            if (t.Aliases.Any()) props["aliases"] = string.Join(", ", t.Aliases);
            if (t.Subcategory.Length > 0) props["subcategory"] = t.Subcategory;
            if (t.TierAvailability.Length > 0) props["tier_availability"] = t.TierAvailability;
            if (t.SocialImpact.Length > 0) props["social_impact"] = t.SocialImpact;
            if (t.StoryHooks.Any()) props["story_hooks"] = string.Join("; ", t.StoryHooks);

            AddNode(state, new UniverseNode { Id = id, Name = t.Name, NodeType = EntityTypes.Technology, Properties = props, SourceFile = "technology.json" });

            foreach (var dev in t.Developers)
            {
                var devId = Slugify(dev);
                if (!state.Nodes.ContainsKey(devId))
                    AddNode(state, new UniverseNode { Id = devId, Name = dev, NodeType = EntityTypes.Organization });
                AddEdge(state, new UniverseEdge { Source = id, Target = devId, RelationType = "developed_by" });
            }

            foreach (var baseTech in t.BaseTechnologies)
            {
                var baseId = Slugify(baseTech);
                if (!state.Nodes.ContainsKey(baseId))
                    AddNode(state, new UniverseNode { Id = baseId, Name = baseTech, NodeType = EntityTypes.Technology });
                AddEdge(state, new UniverseEdge { Source = id, Target = baseId, RelationType = "depends_on" });
            }

            foreach (var enabled in t.Enables)
            {
                var enabledId = Slugify(enabled);
                if (!state.Nodes.ContainsKey(enabledId))
                    AddNode(state, new UniverseNode { Id = enabledId, Name = enabled, NodeType = EntityTypes.Technology });
                AddEdge(state, new UniverseEdge { Source = id, Target = enabledId, RelationType = "enables" });
            }
        }
    }

    /// <summary>
    /// Cross-reference district.frequented_by with character nodes.
    /// Run after all entity types are loaded so character nodes exist.
    /// </summary>
    private void LinkDistrictFrequentedBy(GraphState state)
    {
        foreach (var d in db.Districts)
        {
            var districtId = Slugify(d.Name);
            foreach (var name in d.FrequentedBy)
            {
                var charId = Slugify(name);
                if (state.Nodes.ContainsKey(charId))
                    AddEdge(state, new UniverseEdge { Source = charId, Target = districtId, RelationType = "frequents" });
            }
        }
    }

    private static string InferSentiment(string relType, string desc)
    {
        var combined = (relType + " " + desc).ToLowerInvariant();
        if (combined.Contains("rival") || combined.Contains("enemy") || combined.Contains("nemesis") || combined.Contains("fear") || combined.Contains("terrif"))
            return "negative";
        if (combined.Contains("friend") || combined.Contains("love") || combined.Contains("respect") || combined.Contains("trust") || combined.Contains("loyalty"))
            return "positive";
        if (combined.Contains("employer") || combined.Contains("client") || combined.Contains("professional"))
            return "neutral";
        return "mixed";
    }

    private void InferCorpRelationships(GraphState state)
    {
        foreach (var character in GetNodesByType("character"))
        {
            if (character.Properties.TryGetValue("affiliation", out var aff) && !string.IsNullOrEmpty(aff))
            {
                var affId = Slugify(aff);
                if (state.Nodes.ContainsKey(affId) && !GetRelationshipsBetween(state, character.Id, affId).Any())
                {
                    AddEdge(state, new UniverseEdge
                    {
                        Source = character.Id,
                        Target = affId,
                        RelationType = "member_of",
                    });
                }
            }
        }
    }

    // ── Helpers ──────────────────────────────────────────────

    /// <summary>Canonical slugifier for the whole engine: fold diacritics to
    /// ASCII (Möller → moller, Cissé → cisse), lowercase, collapse everything
    /// else to "-". Hyphen style unified 2026-07-06 (was underscore, which
    /// dropped non-ASCII letters and mangled diaspora names — Cissé → ciss_).
    /// Slugs are LOOSE keys: `prose --repair-slugs` regenerates them all and
    /// preserves old ones as alt_slug; the UUIDv7 id is the real key.</summary>
    public static string Slugify(string name) =>
        Regex.Replace(FoldToAscii(name ?? "").ToLowerInvariant().Trim(), @"[^a-z0-9]+", "-").Trim('-');

    /// <summary>Strip combining marks via FormD decomposition (é→e, ö→o) plus
    /// the handful of Latin letters that don't decompose.</summary>
    public static string FoldToAscii(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        foreach (var ch in text.Normalize(System.Text.NormalizationForm.FormD))
        {
            if (System.Globalization.CharUnicodeInfo.GetUnicodeCategory(ch)
                == System.Globalization.UnicodeCategory.NonSpacingMark) continue;
            sb.Append(ch switch
            {
                'ß' => "ss", 'Æ' or 'æ' => "ae", 'Ø' or 'ø' => "o", 'Œ' or 'œ' => "oe",
                'Đ' or 'đ' or 'Ð' or 'ð' => "d", 'Ł' or 'ł' => "l", 'Þ' or 'þ' => "th",
                'İ' or 'ı' => "i",
                _ => ch.ToString(),
            });
        }
        return sb.ToString();
    }
}
