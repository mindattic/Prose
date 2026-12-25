using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Prose.Core.Data;
using Prose.Core.Data.Entities;
using Prose.Core.Services;

namespace Prose.Cli;

/// <summary>
/// <c>prose --rename-universe --slug &lt;oldSlug&gt; --new-slug &lt;newSlug&gt; --new-name &lt;newName&gt; [--new-theme &lt;newTheme&gt;]
/// [--dry-run] [--time-limit &lt;seconds&gt;]</c>
///
/// <para>Renames a Universe row IN PLACE: same Id, so every book, chapter, beat and entity stamped with it keeps working
/// unmodified. What names the universe by slug follows in the same transaction: its text findings
/// (<c>text:&lt;slug&gt;/...</c>, with the key they are re-found by), the id and name inside its
/// <c>interchange.source</c> and <c>interchange.universe_source</c> settings, and the shared default-universe setting.
/// Canon, text payloads and <c>OutboxEvents.Consumer</c> (an outside app's identity) are left alone.</para>
///
/// <para>PRS-T1728: one transaction, checked before it commits. The compared tables are locked against writers, their
/// rows are read before and after, and anything that changed beyond the plan rolls everything back. <c>--dry-run</c>
/// runs the same code and always rolls back.</para>
/// </summary>
public static class RenameUniverseCli
{
    internal const int Ok = 0, Refused = 1, BadArguments = 2, Mismatch = 3, Failed = 4;

    private const int DefaultTimeLimitSeconds = 60;
    private const int LockWaitMs = 5000;
    private const string TextPrefix = "text:";
    private const string DefaultUniverseKey = "current_universe";
    private static readonly string[] InterchangeKeys = ["interchange.source", "interchange.universe_source"];
    private static readonly Regex SlugPattern = new("^[A-Za-z0-9][A-Za-z0-9_-]*$", RegexOptions.Compiled);

    private const string Help = """
        Usage: prose --rename-universe --universe <oldSlug> --slug <oldSlug> --new-slug <newSlug> --new-name <newName>
                     [--new-theme <newTheme>] [--dry-run] [--time-limit <seconds>]

        Renames a universe in place (same Id) in one transaction, compares its data before and after, and rolls
        everything back if anything but the rename changed.

          --dry-run      do and check everything, then roll it back
          --time-limit   give up and roll back after this many seconds (default 60)

        Before the live run:
          1. Take a full backup of the database: BACKUP DATABASE ... WITH COPY_ONLY, CHECKSUM, then
             RESTORE VERIFYONLY ... WITH CHECKSUM.
          2. Run with --dry-run and read the before/after table.

        To go back: stop the Hub and restore that backup (work saved after it is lost). Renaming back with this command
        works only while the old slug isn't in UniverseSlugs.Retired, because a retired slug is refused as a new one.

        Exit codes: 0 done, dry run passed, or nothing to do
                    1 refused, nothing changed (unknown slug, slug taken or retired, someone writing, over the time limit)
                    2 bad arguments
                    3 mismatch, rolled back
                    4 error; the message says whether it was rolled back
        """;

    public static Task<int> RunAsync(string[] args, IServiceProvider services) => RenameAsync(args, services);

    /// <param name="beforeCheck">Tests only: runs inside the transaction after the rename is written and before it is
    /// checked, to stand in for a change the rename should not have made.</param>
    internal static async Task<int> RenameAsync(string[] args, IServiceProvider services, Func<ProseDbContext, Task>? beforeCheck = null)
    {
        if (args.Contains("--help") || args.Contains("-h")) { Console.WriteLine(Help); return Ok; }
        if (!TryParse(args, out var o, out var problem))
        {
            Error(problem);
            Console.Error.WriteLine(Help);
            return BadArguments;
        }

        var dbFactory = services.GetRequiredService<IDbContextFactory<ProseDbContext>>();
        await using var db = await dbFactory.CreateDbContextAsync();
        Say($"Database: {db.Database.GetDbConnection().Database}");
        Say(o.DryRun ? "DRY RUN: everything is rolled back at the end." : "LIVE RUN: a full database backup is expected to exist already (see --help).");

        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(o.TimeLimitSeconds));
        var ct = limit.Token;
        db.Database.SetCommandTimeout(o.TimeLimitSeconds);

        IDbContextTransaction? tx = null;
        var committing = false;
        try
        {
            tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await LockAsync(db, ct);

            var universe = await UniverseSlugs.FindAsync(db.Universes, o.OldSlug, ct);
            if (universe == null) return await NotFoundAsync(db, o, ct);

            // Compared with the universe's own slug, not the one typed: that may be a retired alias of it (PRS-T1727).
            if (!Same(universe.Slug, o.NewSlug))
            {
                if (UniverseSlugs.RefusalFor(o.NewSlug) is { } refusal) return Refuse($"{refusal}.");
                var lower = o.NewSlug.ToLowerInvariant();
                if (await db.Universes.AnyAsync(u => u.Slug.ToLower() == lower && u.Id != universe.Id, ct))
                    return Refuse($"Slug '{o.NewSlug}' is already in use by another universe.");
            }

            var (prevSlug, prevName, prevTheme) = (universe.Slug, universe.Name, universe.Theme);
            // Every slug this universe's rows may still carry: its own, and the retired ones of the new slug (a rename
            // done earlier by hand leaves rows under them), unless another universe has that slug.
            var oldSlugs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { prevSlug };
            var others = await db.Universes.Where(u => u.Id != universe.Id).Select(u => u.Slug).ToListAsync(ct);
            foreach (var alias in UniverseSlugs.Retired.Keys.Where(a => UniverseSlugs.IsAliasOf(a, o.NewSlug)))
                if (!others.Contains(alias, StringComparer.OrdinalIgnoreCase)) oldSlugs.Add(alias);

            universe.Slug = o.NewSlug;
            universe.Name = o.NewName;
            if (o.NewTheme != null) universe.Theme = o.NewTheme;
            var settings = await PlanSettingsAsync(db, universe.Id, oldSlugs, prevName, o, ct);
            var (findings, clash) = await PlanFindingsAsync(db, oldSlugs, o.NewSlug, ct);
            if (clash != null) return Refuse(clash);

            if (!db.ChangeTracker.HasChanges())
            {
                Say($"Nothing to do: universe {universe.Id} already is '{universe.Slug}' ({universe.Name}), and nothing is left under an old slug.");
                return Ok;
            }

            Say($"Universe {universe.Id}: slug '{prevSlug}' -> '{universe.Slug}', name '{prevName}' -> '{universe.Name}', "
                + $"theme '{prevTheme}' -> '{universe.Theme}'");
            Say($"Findings to move: {findings.Count}. Settings to update: {(settings.Count == 0 ? "none" : string.Join(", ", settings.Keys))}.");

            // Both states are read from the database, never from the tracked rows.
            var before = await Snapshot.ReadAsync(db, universe.Id, ct);
            await db.SaveChangesAsync(ct);
            if (beforeCheck != null) await beforeCheck(db);
            var after = await Snapshot.ReadAsync(db, universe.Id, ct);

            var problems = Compare(before, after, universe.Id, findings, settings);
            await CheckWrittenAsync(db, universe.Id, o, prevTheme, findings, settings, problems, ct);

            if (problems.Count > 0)
            {
                await tx.RollbackAsync(CancellationToken.None);
                Error($"MISMATCH: rolled back, nothing changed. {problems.Count} problem(s):");
                foreach (var p in problems) Console.Error.WriteLine($"  - {p}");
                return Mismatch;
            }

            if (o.DryRun)
            {
                await tx.RollbackAsync(CancellationToken.None);
                Say("DRY RUN passed: every check holds. Rolled back, nothing changed.");
                return Ok;
            }

            ct.ThrowIfCancellationRequested();
            committing = true;
            await tx.CommitAsync(CancellationToken.None);
            committing = false;
            Say($"Done: universe {universe.Id} is now '{universe.Slug}' ({universe.Name}). Every check held before the commit.");
        }
        catch (Exception ex) when (committing)
        {
            Error($"The commit failed, so it is NOT known whether the rename was saved: {Describe(ex)}. "
                + "Look at 'prose --universe list' before running anything else.");
            return Failed;
        }
        catch (Exception) when (limit.IsCancellationRequested)
        {
            return Refuse($"Not finished within {o.TimeLimitSeconds} seconds; rolled back, nothing changed. Try again when the database is less busy, or raise --time-limit.");
        }
        catch (Exception ex) when (IsBusy(ex))
        {
            return Refuse($"Another program is writing to these tables; rolled back, nothing changed. Try again when it is done. ({Describe(ex)})");
        }
        catch (Exception ex)
        {
            Error($"Error; rolled back, nothing changed: {Describe(ex)}");
            return Failed;
        }
        finally
        {
            // An uncommitted transaction is rolled back here, before the connection goes back to the pool.
            if (tx != null) try { await tx.DisposeAsync(); } catch { /* a dead connection has already rolled back */ }
            await RestoreSessionAsync(db);
        }

        // IUniverseContext caches the universe catalog in memory (ambient singleton, read on every --universe <slug>
        // resolution): without this the Hub keeps the old slug until its next restart.
        try { services.GetService<IUniverseContext>()?.Refresh(); }
        catch (Exception ex) { Say($"The rename is saved, but this process could not reload its universe list ({ex.Message}). Restart the Hub."); }
        return Ok;
    }

    // ── Arguments ──────────────────────────────────────────────────────────

    private sealed record Options(string OldSlug, string NewSlug, string NewName, string? NewTheme, bool DryRun, int TimeLimitSeconds);

    /// <summary>Strict on purpose: a mistyped <c>--dry-run</c> that was skipped would run live.</summary>
    private static bool TryParse(string[] args, out Options options, out string problem)
    {
        options = null!;
        problem = "";
        var values = new Dictionary<string, string>();
        var dryRun = false;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--rename-universe": break;
                case "--dry-run": dryRun = true; break;
                case "--slug" or "--new-slug" or "--new-name" or "--new-theme" or "--time-limit" or "--universe":
                    var flag = args[i];
                    if (i + 1 >= args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal)) { problem = $"{flag} needs a value."; return false; }
                    if (!values.TryAdd(flag, args[++i].Trim())) { problem = $"{flag} is given twice."; return false; }
                    break;
                case var a when a.StartsWith("--universe=", StringComparison.Ordinal): break;
                default: problem = $"Unknown argument '{args[i]}'."; return false;
            }
        }

        string Value(string flag) => values.GetValueOrDefault(flag) ?? "";
        if (Value("--slug") == "" || Value("--new-slug") == "" || Value("--new-name") == "")
        {
            problem = "--slug, --new-slug, and --new-name are all required.";
            return false;
        }
        if (!SlugPattern.IsMatch(Value("--new-slug")))
        {
            problem = $"'{Value("--new-slug")}' can't be a slug: use letters, digits, '-' and '_'.";
            return false;
        }
        var seconds = DefaultTimeLimitSeconds;
        if (values.TryGetValue("--time-limit", out var typed) && (!int.TryParse(typed, out seconds) || seconds is < 1 or > 3600))
        {
            problem = "--time-limit is a number of seconds from 1 to 3600.";
            return false;
        }
        options = new Options(Value("--slug"), Value("--new-slug"), Value("--new-name"), values.GetValueOrDefault("--new-theme"), dryRun, seconds);
        return true;
    }

    /// <summary>A second run after a rename whose old slug is not a retired alias finds nothing under it.</summary>
    private static async Task<int> NotFoundAsync(ProseDbContext db, Options o, CancellationToken ct)
    {
        var target = await UniverseSlugs.FindAsync(db.Universes.AsNoTracking(), o.NewSlug, ct);
        if (target != null && target.Slug == o.NewSlug && target.Name == o.NewName && (o.NewTheme == null || target.Theme == o.NewTheme))
        {
            Say($"Nothing to do: no universe has the slug '{o.OldSlug}', and universe {target.Id} already is '{target.Slug}' ({target.Name}).");
            return Ok;
        }
        return Refuse($"No universe found with slug '{o.OldSlug}'. Run 'prose --universe list' to see available slugs.");
    }

    // ── The changes ────────────────────────────────────────────────────────

    /// <summary>Stages the settings rows that name the universe. Returns key → the JSON it must hold afterwards.</summary>
    private static async Task<Dictionary<string, string>> PlanSettingsAsync(
        ProseDbContext db, Guid universeId, HashSet<string> oldSlugs, string prevName, Options o, CancellationToken ct)
    {
        var planned = new Dictionary<string, string>();
        var rows = await db.Settings.IgnoreQueryFilters()
            .Where(s => (s.UniverseId == universeId && InterchangeKeys.Contains(s.Key))
                        || (s.UniverseId == Universe.SharedId && s.Key == DefaultUniverseKey))
            .ToListAsync(ct);
        foreach (var row in rows)
        {
            string json;
            try { json = row.Key == DefaultUniverseKey ? RenameDefault(row.Json, oldSlugs, o.NewSlug) : RenameBlock(row.Json, oldSlugs, prevName, o); }
            catch (JsonException)
            {
                Say($"Setting '{row.Key}' is not readable JSON; left as it is.");
                continue;
            }
            if (json == row.Json) continue;
            row.Json = json;
            row.UpdatedAt = DateTime.UtcNow;
            planned[row.Key] = json;
        }
        return planned;
    }

    /// <summary>The persisted default universe is stored BY SLUG: left behind, unscoped commands would read and stamp a
    /// different universe.</summary>
    private static string RenameDefault(string json, HashSet<string> oldSlugs, string newSlug) =>
        JsonSerializer.Deserialize<string>(json) is { } slug && slug != newSlug && oldSlugs.Contains(slug)
            ? JsonSerializer.Serialize(newSlug)
            : json;

    /// <summary>The block with its universe id and name replaced, at the top level and in a nested <c>universe</c> object;
    /// the same text when it names no old slug or name. Every other field is kept.</summary>
    private static string RenameBlock(string json, HashSet<string> oldSlugs, string prevName, Options o)
    {
        if (JsonNode.Parse(json) is not JsonObject root) return json;
        var changed = RenameIn(root);
        foreach (var nested in root.Where(p => Same(p.Key, "universe")).Select(p => p.Value).OfType<JsonObject>().ToList())
            changed |= RenameIn(nested);
        return changed ? root.ToJsonString(new JsonSerializerOptions { WriteIndented = json.Contains('\n') }) : json;

        bool RenameIn(JsonObject block)
        {
            var idKey = block.Select(p => p.Key).FirstOrDefault(k => Same(k, "id"));
            var nameKey = block.Select(p => p.Key).FirstOrDefault(k => Same(k, "name"));
            var id = idKey == null ? null : Text(block[idKey]);
            var name = nameKey == null ? null : Text(block[nameKey]);
            // A block with an id of its own that isn't this universe's names something else: left alone.
            if (id != null ? !oldSlugs.Contains(id) && !Same(id, o.NewSlug) : name != prevName) return false;

            var any = false;
            if (id != null && id != o.NewSlug) { block[idKey!] = o.NewSlug; any = true; }
            if (name != null && name != o.NewName) { block[nameKey!] = o.NewName; any = true; }
            return any;
        }

        static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
    }

    /// <summary>Stages the move of every finding under <c>text:&lt;old&gt;/</c>. The prefix is matched in memory, whole and
    /// ignoring case: a slug may hold a LIKE wildcard (<c>_</c>), and slugs are unique without regard to case. Returns
    /// finding id → its new path, or why the move can't be made.</summary>
    private static async Task<(Dictionary<long, string> Moved, string? Clash)> PlanFindingsAsync(
        ProseDbContext db, HashSet<string> oldSlugs, string newSlug, CancellationToken ct)
    {
        var prefixes = oldSlugs.Select(ProseTextVerifier.PathForUniverse).ToList();
        var newPrefix = ProseTextVerifier.PathForUniverse(newSlug);
        var moved = new Dictionary<long, string>();
        var movedKeys = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var rows = await db.Findings.Where(f => f.FilePath.StartsWith(TextPrefix)).ToListAsync(ct);
        foreach (var row in rows)
        {
            var prefix = prefixes.FirstOrDefault(p => row.FilePath.StartsWith(p, StringComparison.OrdinalIgnoreCase));
            if (prefix == null) continue;
            var path = newPrefix + row.FilePath[prefix.Length..];
            if (path == row.FilePath) continue;
            row.FilePath = path;
            row.DedupKey = FindingsService.DedupKeyFor(path, row.Category, row.Summary);
            moved[row.Id] = path;
            movedKeys[row.DedupKey] = row.Id;
        }
        var clash = rows.FirstOrDefault(r => !moved.ContainsKey(r.Id) && movedKeys.ContainsKey(r.DedupKey));
        return clash == null
            ? (moved, null)
            : (moved, $"Finding {movedKeys[clash.DedupKey]} can't move to '{newPrefix}': finding {clash.Id} is already filed there. Resolve one of them first.");
    }

    // ── The checks ─────────────────────────────────────────────────────────

    /// <summary>Compares the two states, prints both, and returns every difference the plan does not explain.</summary>
    private static List<string> Compare(Snapshot before, Snapshot after, Guid universeId,
        Dictionary<long, string> findings, Dictionary<string, string> settings)
    {
        var problems = new List<string>();
        var planned = new Dictionary<string, HashSet<string>>
        {
            ["universes"] = [universeId.ToString()],
            ["text findings"] = findings.Keys.Select(k => k.ToString()).ToHashSet(),
            ["settings"] = settings.Keys.ToHashSet(),
        };

        Say($"{"",-26}{"before",9}{"after",9}  {"ids before",-14}{"ids after",-14}");
        foreach (var (name, b) in before.Sections)
        {
            var a = after.Sections[name];
            var allowed = planned.GetValueOrDefault(name) ?? [];
            var found = new List<string>();
            Note("missing", b.Keys.Where(k => !a.ContainsKey(k)));
            Note("new", a.Keys.Where(k => !b.ContainsKey(k)));
            Note("changed", b.Where(p => a.TryGetValue(p.Key, out var v) && v != p.Value && !allowed.Contains(p.Key)).Select(p => p.Key));
            Row(name, b.Count, a.Count, Fingerprint(b.Keys), Fingerprint(a.Keys),
                found.Count > 0 ? "DIFFERENT" : allowed.Count > 0 ? $"same ids, {allowed.Count} changed as planned" : "same");
            problems.AddRange(found);

            void Note(string what, IEnumerable<string> keys)
            {
                var list = keys.Order(StringComparer.Ordinal).ToList();
                if (list.Count > 0) found.Add($"{name}: {list.Count} {what} ({string.Join(", ", list.Take(5))}{(list.Count > 5 ? ", ..." : "")})");
            }
        }

        if (before.UniverseRest != after.UniverseRest) problems.Add("the universe's other columns (description, primer, world facts, ...) changed");
        if (before.UnreadableTexts > 0) Say($"{before.UnreadableTexts} text record(s) can't be read, so their versions aren't listed; the records themselves are compared.");

        // Versioning is never turned off, so the rows that were there must all still be there. Only the settings this
        // rename updates may add any: one each.
        foreach (var table in before.History.Keys.Union(after.History.Keys))
        {
            if (!before.History.TryGetValue(table, out var b) || !after.History.TryGetValue(table, out var a))
            {
                problems.Add($"{table}: versioning was switched while the rename ran");
                continue;
            }
            var lost = b.Where(p => a.GetValueOrDefault(p.Key) < p.Value).Sum(p => p.Value - a.GetValueOrDefault(p.Key));
            int countBefore = b.Values.Sum(), countAfter = a.Values.Sum();
            var expected = table == "Settings_History" ? settings.Count : 0;
            var added = countAfter - countBefore + lost;
            var good = lost == 0 && added == expected;
            if (lost > 0) problems.Add($"{table}: {lost} row(s) from before are gone or changed");
            if (added != expected) problems.Add($"{table}: {added} row(s) added, expected {expected}");
            Row(table, countBefore, countAfter, Fingerprint(b.Keys), Fingerprint(a.Keys),
                !good ? "DIFFERENT" : expected > 0 ? $"old rows intact, {expected} added as planned" : "same");
        }
        if (before.History.Count == 0) Say("No history tables here (not a system-versioned database); none checked.");
        return problems;

        static void Row(string name, int b, int a, string idsBefore, string idsAfter, string verdict) =>
            Say($"{name,-26}{b,9}{a,9}  {idsBefore,-14}{idsAfter,-14}{verdict}");
    }

    /// <summary>Reads back what the rename wrote.</summary>
    private static async Task CheckWrittenAsync(ProseDbContext db, Guid universeId, Options o, string? prevTheme,
        Dictionary<long, string> findings, Dictionary<string, string> settings, List<string> problems, CancellationToken ct)
    {
        var row = await db.Universes.AsNoTracking().FirstOrDefaultAsync(u => u.Id == universeId, ct);
        if (row == null || row.Slug != o.NewSlug || row.Name != o.NewName || row.Theme != (o.NewTheme ?? prevTheme))
            problems.Add("the universe row does not hold the new slug, name and theme");

        var paths = await db.Findings.AsNoTracking().Where(f => f.FilePath.StartsWith(TextPrefix))
            .Select(f => new { f.Id, f.FilePath, f.Category, f.Summary, f.DedupKey }).ToDictionaryAsync(f => f.Id, ct);
        var wrong = findings.Count(f => !paths.TryGetValue(f.Key, out var p) || p.FilePath != f.Value
                                        || p.DedupKey != FindingsService.DedupKeyFor(p.FilePath, p.Category, p.Summary));
        if (wrong > 0) problems.Add($"{wrong} finding(s) are not at their new path");

        var stored = await db.Settings.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.UniverseId == universeId || s.UniverseId == Universe.SharedId)
            .Where(s => InterchangeKeys.Contains(s.Key) || s.Key == DefaultUniverseKey)
            .Select(s => new { s.Key, s.UniverseId, s.Json }).ToListAsync(ct);
        foreach (var (key, json) in settings)
            if (stored.SingleOrDefault(s => s.Key == key && s.UniverseId == (key == DefaultUniverseKey ? Universe.SharedId : universeId))?.Json != json)
                problems.Add($"setting '{key}' does not hold the new id and name");
    }

    /// <summary>What must survive the rename: each section maps a row's id to a hash of its content.</summary>
    private sealed class Snapshot
    {
        public Dictionary<string, Dictionary<string, string>> Sections { get; } = new();
        /// <summary>History table → hash of a whole row → how many rows have it.</summary>
        public Dictionary<string, Dictionary<string, int>> History { get; } = new();
        public string UniverseRest { get; private set; } = "";
        public int UnreadableTexts { get; private set; }

        public static async Task<Snapshot> ReadAsync(ProseDbContext db, Guid universeId, CancellationToken ct)
        {
            var s = new Snapshot();
            var universes = await db.Universes.AsNoTracking().ToListAsync(ct);
            s.Sections["universes"] = universes.ToDictionary(u => u.Id.ToString(), u => Hash(u.Slug, u.Name, u.Theme, Rest(u)));
            s.UniverseRest = universes.Where(u => u.Id == universeId).Select(Rest).FirstOrDefault() ?? "";

            var entities = await db.Entities.IgnoreQueryFilters().AsNoTracking().Where(e => e.UniverseId == universeId)
                .Select(e => new { e.Id, e.EntityType, e.Name, e.Slug, e.Status, e.Description, e.CreatedAt, e.ModifiedAt,
                    e.InWorldCreatedDate, e.GrammarNote, e.OriginNodeId, e.Provenance })
                .ToListAsync(ct);
            s.Sections["entities"] = entities.ToDictionary(e => e.Id.ToString(), e => Hash(e.EntityType, e.Name, e.Slug, e.Status,
                e.Description, e.CreatedAt.Ticks, e.ModifiedAt.Ticks, e.InWorldCreatedDate?.Ticks, e.GrammarNote, e.OriginNodeId, e.Provenance));
            var textIds = entities.Where(e => e.EntityType == ProseTextService.EntityType).Select(e => e.Id).ToHashSet();

            var records = new Dictionary<string, string>();
            var texts = textIds.ToDictionary(id => id.ToString(), _ => "no record");
            var versions = new Dictionary<string, string>();
            var drafts = new Dictionary<string, string>();
            var query = db.Records.IgnoreQueryFilters().AsNoTracking()
                .Where(r => db.Entities.IgnoreQueryFilters().Any(e => e.Id == r.EntityId && e.UniverseId == universeId))
                .Select(r => new { r.EntityId, r.Json, r.UpdatedAt });
            await foreach (var r in query.AsAsyncEnumerable().WithCancellation(ct))
            {
                var id = r.EntityId.ToString();
                records[id] = Hash(r.Json, r.UpdatedAt.Ticks);
                if (!textIds.Contains(r.EntityId)) continue;
                ProseTextService.TextRecord? text = null;
                try { text = JsonSerializer.Deserialize<ProseTextService.TextRecord>(r.Json, ProseTextService.JsonOptsPublic); }
                catch (JsonException) { /* counted below */ }
                if (text == null) { s.UnreadableTexts++; texts[id] = records[id]; continue; }
                texts[id] = Hash(text.Id, text.Kind, text.Retired, text.Versions.Count);
                for (var i = 0; i < text.Versions.Count; i++)
                {
                    var v = text.Versions[i];
                    // The position too: a damaged record may list one version number twice.
                    var key = $"{id} v{v.Version} #{i}";
                    versions[key] = Hash(v.Status, v.Key, v.Hash, v.Batch, v.ApprovedBy, v.PublishedBy);
                    if (v.Status == ProseTextService.Status.Draft) drafts[key] = versions[key];
                }
            }
            s.Sections["records"] = records;
            s.Sections["edges"] = (await db.Edges.IgnoreQueryFilters().AsNoTracking().Where(e => e.UniverseId == universeId)
                    .Select(e => new { e.Id, e.SourceId, e.TargetId, e.RelationType, e.Description, e.Weight, e.Sentiment, e.StoryValidFrom,
                        e.StoryValidUntil, e.ValidFromBeatId, e.ValidUntilBeatId, e.InvalidatedAt, e.Source })
                    .ToListAsync(ct))
                .ToDictionary(e => $"{e.Id} {e.SourceId} {e.TargetId}", e => Hash(e.RelationType, e.Description, e.Weight, e.Sentiment,
                    e.StoryValidFrom?.Ticks, e.StoryValidUntil?.Ticks, e.ValidFromBeatId, e.ValidUntilBeatId, e.InvalidatedAt?.Ticks, e.Source));
            s.Sections["texts"] = texts;
            s.Sections["text versions"] = versions;
            s.Sections["drafts"] = drafts;

            // Every universe's text findings, so one that was not meant to move is noticed.
            s.Sections["text findings"] = (await db.Findings.AsNoTracking().Where(f => f.FilePath.StartsWith(TextPrefix))
                    .Select(f => new { f.Id, f.FilePath, f.DedupKey, f.Status, f.Summary, f.Severity, f.Category }).ToListAsync(ct))
                .ToDictionary(f => f.Id.ToString(), f => Hash(f.FilePath, f.DedupKey, f.Status, f.Summary, f.Severity, f.Category));
            s.Sections["settings"] = (await db.Settings.IgnoreQueryFilters().AsNoTracking()
                    .Where(x => x.UniverseId == universeId || (x.UniverseId == Universe.SharedId && x.Key == DefaultUniverseKey))
                    .Select(x => new { x.Key, x.UniverseId, x.Json, x.UpdatedAt }).ToListAsync(ct))
                .ToDictionary(x => x.Key == DefaultUniverseKey && x.UniverseId == universeId ? $"{x.Key} (own)" : x.Key,
                    x => Hash(x.Json, x.UpdatedAt.Ticks));

            if (db.Database.IsSqlServer()) await s.ReadHistoryAsync(db, universeId, ct);
            return s;
        }

        private static string Rest(Universe u) =>
            Hash(u.Description, u.UniversePrimer, u.WorldFacts, u.IsActive, u.SortKey, u.CreatedAt.Ticks);

        private async Task ReadHistoryAsync(ProseDbContext db, Guid universeId, CancellationToken ct)
        {
            // Each base table with the filter that picks this universe's rows out of its history table (h).
            (string Table, string Filter)[] tables =
            [
                ("Entities", "h.[UniverseId] = @u"),
                ("Records", "h.[EntityId] IN (SELECT [Id] FROM [dbo].[Entities] WHERE [UniverseId] = @u "
                            + "UNION SELECT [Id] FROM [dbo].[Entities_History] WHERE [UniverseId] = @u)"),
                ("Edges", "h.[UniverseId] = @u"),
                ("Settings", "h.[UniverseId] IN (@u, @shared)"),
            ];
            foreach (var (table, filter) in tables)
            {
                var history = $"{table}_History";
                await using var cmd = db.Database.GetDbConnection().CreateCommand();
                cmd.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
                cmd.CommandTimeout = db.Database.GetCommandTimeout() ?? DefaultTimeLimitSeconds;
                cmd.CommandText = $"""
                    SELECT COUNT(*) FROM sys.tables t JOIN sys.tables h ON h.object_id = t.history_table_id
                    WHERE t.object_id = OBJECT_ID(N'[dbo].[{table}]') AND t.temporal_type = 2 AND h.name = N'{history}';
                    """;
                if ((int)(await cmd.ExecuteScalarAsync(ct))! == 0) continue;

                // The whole row, every column of it, as one hash.
                cmd.CommandText = $"""
                    SELECT CONVERT(char(64), HASHBYTES('SHA2_256', CONVERT(nvarchar(max),
                        (SELECT h.* FOR JSON PATH, INCLUDE_NULL_VALUES))), 2)
                    FROM [dbo].[{history}] h WHERE {filter};
                    """;
                cmd.Parameters.Add(new SqlParameter("@u", universeId));
                cmd.Parameters.Add(new SqlParameter("@shared", Universe.SharedId));
                var rows = new Dictionary<string, int>();
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                    rows[reader.GetString(0)] = rows.GetValueOrDefault(reader.GetString(0)) + 1;
                History[history] = rows;
            }
        }
    }

    // ── Locks ──────────────────────────────────────────────────────────────

    /// <summary>Holds every compared table against writers until the transaction ends (history rows are only ever
    /// written through these tables), so nothing can change between the two reads. A writer that is still in a
    /// transaction makes this wait a few seconds and then refuse. Readers are not blocked where the database uses
    /// row versions, as Prose's does.</summary>
    private static async Task LockAsync(ProseDbContext db, CancellationToken ct)
    {
        if (!db.Database.IsSqlServer()) return; // SQLite: the transaction itself is the only writer
        await db.Database.ExecuteSqlRawAsync($"""
            SET LOCK_TIMEOUT {LockWaitMs};
            DECLARE @x int;
            SELECT TOP (1) @x = 1 FROM [dbo].[Universe] WITH (TABLOCKX, HOLDLOCK);
            SELECT TOP (1) @x = 1 FROM [dbo].[Entities] WITH (TABLOCK, HOLDLOCK);
            SELECT TOP (1) @x = 1 FROM [dbo].[Records] WITH (TABLOCK, HOLDLOCK);
            SELECT TOP (1) @x = 1 FROM [dbo].[Edges] WITH (TABLOCK, HOLDLOCK);
            SELECT TOP (1) @x = 1 FROM [dbo].[Settings] WITH (TABLOCKX, HOLDLOCK);
            SELECT TOP (1) @x = 1 FROM [dbo].[Findings] WITH (TABLOCKX, HOLDLOCK);
            """, ct);
    }

    /// <summary>The connection returns to the pool: it must not take the lock wait or the isolation level with it.</summary>
    private static async Task RestoreSessionAsync(ProseDbContext db)
    {
        if (!db.Database.IsSqlServer() || db.Database.GetDbConnection().State != ConnectionState.Open) return;
        try { await db.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT -1; SET TRANSACTION ISOLATION LEVEL READ COMMITTED;"); }
        catch { /* a broken connection is not reused */ }
    }

    /// <summary>Lock wait over (1222), chosen as deadlock victim (1205), or a versioned row written after this
    /// transaction began (13535).</summary>
    private static bool IsBusy(Exception ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
            if (e is SqlException { Number: 1222 or 1205 or 13535 }) return true;
        return false;
    }

    // ── Small things ───────────────────────────────────────────────────────

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Hash(params object?[] values) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        JsonSerializer.Serialize(values.Select(v => v == null ? null : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture))))));

    /// <summary>A short hash of a set of ids: equal before and after means the same set.</summary>
    private static string Fingerprint(IEnumerable<string> ids) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', ids.Order(StringComparer.Ordinal)))))[..12];

    private static string Describe(Exception ex) => ex.GetBaseException().Message;
    private static void Say(string text) => Console.WriteLine($"[rename-universe] {text}");
    private static void Error(string text) => Console.Error.WriteLine($"[rename-universe] {text}");
    private static int Refuse(string text) { Error(text); return Refused; }
}
