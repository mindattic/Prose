using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Prose.Cli;
using Prose.Core.Data;
using Prose.Core.Data.Entities;
using Prose.Core.Services;

namespace Prose.UnitTests;

/// <summary>
/// PRS-T1728: <c>--rename-universe</c> changes the universe row in place and moves what names it by slug (text findings
/// with their dedup key, the interchange settings, the default universe) in one transaction, leaves everything else
/// alone, and rolls all of it back on a dry run or on any difference it did not plan. SQL Server's locks and history
/// tables are not covered here (SQLite has neither).
/// </summary>
[TestFixture]
[NonParallelizable] // UniverseScope is static
public class RenameUniverseCliTests
{
    private string tempRoot = "";
    private TestPathProviderWithRoot paths = null!;
    private IDbContextFactory<ProseDbContext> dbFactory = null!;
    private ServiceProvider services = null!;
    private FindingsService findings = null!;
    private IUniverseContext? scopeBefore;

    [SetUp]
    public void SetUp()
    {
        scopeBefore = UniverseScope.Current;
        UniverseScope.Current = null;
        tempRoot = Path.Combine(Path.GetTempPath(), "ss-rename-universe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        paths = new TestPathProviderWithRoot(tempRoot);
        dbFactory = TestDbFactory.For(paths, "rename-universe");
        services = new ServiceCollection().AddSingleton(dbFactory).BuildServiceProvider();
        findings = new FindingsService(dbFactory, paths);
    }

    [TearDown]
    public void TearDown()
    {
        UniverseScope.Current = scopeBefore;
        services.Dispose();
        TestDbFactory.Reset(paths);
        try { Directory.Delete(tempRoot, recursive: true); } catch { /* best-effort cleanup */ }
    }

    // ── a universe to rename ───────────────────────────────────────────────

    private async Task<Guid> SeedUniverseAsync(string slug, string name)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var row = new Universe { Id = Guid.CreateVersion7(), Slug = slug, Name = name, Theme = "old-theme", WorldFacts = "- a fact" };
        db.Universes.Add(row);
        await db.SaveChangesAsync();
        return row.Id;
    }

    private void SeedFinding(string path, string summary) =>
        findings.Upsert(path, null, FindingCategory.Other, FindingSeverity.Low, summary, null, null, ProseTextVerifier.RuleVersion);

    /// <summary>The universe with two linked entities, a draft text, two findings, both settings blocks, the shared
    /// default, and an outbox notice under its slug.</summary>
    private async Task<Guid> SeedAsync(string slug = "gridgame", string name = "GridGame")
    {
        var id = await SeedUniverseAsync(slug, name);
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            var lich = new Entity { UniverseId = id, EntityType = "class", Slug = "lich", Name = "Lich" };
            var tower = new Entity { UniverseId = id, EntityType = "place", Slug = "tower", Name = "Tower" };
            db.Entities.AddRange(lich, tower);
            db.Records.Add(new Record { EntityId = lich.Id, Json = $$"""{"id":"lich","summary":"From {{name}}, see {{slug}}"}""" });
            db.Edges.Add(new Edge { UniverseId = id, SourceId = lich.Id, TargetId = tower.Id, RelationType = "lives-in" });
            db.Settings.AddRange(
                new Setting { Key = "interchange.universe_source", UniverseId = id, Json = $$"""{"id":"{{slug}}","name":"{{name}}","logline":"{{name}} is dark"}""" },
                new Setting { Key = "interchange.source", UniverseId = id, Json = $$$"""{"consumer":"{{{slug}}}","build":"7","universe":{"id":"{{{slug}}}","name":"{{{name}}}"}}""" },
                new Setting { Key = "current_universe", UniverseId = Universe.SharedId, Json = JsonSerializer.Serialize(slug) });
            await db.SaveChangesAsync();
        }
        await new OutboxService(dbFactory).EnqueueAsync(slug, "hello", "a notice");
        var draft = await new ProseTextService(dbFactory).DraftAsync(slug, JsonSerializer.Serialize(new
        {
            id = "crawl-prologue", universe = slug, kind = "crawl", key = "crawl:prologue",
            about = Array.Empty<string>(), speakers = Array.Empty<string>(),
            payload = new { title = "Prologue", paragraphs = new[] { "The city sleeps." } },
        }), "agent");
        Assert.That(draft.Success, Is.True, string.Join("; ", draft.Errors));
        SeedFinding($"text:{slug}/crawl-prologue#v1", "TEXT-CANON [a]: x");
        SeedFinding($"text:{slug}/crawl-prologue", "TEXT-CANON [b]: y");
        return id;
    }

    /// <summary>Everything a rename may touch or must not, as text.</summary>
    private async Task<string> DumpAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return JsonSerializer.Serialize(new object[]
        {
            await db.Universes.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
            await db.Entities.IgnoreQueryFilters().AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
            await db.Records.IgnoreQueryFilters().AsNoTracking().OrderBy(x => x.EntityId).ToListAsync(),
            await db.Edges.IgnoreQueryFilters().AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
            await db.Settings.IgnoreQueryFilters().AsNoTracking().OrderBy(x => x.Key).ToListAsync(),
            await db.Findings.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
            await db.OutboxEvents.AsNoTracking().OrderBy(x => x.Id).ToListAsync(),
        });
    }

    private async Task<List<string>> FindingPathsAsync()
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.Findings.OrderBy(f => f.Id).Select(f => f.FilePath).ToListAsync();
    }

    private Task<int> RenameAsync(string from, string to, string name, params string[] more) =>
        RenameUniverseCli.RunAsync(["--rename-universe", "--slug", from, "--new-slug", to, "--new-name", name, .. more], services);

    // ── the rename ─────────────────────────────────────────────────────────

    [Test]
    public async Task A_rename_moves_what_names_the_universe_and_nothing_else()
    {
        var id = await SeedAsync();
        Assert.That(await RenameAsync("gridgame", "convergence", "Convergence", "--new-theme", "convergence"), Is.EqualTo(0));

        await using var db = await dbFactory.CreateDbContextAsync();
        var row = db.Universes.Single(u => u.Id == id);
        Assert.That((row.Slug, row.Name, row.Theme, row.WorldFacts), Is.EqualTo(("convergence", "Convergence", "convergence", "- a fact")));
        Assert.That(await FindingPathsAsync(), Is.EqualTo(new[] { "text:convergence/crawl-prologue#v1", "text:convergence/crawl-prologue" }));

        string Json(string key) => db.Settings.IgnoreQueryFilters().Single(s => s.Key == key).Json;
        Assert.That(Json("interchange.universe_source"), Is.EqualTo("""{"id":"convergence","name":"Convergence","logline":"GridGame is dark"}"""));
        Assert.That(Json("interchange.source"), Is.EqualTo("""{"consumer":"gridgame","build":"7","universe":{"id":"convergence","name":"Convergence"}}"""),
            "the consumer is an outside app's id, as in OutboxEvents");
        Assert.That(Json("current_universe"), Is.EqualTo("\"convergence\""));

        Assert.That(db.OutboxEvents.Single().Consumer, Is.EqualTo("gridgame"));
        Assert.That(db.Records.IgnoreQueryFilters().Any(r => r.Json.Contains("From GridGame, see gridgame")), Is.True);
        var text = await new ProseTextService(dbFactory).GetRecordAsync("convergence", "crawl-prologue");
        Assert.That(text!.Versions.Single().Status, Is.EqualTo(ProseTextService.Status.Draft));
    }

    [Test]
    public async Task A_moved_finding_is_found_again_and_keeps_the_authors_ruling()
    {
        await SeedAsync();
        await using (var db = await dbFactory.CreateDbContextAsync())
            await db.Findings.ExecuteUpdateAsync(s => s.SetProperty(f => f.Status, "Dismissed"));
        Assert.That(await RenameAsync("gridgame", "convergence", "Convergence"), Is.EqualTo(0));

        SeedFinding("text:convergence/crawl-prologue#v1", "TEXT-CANON [a]: x"); // the verifier finds it again
        await using var after = await dbFactory.CreateDbContextAsync();
        Assert.That(after.Findings.Count(), Is.EqualTo(2), "not filed a second time");
        Assert.That(after.Findings.All(f => f.Status == "Dismissed"), Is.True);
    }

    [Test]
    public async Task Only_the_exact_slug_prefix_moves()
    {
        await SeedUniverseAsync("grid_game", "Grid");
        SeedFinding("text:grid_game/a", "TEXT-X: mine");
        SeedFinding("text:gridXgame/a", "TEXT-X: '_' is a LIKE wildcard");
        SeedFinding("text:grid_game2/a", "TEXT-X: longer slug");
        SeedFinding("node:text:grid_game/a", "TEXT-X: not a text path");

        Assert.That(await RenameAsync("grid_game", "other", "Other"), Is.EqualTo(0));
        Assert.That(await FindingPathsAsync(), Is.EqualTo(new[] { "text:other/a", "text:gridXgame/a", "text:grid_game2/a", "node:text:grid_game/a" }));
    }

    [Test]
    public async Task A_rename_that_only_changes_case_works()
    {
        var id = await SeedAsync("MyWorld", "My World");
        Assert.That(await RenameAsync("myworld", "myworld", "My World"), Is.EqualTo(0));
        await using var db = await dbFactory.CreateDbContextAsync();
        Assert.That(db.Universes.Single(u => u.Id == id).Slug, Is.EqualTo("myworld"));
        Assert.That(await FindingPathsAsync(), Has.All.StartsWith("text:myworld/"));
    }

    [TestCase("gridgame", "convergence", TestName = "A_second_run_has_nothing_to_do(retired slug)")]
    [TestCase("first", "second", TestName = "A_second_run_has_nothing_to_do(plain slug)")]
    public async Task A_second_run_has_nothing_to_do(string from, string to)
    {
        await SeedAsync(from, "First");
        Assert.That(await RenameAsync(from, to, "Second"), Is.EqualTo(0));
        var done = await DumpAsync();
        Assert.That(await RenameAsync(from, to, "Second"), Is.EqualTo(0));
        Assert.That(await DumpAsync(), Is.EqualTo(done));
    }

    // ── rolled back or refused: nothing changes ────────────────────────────

    [Test]
    public async Task A_dry_run_changes_nothing()
    {
        await SeedAsync();
        var before = await DumpAsync();
        Assert.That(await RenameAsync("gridgame", "convergence", "Convergence", "--dry-run"), Is.EqualTo(0));
        Assert.That(await DumpAsync(), Is.EqualTo(before));
    }

    [TestCase("DELETE FROM Edges")]
    [TestCase("DELETE FROM Records WHERE EntityId IN (SELECT Id FROM Entities WHERE EntityType = 'class')")]
    [TestCase("UPDATE Entities SET Name = 'Changed' WHERE Slug = 'lich'")]
    [TestCase("UPDATE Records SET Json = replace(Json, '\"status\":\"draft\"', '\"status\":\"approved\"')")]
    [TestCase("UPDATE Findings SET FilePath = 'text:gridgame/crawl-prologue' WHERE FilePath = 'text:convergence/crawl-prologue'")]
    [TestCase("UPDATE Settings SET Json = '{}' WHERE Key = 'interchange.source'")]
    [TestCase("UPDATE Universe SET WorldFacts = NULL")]
    public async Task Any_unplanned_change_rolls_everything_back(string change)
    {
        await SeedAsync();
        var before = await DumpAsync();
        var touched = 0;
        var exit = await RenameUniverseCli.RenameAsync(["--slug", "gridgame", "--new-slug", "convergence", "--new-name", "Convergence"],
            services, async db => touched = await db.Database.ExecuteSqlRawAsync(change.Replace("{", "{{").Replace("}", "}}")));

        Assert.That(touched, Is.GreaterThan(0), "the change itself must hit a row");
        Assert.That(exit, Is.EqualTo(3));
        Assert.That(await DumpAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task A_taken_slug_a_retired_slug_and_an_unknown_universe_are_refused()
    {
        await SeedAsync("first", "First");
        await SeedUniverseAsync("Taken", "Taken");
        var before = await DumpAsync();
        Assert.That(await RenameAsync("first", "taken", "X"), Is.EqualTo(1), "taken, in another case");
        Assert.That(await RenameAsync("first", "GridGame", "X"), Is.EqualTo(1), "retired");
        Assert.That(await RenameAsync("nope", "free", "X"), Is.EqualTo(1), "unknown");
        Assert.That(await DumpAsync(), Is.EqualTo(before));
    }

    [Test]
    public async Task A_finding_already_filed_under_the_new_slug_refuses_the_rename()
    {
        await SeedAsync();
        SeedFinding("text:convergence/crawl-prologue#v1", "TEXT-CANON [a]: x");
        var before = await DumpAsync();
        Assert.That(await RenameAsync("gridgame", "convergence", "Convergence"), Is.EqualTo(1));
        Assert.That(await DumpAsync(), Is.EqualTo(before));
    }

    [TestCase("--dryrun")]
    [TestCase("--new-theme")]
    [TestCase("--new-theme", "--dry-run")]
    [TestCase("--time-limit", "0")]
    [TestCase("--slug", "again")]
    public async Task Bad_arguments_change_nothing(params string[] more)
    {
        await SeedAsync();
        var before = await DumpAsync();
        Assert.That(await RenameAsync("gridgame", "convergence", "Convergence", more), Is.EqualTo(2));
        Assert.That(await RenameAsync("gridgame", "con/vergence", "Convergence"), Is.EqualTo(2));
        Assert.That(await DumpAsync(), Is.EqualTo(before));
    }
}
