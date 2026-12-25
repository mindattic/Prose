using Microsoft.EntityFrameworkCore;
using Prose.Core.Data.Entities;

namespace Prose.Core.Services;

/// <summary>
/// PRS-T1727: the one place a universe slug typed by a caller is matched to a universe. A real slug always wins; only
/// when no universe has it is it looked up in <see cref="Retired"/>, the old slugs of renamed universes. So before a
/// rename runs nothing changes, and after it the old slug still finds the universe. Whatever is written afterwards
/// uses the slug of the universe found, never the one typed.
/// <para>TEMPORARY: the <c>gridgame</c> entry goes one release after the live rename (PRS-T1729). With the map empty,
/// this is a plain case-insensitive slug lookup.</para>
/// </summary>
public static class UniverseSlugs
{
    /// <summary>Retired slug → the slug that replaced it.</summary>
    public static readonly IReadOnlyDictionary<string, string> Retired = BuildAliases(
        ("gridgame", "convergence"));

    /// <summary>Builds the alias map, refusing an alias listed twice and one that is also a replacement (a chain, a
    /// loop, or an alias of itself): each old slug must lead to exactly one current slug.</summary>
    internal static IReadOnlyDictionary<string, string> BuildAliases(params (string Alias, string Slug)[] entries)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, slug) in entries)
            if (!map.TryAdd(Normalize(alias), Normalize(slug)))
                throw new ArgumentException($"universe alias '{alias}' is listed twice");
        foreach (var slug in map.Values)
            if (map.ContainsKey(slug))
                throw new ArgumentException($"universe alias '{slug}' is also the current slug of another alias");
        return map;
    }

    public static string Normalize(string? slug) => (slug ?? "").Trim().ToLowerInvariant();

    /// <summary>The slug that replaced <paramref name="slug"/>, or null when it is not a retired alias.</summary>
    public static string? ReplacementFor(string? slug) => Retired.GetValueOrDefault(Normalize(slug));

    /// <summary>True when <paramref name="slug"/> names the universe whose slug is <paramref name="universeSlug"/>:
    /// the slug itself, or a retired alias of it.</summary>
    public static bool Names(string? slug, string universeSlug) =>
        Normalize(slug) == Normalize(universeSlug) || IsAliasOf(slug, universeSlug);

    /// <summary>True when <paramref name="slug"/> is a retired alias of <paramref name="universeSlug"/>.</summary>
    public static bool IsAliasOf(string? slug, string universeSlug) =>
        ReplacementFor(slug) is { } current && current == Normalize(universeSlug);

    /// <summary>Why no universe may be created with, or renamed to, <paramref name="slug"/>; null when it is free to
    /// use. A universe under a retired alias would take over every caller still using the old slug.</summary>
    public static string? RefusalFor(string? slug) =>
        ReplacementFor(slug) is { } current
            ? $"'{Normalize(slug)}' is the retired slug of universe '{current}' and can't be used for a universe; use '{current}'"
            : null;

    /// <summary>The universe <paramref name="slug"/> names in a loaded catalog, or null.</summary>
    public static UniverseInfo? Find(IEnumerable<UniverseInfo> universes, string? slug)
    {
        var all = universes as IReadOnlyCollection<UniverseInfo> ?? universes.ToList();
        UniverseInfo? Exact(string s) => all.FirstOrDefault(u => string.Equals(u.Slug, s, StringComparison.OrdinalIgnoreCase));
        return Exact(Normalize(slug)) ?? (ReplacementFor(slug) is { } current ? Exact(current) : null);
    }

    /// <summary>The value filed under the universe slug <paramref name="slug"/> names in a slug-keyed map.</summary>
    public static bool TryGet<T>(IReadOnlyDictionary<string, T> bySlug, string? slug, out T? value) =>
        bySlug.TryGetValue(Normalize(slug), out value)
        || (ReplacementFor(slug) is { } current && bySlug.TryGetValue(current, out value));

    /// <summary>The universe row <paramref name="slug"/> names, or null. The caller's query decides tracking and filters.</summary>
    public static async Task<Universe?> FindAsync(IQueryable<Universe> universes, string? slug, CancellationToken ct = default)
    {
        var exact = Normalize(slug);
        var row = await universes.FirstOrDefaultAsync(u => u.Slug.ToLower() == exact, ct);
        if (row != null || ReplacementFor(slug) is not { } current) return row;
        return await universes.FirstOrDefaultAsync(u => u.Slug.ToLower() == current, ct);
    }

    /// <summary>The slug of the universe <paramref name="book"/> belongs to, or, when no universe has its id, the
    /// problem to report: which book, and which universe is missing. Never another universe's slug.</summary>
    public static (string? Slug, string? Problem) ForBook(IReadOnlyDictionary<Guid, string> slugsById, Node book) =>
        slugsById.TryGetValue(book.UniverseId, out var slug)
            ? (slug, null)
            : (null, $"{book.NodeCode ?? book.Slug} belongs to universe {book.UniverseId}, which does not exist, so its export folder is unknown.");

    /// <summary><see cref="ForBook"/> for one book, read from the database.</summary>
    public static async Task<(string? Slug, string? Problem)> ForBookAsync(IQueryable<Universe> universes, Node book, CancellationToken ct = default) =>
        ForBook(await universes.Where(u => u.Id == book.UniverseId).ToDictionaryAsync(u => u.Id, u => u.Slug, ct), book);

    /// <summary><see cref="FindAsync"/> for callers that are not async.</summary>
    public static Universe? Find(IQueryable<Universe> universes, string? slug)
    {
        var exact = Normalize(slug);
        var row = universes.FirstOrDefault(u => u.Slug.ToLower() == exact);
        if (row != null || ReplacementFor(slug) is not { } current) return row;
        return universes.FirstOrDefault(u => u.Slug.ToLower() == current);
    }
}
