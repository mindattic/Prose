using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;
using Prose.Core.Data;
using Prose.Core.Data.Entities;
using Prose.Core.Services;

namespace Prose.Cli;

/// <summary>
/// prose --universe &lt;slug&gt; --normalize-edges --map &lt;map.json&gt; [--apply] [--register-aliases]
///
/// Puts every live Edge row of a universe on the standard relation vocabulary (PRS-T1688 step 2): 514 wordings
/// had grown for a few dozen relationships, and the RelationTypeAliases registry only ever applied to new writes.
///
/// The map file: <c>{"canonical": {"manufactured_by": "manufactures", ...}, "map": {"&lt;wording&gt;": "&lt;name&gt;"}}</c>.
/// "canonical" lists each standard type with its inverse (a symmetric type names itself). A wording maps to a
/// standard type, or to an inverse name, in which case the edge is turned around (Source/Target swapped) so each
/// relationship is stored in one direction only.
///
/// Per edge: RelationType becomes the standard type; a hand-written wording ("Haul-master / foster father") is
/// kept as context in Description, so nothing is lost. Then edges that now say the same thing (same Source, Target
/// and type) collapse onto the oldest: the others are soft-deleted via InvalidatedAt (never a hard delete, same as
/// --merge-edge) and their descriptions join the kept one.
///
/// Dry run by default: prints the before/after counts and changes nothing. --apply does it all in ONE transaction,
/// re-counts the live edges inside it, and rolls back whole unless the counts match the plan exactly; then rebuilds
/// the Hub's resident graph. --register-aliases also records each same-direction wording in RelationTypeAliases so
/// future writes converge; an inverse wording is registered against the inverse name, which readers turn around.
/// Deterministic; no LLM.
/// </summary>
public static class NormalizeEdgesCli
{
    public static async Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        var universeSlug = Flag(args, "--universe");
        var mapPath = Flag(args, "--map");
        var apply = args.Contains("--apply");
        var registerAliases = args.Contains("--register-aliases");
        if (string.IsNullOrWhiteSpace(universeSlug) || string.IsNullOrWhiteSpace(mapPath) || !File.Exists(mapPath))
        {
            Console.Error.WriteLine("Usage: prose --universe <slug> --normalize-edges --map <map.json> [--apply] [--register-aliases]");
            return 2;
        }
        var universeId = await services.GetRequiredService<CanonDocumentService>().ResolveUniverseIdAsync(universeSlug);
        if (universeId == null)
        {
            Console.Error.WriteLine($"[normalize-edges] Unknown universe '{universeSlug}'.");
            return 2;
        }

        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(mapPath));
        var canonical = doc.RootElement.GetProperty("canonical").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
        var inverseOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (type, inverse) in canonical)
            if (inverse != type && !canonical.ContainsKey(inverse)) inverseOf[inverse] = type;
        var map = doc.RootElement.GetProperty("map").EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);

        var dbFactory = services.GetRequiredService<IDbContextFactory<ProseDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        // IgnoreQueryFilters: the universe is filtered explicitly, as in --scan-edge-duplicates.
        var edges = await db.Edges.IgnoreQueryFilters()
            .Where(e => e.UniverseId == universeId.Value && e.InvalidatedAt == null)
            .OrderBy(e => e.Id)
            .ToListAsync();

        // --list <type>: read only. Every live stored link of that type with both ends' names and types and its wording,
        // so a single wrong row can be judged on what it says and named by id in the map's "fixes".
        var listType = Flag(args, "--list");
        if (!string.IsNullOrWhiteSpace(listType))
        {
            var rows = edges.Where(e => e.RelationType == listType).ToList();
            var ends = rows.SelectMany(e => new[] { e.SourceId, e.TargetId }).Distinct().ToList();
            var names = await db.Entities.IgnoreQueryFilters().Where(x => ends.Contains(x.Id))
                .Select(x => new { x.Id, x.Name, x.EntityType }).ToDictionaryAsync(x => x.Id);
            string End(Guid id) => names.TryGetValue(id, out var n) ? $"{n.Name} [{n.EntityType}] {id}" : $"? {id}";
            foreach (var e in rows)
                Console.WriteLine($"{e.Id}\t{End(e.SourceId)}\t{End(e.TargetId)}\t{(e.Description ?? "").ReplaceLineEndings(" ")}");
            return 0;
        }

        var before = edges.GroupBy(e => e.RelationType).ToDictionary(g => g.Key, g => g.Count());
        var unmapped = new Dictionary<string, int>();
        int relabeled = 0, turned = 0, contextKept = 0;
        foreach (var e in edges)
        {
            var wording = e.RelationType;
            var key = wording.Trim();
            string? target = canonical.ContainsKey(key) || inverseOf.ContainsKey(key) ? key
                : map.TryGetValue(wording, out var m) ? m
                : map.TryGetValue(key, out var m2) ? m2 : null;
            if (target == null || (!canonical.ContainsKey(target) && !inverseOf.ContainsKey(target)))
            {
                unmapped[wording] = unmapped.GetValueOrDefault(wording) + 1;
                continue;
            }
            if (inverseOf.TryGetValue(target, out var standard))
            {
                (e.SourceId, e.TargetId) = (e.TargetId, e.SourceId);
                target = standard;
                turned++;
            }
            if (IsHandWritten(wording) && (e.Description == null || !e.Description.Contains(wording, StringComparison.OrdinalIgnoreCase)))
            {
                e.Description = string.IsNullOrWhiteSpace(e.Description) ? wording : $"{wording}: {e.Description}";
                contextKept++;
            }
            if (e.RelationType != target) { e.RelationType = target; relabeled++; }
        }
        // A product-to-company link stored from the company's side ("Arcturus Defense Solutions manufactured_by
        // its rifle") is the same fact backwards: turn it around (PRS-T1688 contradiction rules).
        var companyTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "organization", "corponation", "subsidiary", "faction" };
        var endIds = edges.SelectMany(e => new[] { e.SourceId, e.TargetId }).Distinct().ToList();
        var typeOf = await db.Entities.IgnoreQueryFilters().Where(x => endIds.Contains(x.Id))
            .Select(x => new { x.Id, x.EntityType }).ToDictionaryAsync(x => x.Id, x => x.EntityType);
        int reoriented = 0;
        foreach (var e in edges.Where(e => e.RelationType is "manufactured_by" or "distributed_by" or "published_by"))
        {
            if (companyTypes.Contains(typeOf.GetValueOrDefault(e.SourceId) ?? "")
                && typeOf.GetValueOrDefault(e.TargetId) is { } t && !companyTypes.Contains(t))
            {
                (e.SourceId, e.TargetId) = (e.TargetId, e.SourceId);
                reoriented++;
            }
        }
        Console.WriteLine($"  company-side product links turned around: {reoriented}");

        // Single-row corrections the author's map names by id: a new source/target/type, or retire (soft delete).
        int fixedRows = 0, retired = 0;
        if (doc.RootElement.TryGetProperty("fixes", out var fixes))
            foreach (var f in fixes.EnumerateArray())
            {
                var id = f.GetProperty("id").GetInt64();
                var e = edges.FirstOrDefault(x => x.Id == id);
                if (e == null) continue;  // already retired by an earlier run
                bool changed;
                if (f.TryGetProperty("retire", out var r) && r.GetBoolean()) { e.InvalidatedAt = DateTime.UtcNow; retired++; changed = true; }
                else
                {
                    var (s0, t0, y0) = (e.SourceId, e.TargetId, e.RelationType);
                    if (f.TryGetProperty("source", out var src)) e.SourceId = src.GetGuid();
                    if (f.TryGetProperty("target", out var tgt)) e.TargetId = tgt.GetGuid();
                    if (f.TryGetProperty("type", out var ty)) e.RelationType = ty.GetString()!;
                    changed = (s0, t0, y0) != (e.SourceId, e.TargetId, e.RelationType);
                    if (changed) fixedRows++;
                }
                if (changed && f.TryGetProperty("note", out var note) && note.GetString() is { Length: > 0 } why)
                    e.Description = string.IsNullOrWhiteSpace(e.Description) ? why : $"{e.Description} | {why}";
            }
        Console.WriteLine($"  single-row fixes: {fixedRows} changed, {retired} retired");

        // New links the map states outright ("adds"): facts a record says in prose ("Commissioned by Axiom
        // Corporation") that no field carried. Standard types only; both ends must be live records of this
        // universe; a link already stored (same ends and type) is skipped, so a rerun adds nothing.
        int addedLinks = 0;
        if (doc.RootElement.TryGetProperty("adds", out var adds))
        {
            var wanted = adds.EnumerateArray().Select(a => (src: a.GetProperty("source").GetGuid(), tgt: a.GetProperty("target").GetGuid(),
                type: a.GetProperty("type").GetString()!, note: a.TryGetProperty("note", out var n) ? n.GetString() : null)).ToList();
            var ends = wanted.SelectMany(w => new[] { w.src, w.tgt }).Distinct().ToList();
            var liveEnds = (await db.Entities.IgnoreQueryFilters().Where(x => ends.Contains(x.Id) && x.UniverseId == universeId.Value)
                .Select(x => x.Id).ToListAsync()).ToHashSet();
            var bad = wanted.Where(w => !canonical.ContainsKey(w.type) || !liveEnds.Contains(w.src) || !liveEnds.Contains(w.tgt) || w.src == w.tgt).ToList();
            if (bad.Count > 0)
            {
                foreach (var w in bad) Console.Error.WriteLine($"[normalize-edges] add refused: {w.src} {w.type} {w.tgt} (non-standard type, missing record, or a self-link)");
                return 1;
            }
            foreach (var w in wanted)
            {
                if (edges.Any(e => e.InvalidatedAt == null && e.SourceId == w.src && e.TargetId == w.tgt && e.RelationType == w.type)) continue;
                var e = new Edge
                {
                    UniverseId = universeId.Value, SourceId = w.src, TargetId = w.tgt, RelationType = w.type,
                    Description = w.note, Source = "canon",
                };
                db.Edges.Add(e);
                edges.Add(e);
                addedLinks++;
            }
        }
        Console.WriteLine($"  new links: {addedLinks} added");

        if (unmapped.Count > 0)
        {
            Console.Error.WriteLine($"[normalize-edges] {unmapped.Count} wording(s) have no mapping; add them to the map first:");
            foreach (var (w, n) in unmapped.OrderByDescending(x => x.Value)) Console.Error.WriteLine($"  {n,5}  {w}");
            return 1;
        }

        // Collapse edges that now state the same fact onto the oldest (lowest id).
        var collapsed = 0;
        foreach (var g in edges.GroupBy(e => (e.SourceId, e.TargetId, e.RelationType)).Where(g => g.Count() > 1))
        {
            var keep = g.First();
            foreach (var dup in g.Skip(1))
            {
                if (!string.IsNullOrWhiteSpace(dup.Description)
                    && (keep.Description == null || !keep.Description.Contains(dup.Description, StringComparison.OrdinalIgnoreCase)))
                    keep.Description = string.IsNullOrWhiteSpace(keep.Description) ? dup.Description : $"{keep.Description} | {dup.Description}";
                if (keep.ValidFromBeatId == null) keep.ValidFromBeatId = dup.ValidFromBeatId;
                dup.InvalidatedAt = DateTime.UtcNow;
                collapsed++;
            }
        }

        var live = edges.Where(e => e.InvalidatedAt == null).ToList();
        var after = live.GroupBy(e => e.RelationType).ToDictionary(g => g.Key, g => g.Count());
        Console.WriteLine($"Normalize edges: {universeSlug} ({(apply ? "APPLY" : "dry run")})");
        Console.WriteLine($"  live edges {edges.Count} -> {live.Count}; wordings {before.Count} -> {after.Count}");
        Console.WriteLine($"  relabeled {relabeled}, turned around {turned}, wording kept as context {contextKept}, duplicates collapsed {collapsed}");
        foreach (var (t, n) in after.OrderByDescending(x => x.Value)) Console.WriteLine($"  {n,6}  {t}");
        if (!apply) { Console.WriteLine("  (dry run: nothing written; pass --apply)"); return 0; }

        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            if (registerAliases)
            {
                // Keyed by the registry's normal form; an alias the map now sends elsewhere is corrected in place.
                var existing = (await db.Set<RelationTypeAlias>().ToListAsync())
                    .GroupBy(a => a.Alias.Trim().ToLowerInvariant()).ToDictionary(g => g.Key, g => g.First());
                int added = 0, corrected = 0;
                foreach (var (wording, target) in map)
                {
                    var alias = wording.Trim().ToLowerInvariant().Replace(' ', '_');
                    // An inverse target is allowed: readers resolve it and turn the link around (RelationVocabulary.Resolve).
                    if (!(canonical.ContainsKey(target) || inverseOf.ContainsKey(target)) || alias == target
                        || canonical.ContainsKey(alias) || inverseOf.ContainsKey(alias)) continue;
                    if (existing.TryGetValue(alias, out var row))
                    {
                        if (row.CanonicalRelationType == target) continue;
                        row.CanonicalRelationType = target;
                        row.Notes = $"{row.Notes} Corrected by prose --normalize-edges {DateTime.UtcNow:yyyy-MM-dd}.".Trim();
                        corrected++;
                        continue;
                    }
                    var added_ = new RelationTypeAlias
                    {
                        Alias = alias,
                        CanonicalRelationType = target,
                        Notes = "Registered by prose --normalize-edges (PRS-T1688 standard vocabulary).",
                    };
                    db.Set<RelationTypeAlias>().Add(added_);
                    existing[alias] = added_;
                    added++;
                }
                Console.WriteLine($"  aliases: {added} added, {corrected} corrected");
            }
            await db.SaveChangesAsync();
            var recount = await db.Edges.IgnoreQueryFilters()
                .Where(e => e.UniverseId == universeId.Value && e.InvalidatedAt == null)
                .GroupBy(e => e.RelationType).Select(g => new { g.Key, N = g.Count() })
                .ToDictionaryAsync(x => x.Key, x => x.N);
            var mismatch = after.Where(kv => recount.GetValueOrDefault(kv.Key) != kv.Value).Select(kv => kv.Key)
                .Concat(recount.Keys.Where(k => !after.ContainsKey(k))).ToList();
            if (mismatch.Count > 0)
            {
                await tx.RollbackAsync();
                Console.Error.WriteLine($"[normalize-edges] ROLLED BACK: live counts differ from the plan for {string.Join(", ", mismatch.Take(10))}" +
                                        " (another writer changed edges meanwhile?). Nothing was written.");
                return 1;
            }
            await tx.CommitAsync();
        }
        catch
        {
            await tx.RollbackAsync();
            throw;
        }
        Console.WriteLine($"  committed; live counts verified ({live.Count} edges, {after.Count} types).");
        services.GetService<UniverseGraphService>()?.Rebuild();
        Console.WriteLine("  resident graph rebuilt.");
        return 0;
    }

    /// <summary>A wording a person wrote (spaces, slashes, capitals, punctuation) rather than a snake_case synonym.</summary>
    static bool IsHandWritten(string wording) =>
        wording.Any(c => c == ' ' || c == '/' || c == ',' || c == ';' || c == '(' || char.IsUpper(c) || c == '—');

    static string? Flag(string[] args, string name)
    {
        var idx = Array.IndexOf(args, name);
        return idx >= 0 && idx + 1 < args.Length ? args[idx + 1] : null;
    }
}
