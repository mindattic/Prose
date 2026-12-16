using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Prose.Core.Data;
using Prose.Core.Data.Entities;
using Prose.Core.Models.Canon;
using Prose.Core.Services;
using Prose.Core.Models.Graph;

namespace Prose.Cli;

/// <summary>
/// <c>prose --universe &lt;slug&gt; --materialize-stubs [--only organization|character] [--apply]</c>
///
/// Makes a stub record for every name the graph build found in a record's fields that has no record of its own and
/// that it typed as a company (a maker, seller, outlet or parent) or a named person (a speaker, reporter, creator):
/// the placeholders of the approved merge list (author 2026-12-16, PRS-T1688). A stub carries its name, its type, the
/// spellings that were folded into it (as aliases) and one line saying where it was named; status "stub", so it
/// stays behind a canon record of the same name and fills in only when a story uses it.
///
/// Dry run by default: prints the counts and every name. --apply writes all of them in ONE transaction, re-counts the
/// stub rows inside it and rolls back whole on any mismatch, then rebuilds the Hub's resident graph so the
/// placeholders fold into the new records.
/// </summary>
public static class MaterializeStubsCli
{
    public static async Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        var universeSlug = Flag(args, "--universe");
        var apply = args.Contains("--apply");
        var only = Flag(args, "--only");  // one type, e.g. organization
        if (string.IsNullOrWhiteSpace(universeSlug))
        {
            Console.Error.WriteLine("Usage: prose --universe <slug> --materialize-stubs [--apply]");
            return 2;
        }
        var universeId = await services.GetRequiredService<CanonDocumentService>().ResolveUniverseIdAsync(universeSlug);
        if (universeId == null) { Console.Error.WriteLine($"[materialize-stubs] Unknown universe '{universeSlug}'."); return 2; }

        var graph = services.GetRequiredService<UniverseGraphService>();
        graph.EnsureFresh();
        var stubs = graph.AllNodes()
            .Where(n => n.EntityId == null && n.Properties.GetValueOrDefault("stub") == "derived"
                        && n.NodeType is EntityTypes.Organization or EntityTypes.Character
                        && (only == null || n.NodeType == only)
                        // Markup or a label, not a name: "[[X|id]]", "Collective: Miriam …", a bare "Collective".
                        && n.Name.IndexOfAny(['[', ']', ':']) < 0 && !NotAName.Contains(n.Name.Trim()))
            .OrderBy(n => n.NodeType).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        string Named(UniverseNode n)
        {
            var edges = graph.GetAllEdges(n.Id);
            var how = edges.GroupBy(e => e.RelationType).OrderByDescending(g => g.Count())
                .Select(g => $"{g.Key.Replace('_', ' ')} ({g.Count()})").Take(3);
            return $"Named in {edges.Count} record link(s): {string.Join(", ", how)}. A stub: no record of its own yet; it fills in when a story uses it.";
        }

        // A name the Prose-wide ban list forbids (BannedNameSyncCheck) is never written: it is listed for a rename.
        var dbFactory = services.GetRequiredService<IDbContextFactory<ProseDbContext>>();
        List<string> bannedNames;
        await using (var probe = await dbFactory.CreateDbContextAsync())
            bannedNames = await probe.BannedNames.AsNoTracking().Select(b => b.Name).ToListAsync();
        bool Banned(string name) => bannedNames.Any(b => System.Text.RegularExpressions.Regex.IsMatch(name,
            $@"(?<!\w){System.Text.RegularExpressions.Regex.Escape(b)}(?!\w)", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
        var banned = stubs.Where(n => Banned(n.Name)).ToList();
        stubs = stubs.Except(banned).ToList();

        Console.WriteLine($"Materialize stubs: {universeSlug} ({(apply ? "APPLY" : "dry run")})");
        foreach (var g in stubs.GroupBy(n => n.NodeType)) Console.WriteLine($"  {g.Count(),5}  {g.Key}");
        foreach (var n in banned) Console.WriteLine($"  skipped (banned name, needs a rename in the record that names it): {n.NodeType} {n.Name}");
        if (!apply)
        {
            foreach (var n in stubs) Console.WriteLine($"  {n.NodeType}\t{n.Name}\t{n.Properties.GetValueOrDefault("folded_names")}");
            Console.WriteLine("  (dry run: nothing written; pass --apply)");
            return 0;
        }

        await using var db = await dbFactory.CreateDbContextAsync();
        var taken = (await db.Entities.IgnoreQueryFilters().Where(e => e.UniverseId == universeId.Value)
                .Select(e => e.EntityType + "|" + e.Slug).ToListAsync())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var before = await db.Entities.IgnoreQueryFilters().CountAsync(e => e.UniverseId == universeId.Value && e.Status == "stub");

        await using var tx = await db.Database.BeginTransactionAsync();
        try
        {
            var now = DateTime.UtcNow;
            var made = 0;
            foreach (var n in stubs)
            {
                var id = Guid.CreateVersion7();
                var slug = UniverseGraphService.Slugify(n.Name);
                if (slug.Length == 0) continue;
                if (!taken.Add(n.NodeType + "|" + slug)) slug = $"{slug}-{id:N}";
                var aliases = (n.Properties.GetValueOrDefault("folded_names") ?? "")
                    .Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Where(a => !string.Equals(a, n.Name, StringComparison.OrdinalIgnoreCase)).ToList();
                var summary = Named(n);
                db.Entities.Add(new Entity
                {
                    Id = id, UniverseId = universeId.Value, EntityType = n.NodeType, Name = n.Name, Slug = slug,
                    Status = "stub", Description = summary, Provenance = ClaimProvenance.Inferred,
                    CreatedAt = now, ModifiedAt = now,
                });
                var record = new JsonObject { ["id"] = id.ToString("N"), ["name"] = n.Name, ["type"] = n.NodeType, ["description"] = summary };
                if (aliases.Count > 0) record["aliases"] = new JsonArray(aliases.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray());
                db.Records.Add(new Record { EntityId = id, Json = record.ToJsonString(), UpdatedAt = now });
                if (n.NodeType == EntityTypes.Character)
                {
                    await db.SaveChangesAsync();  // the Entities row first: the character row references it
                    await CharacterMapper.PersistAsync(db, id, new CharacterData
                    {
                        Id = id.ToString("N"), Name = n.Name, Aliases = aliases, Status = "unknown", Description = summary,
                    });
                }
                made++;
            }
            await db.SaveChangesAsync();
            var after = await db.Entities.IgnoreQueryFilters().CountAsync(e => e.UniverseId == universeId.Value && e.Status == "stub");
            if (after - before != made)
            {
                await tx.RollbackAsync();
                Console.Error.WriteLine($"[materialize-stubs] ROLLED BACK: expected {made} new stubs, counted {after - before}.");
                return 1;
            }
            await tx.CommitAsync();
            Console.WriteLine($"  committed; {made} stub records written and counted.");
        }
        catch (Exception ex)
        {
            await tx.RollbackAsync();
            Console.Error.WriteLine($"[materialize-stubs] ROLLED BACK: {ex.GetBaseException().Message}");
            return 1;
        }

        graph.Rebuild();
        Console.WriteLine("  resident graph rebuilt.");
        return 0;
    }

    static readonly HashSet<string> NotAName = new(StringComparer.OrdinalIgnoreCase)
        { "Collective", "Independent", "Assembled", "Various", "Unknown", "Local" };

    static string? Flag(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
