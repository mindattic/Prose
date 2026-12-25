using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Prose.Cli;
using Prose.Core.Data;
using Prose.Core.Data.Entities;
using Prose.Core.Services;
using Prose.Hub;

namespace Prose.UnitTests;

/// <summary>
/// PRS-T1727: the retired slug <c>gridgame</c> finds the universe renamed to <c>convergence</c> at every lookup, a real
/// slug always wins (so nothing changes before the live rename), whatever is written uses the current slug, and no
/// universe can be created under a retired slug.
/// </summary>
[TestFixture]
[NonParallelizable] // UniverseContext registers itself in the static UniverseScope
public class UniverseSlugsTests
{
    private string tempRoot = "";
    private TestPathProviderWithRoot paths = null!;
    private IDbContextFactory<ProseDbContext> dbFactory = null!;
    private OutboxService outbox = null!;
    private UniverseInterchangeService interchange = null!;
    private IUniverseContext? scopeBefore;

    [SetUp]
    public void SetUp()
    {
        scopeBefore = UniverseScope.Current;
        tempRoot = Path.Combine(Path.GetTempPath(), "ss-universe-slugs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        paths = new TestPathProviderWithRoot(tempRoot);
        dbFactory = TestDbFactory.For(paths, "universe-slugs");
        outbox = new OutboxService(dbFactory);
        interchange = new UniverseInterchangeService(dbFactory, outbox);
    }

    [TearDown]
    public void TearDown()
    {
        UniverseScope.Current = scopeBefore;
        TestDbFactory.Reset(paths);
        try { Directory.Delete(tempRoot, recursive: true); } catch { /* best-effort cleanup */ }
    }

    private async Task<Guid> SeedAsync(string slug, string name)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var row = new Universe { Id = Guid.CreateVersion7(), Slug = slug, Name = name };
        db.Universes.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private static UniverseInfo Info(string slug) => new(Guid.NewGuid(), slug, slug, null, null, true, 100);

    private static string OldFile() => JsonSerializer.Serialize(new
    {
        universe = new { id = "gridgame", name = "GridGame", logline = "l" },
        entities = new[] { new { id = "class-lich", type = "class", name = "Lich", summary = "A dead mage." } },
    });

    // ── the universe of a book ─────────────────────────────────────────────

    [Test]
    public async Task A_book_gets_its_own_universes_slug_and_a_missing_universe_is_named()
    {
        var id = await SeedAsync("scry-test", "Scry");
        await using var db = await dbFactory.CreateDbContextAsync();
        var missing = Guid.CreateVersion7();

        var found = await UniverseSlugs.ForBookAsync(db.Universes, new BookNode { Slug = "a", Title = "A", UniverseId = id });
        var lost = await UniverseSlugs.ForBookAsync(db.Universes, new BookNode { Slug = "b", NodeCode = "BBB", Title = "B", UniverseId = missing });

        Assert.That(found, Is.EqualTo(((string?)"scry-test", (string?)null)));
        Assert.That(lost.Slug, Is.Null);
        Assert.That(lost.Problem, Does.Contain("BBB").And.Contain(missing.ToString()));
    }

    // ── the resolver ───────────────────────────────────────────────────────

    [Test]
    public void The_retired_slug_finds_the_renamed_universe_in_a_catalog()
    {
        var convergence = Info("convergence");
        UniverseInfo[] catalog = [Info("glmz"), convergence];
        Assert.That(UniverseSlugs.Find(catalog, "gridgame"), Is.EqualTo(convergence));
        Assert.That(UniverseSlugs.Find(catalog, " GridGame "), Is.EqualTo(convergence));
        Assert.That(UniverseSlugs.Find(catalog, "Convergence"), Is.EqualTo(convergence));
        Assert.That(UniverseSlugs.Find(catalog, "nope"), Is.Null);
        Assert.That(UniverseSlugs.Find(catalog, null), Is.Null);
    }

    [Test]
    public void A_real_slug_wins_over_the_alias()
    {
        var gridgame = Info("gridgame");
        Assert.That(UniverseSlugs.Find([Info("convergence"), gridgame], "gridgame"), Is.EqualTo(gridgame));
    }

    [Test]
    public void Before_the_rename_only_the_old_slug_resolves()
    {
        var gridgame = Info("gridgame");
        Assert.That(UniverseSlugs.Find([gridgame], "gridgame"), Is.EqualTo(gridgame));
        Assert.That(UniverseSlugs.Find([gridgame], "convergence"), Is.Null);
    }

    [Test]
    public void An_alias_that_clashes_with_another_alias_is_refused()
    {
        Assert.Throws<ArgumentException>(() => UniverseSlugs.BuildAliases(("a", "b"), ("A", "c")), "listed twice");
        Assert.Throws<ArgumentException>(() => UniverseSlugs.BuildAliases(("a", "b"), ("b", "c")), "a chain");
        Assert.Throws<ArgumentException>(() => UniverseSlugs.BuildAliases(("a", "a")), "an alias of itself");
    }

    [Test]
    public async Task The_database_lookup_follows_the_same_order()
    {
        var id = await SeedAsync("convergence", "Convergence");
        await using var db = await dbFactory.CreateDbContextAsync();
        Assert.That((await UniverseSlugs.FindAsync(db.Universes, "gridgame"))?.Id, Is.EqualTo(id));
        Assert.That(UniverseSlugs.Find(db.Universes, "GRIDGAME")?.Id, Is.EqualTo(id));

        var old = await SeedAsync("gridgame", "GridGame");
        Assert.That((await UniverseSlugs.FindAsync(db.Universes, "gridgame"))?.Id, Is.EqualTo(old));
        Assert.That(await UniverseSlugs.FindAsync(db.Universes, "nope"), Is.Null);
    }

    // ── the lookups ────────────────────────────────────────────────────────

    [Test]
    public async Task The_universe_context_and_the_cli_dispatch_accept_the_retired_slug()
    {
        var id = await SeedAsync("convergence", "Convergence");
        var ctx = new UniverseContext(dbFactory, new SettingsKvStore(dbFactory), NullLogger<UniverseContext>.Instance);
        Assert.That(ctx.UseUniverseBySlug("gridgame"), Is.True);
        Assert.That(ctx.CurrentId, Is.EqualTo(id));
        Assert.That(ctx.CurrentSlug, Is.EqualTo("convergence"));

        Assert.That(CliDispatch.TryResolveUniverse("gridgame", "ReadBeatsCli", null, ctx.ListUniverses(), out var dispatched), Is.True);
        Assert.That(dispatched, Is.EqualTo(id));
    }

    [Test]
    public async Task Texts_and_findings_under_the_retired_slug_are_stored_under_the_current_one()
    {
        await SeedAsync("convergence", "Convergence");
        var findings = new FindingsService(dbFactory, paths);
        var verifier = new ProseTextVerifier(dbFactory, findings);
        var texts = new ProseTextService(dbFactory, outbox, verifier);

        // The document itself also names the old universe.
        var draft = await texts.DraftAsync("gridgame", JsonSerializer.Serialize(new
        {
            id = "crawl-prologue", universe = "gridgame", kind = "crawl", key = "crawl:prologue",
            about = Array.Empty<string>(), speakers = Array.Empty<string>(),
            payload = new { title = "Prologue", paragraphs = new[] { "The city sleeps." } },
        }), "agent");
        Assert.That(draft.Success, Is.True, string.Join("; ", draft.Errors));
        Assert.That((await texts.GetRecordAsync("gridgame", "crawl-prologue"))!.Universe, Is.EqualTo("convergence"));
        Assert.That(await texts.ListAsync("gridgame", status: "all"), Has.Count.EqualTo(1));

        var verified = await verifier.VerifyAsync("gridgame");
        Assert.That(verified.Errors, Is.Empty);
        Assert.That(verified.Universe, Is.EqualTo("convergence"));

        findings.Upsert(ProseTextVerifier.PathFor("convergence", "crawl-prologue", 1), chapterId: null,
            FindingCategory.Other, FindingSeverity.Low, "TEXT-CANON [test]: x", null, suggestedFix: null, sourceRuleVersion: ProseTextVerifier.RuleVersion);
        Assert.That(verifier.ListFindings("gridgame", "crawl-prologue").Select(f => f.FilePath),
            Has.Member("text:convergence/crawl-prologue#v1"));

        Assert.That(await verifier.SetOutcomeNodesAsync("gridgame", ["joined"]), Is.EqualTo(new[] { "joined" }));
        Assert.That(await verifier.GetOutcomeNodesAsync("convergence"), Is.EqualTo(new[] { "joined" }));
    }

    // ── import, export, create, rename ─────────────────────────────────────

    [TestCase(null)]
    [TestCase("gridgame")]
    [TestCase("convergence")]
    public async Task An_import_of_an_old_file_updates_the_renamed_universe_and_keeps_its_name(string? slug)
    {
        var id = await SeedAsync("convergence", "Convergence");
        var result = await interchange.ImportAsync(OldFile(), slug);

        Assert.That(result.Success, Is.True, string.Join("; ", result.Errors));
        Assert.That(result.UniverseCreated, Is.False);
        Assert.That(result.UniverseSlug, Is.EqualTo("convergence"));
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var row = db.Universes.Single(u => u.Slug == "convergence" || u.Slug == "gridgame");
            Assert.That((row.Id, row.Slug, row.Name), Is.EqualTo((id, "convergence", "Convergence")));
            Assert.That(db.Entities.IgnoreQueryFilters().Single(e => e.Slug == "class-lich").UniverseId, Is.EqualTo(id));
        }
        Assert.That(await outbox.DrainAsync("convergence"), Has.Count.EqualTo(1));

        var exported = JsonDocument.Parse(await interchange.ExportAsync("gridgame")).RootElement.GetProperty("universe");
        Assert.That(exported.GetProperty("id").GetString(), Is.EqualTo("convergence"));
        Assert.That(exported.GetProperty("name").GetString(), Is.EqualTo("Convergence"));
    }

    [Test]
    public async Task Before_the_rename_an_import_and_export_keep_the_old_slug_and_name()
    {
        var id = await SeedAsync("gridgame", "GridGame");
        var result = await interchange.ImportAsync(OldFile());
        Assert.That(result.Success, Is.True, string.Join("; ", result.Errors));
        Assert.That(result.UniverseSlug, Is.EqualTo("gridgame"));

        // The universe is then renamed: the block stored above still has the old name, and must not be exported.
        var before = JsonDocument.Parse(await interchange.ExportAsync("gridgame")).RootElement.GetProperty("universe");
        Assert.That(before.GetProperty("name").GetString(), Is.EqualTo("GridGame"));
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var row = db.Universes.Single(u => u.Id == id);
            row.Slug = "convergence";
            row.Name = "Convergence";
            await db.SaveChangesAsync();
        }
        var after = JsonDocument.Parse(await interchange.ExportAsync("convergence")).RootElement.GetProperty("universe");
        Assert.That(after.GetProperty("id").GetString(), Is.EqualTo("convergence"));
        Assert.That(after.GetProperty("name").GetString(), Is.EqualTo("Convergence"));
    }

    [Test]
    public async Task No_universe_is_created_or_renamed_under_a_retired_slug()
    {
        var import = await interchange.ImportAsync(OldFile());
        Assert.That(import.Success, Is.False);
        Assert.That(import.Errors.Single(), Does.Contain("retired slug"));

        await SeedAsync("other", "Other");
        await using var services = new ServiceCollection().AddSingleton(dbFactory).BuildServiceProvider();
        Assert.That(await CreateUniverseCli.RunAsync(["--slug", "GridGame", "--name", "G"], services), Is.EqualTo(1));
        Assert.That(await RenameUniverseCli.RunAsync(["--slug", "other", "--new-slug", "gridgame", "--new-name", "G"], services), Is.EqualTo(1));

        await using var db = await dbFactory.CreateDbContextAsync();
        Assert.That(db.Universes.Any(u => u.Slug.ToLower() == "gridgame"), Is.False);
    }
}
