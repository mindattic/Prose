namespace Prose.UnitTests;

using Microsoft.Data.Sqlite;
using MindAttic.Log.Schema;
using Prose.Core.Services;

/// <summary>
/// LoggingService reads the MindAttic_Log table MindAttic.Log 4.0.0's SQLite sink writes
/// (PRS-T1455). Each test seeds its own throwaway MindAttic.Log.db with the package's own DDL and
/// rows in the sink's storage form (UTC round-trip text timestamp, integer level 0-5).
/// </summary>
[TestFixture]
public class LoggingServiceTests
{
    private string tempDir = null!;
    private string dbPath = null!;
    private LoggingService svc = null!;

    [SetUp]
    public void Setup()
    {
        tempDir = Path.Combine(Path.GetTempPath(), "ss_log_test_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tempDir);
        dbPath = Path.Combine(tempDir, "MindAttic.Log.db");
        svc = new LoggingService([dbPath]);
    }

    [TearDown]
    public void Teardown()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, true);
    }

    private void InsertRows(params (DateTime Local, int Level, string Message, string? Exception)[] rows) =>
        InsertRowsInto(dbPath, rows);

    private static void InsertRowsInto(string path, params (DateTime Local, int Level, string Message, string? Exception)[] rows)
    {
        using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        connection.Open();
        using (var create = connection.CreateCommand())
        {
            create.CommandText = LogSchema.CreateTableSqlite;
            create.ExecuteNonQuery();
        }
        foreach (var row in rows)
        {
            using var insert = connection.CreateCommand();
            insert.CommandText = $"INSERT INTO {LogSchema.TableName} (TimestampUtc, Level, Application, Message, Exception) " +
                                 "VALUES ($ts, $level, 'Prose.Hub', $message, $exception)";
            insert.Parameters.AddWithValue("$ts", row.Local.ToUniversalTime().ToString("o"));
            insert.Parameters.AddWithValue("$level", row.Level);
            insert.Parameters.AddWithValue("$message", row.Message);
            insert.Parameters.AddWithValue("$exception", (object?)row.Exception ?? DBNull.Value);
            insert.ExecuteNonQuery();
        }
    }

    private static DateTime At(int second, int day = 5) => new(2026, 4, day, 14, 30, second, DateTimeKind.Local);

    // ── Search ──────────────────────────────────────────────

    [Test]
    public void Search_NoDatabase_ReturnsEmpty()
    {
        var results = svc.Search(new LogSearchRequest { Since = DateTime.Now.AddDays(-1) });
        Assert.That(results, Is.Empty);
        Assert.That(File.Exists(dbPath), Is.False, "a read must never create the database");
    }

    [Test]
    public void Search_DatabaseWithoutTable_ReturnsEmpty()
    {
        using (var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            connection.Open();
            using var create = connection.CreateCommand();
            create.CommandText = "CREATE TABLE SomeOtherTable (Id INTEGER PRIMARY KEY);";
            create.ExecuteNonQuery();
        }

        var results = svc.Search(new LogSearchRequest { Since = new DateTime(2000, 1, 1) });
        Assert.That(results, Is.Empty);
    }

    [Test]
    public void Search_ReadsRowsNewestFirst()
    {
        InsertRows((At(22), 2, "Application started", null), (At(23), 3, "Slow query detected", null));

        var results = svc.Search(new LogSearchRequest
        {
            Since = new DateTime(2026, 4, 5, 0, 0, 0),
            MaxResults = 100
        });

        Assert.That(results, Has.Count.EqualTo(2));
        Assert.That(results[0].Level, Is.EqualTo("Warning")); // newest first
        Assert.That(results[1].Level, Is.EqualTo("Information"));
        Assert.That(results[0].Timestamp, Is.EqualTo(At(23)), "timestamps come back in local time");
    }

    [Test]
    public void Search_ExcludesEntriesBeforeSince()
    {
        InsertRows((At(22, day: 4), 2, "Yesterday", null), (At(22), 2, "Today", null));

        var results = svc.Search(new LogSearchRequest { Since = new DateTime(2026, 4, 5, 0, 0, 0) });

        Assert.That(results.Select(r => r.Message), Is.EqualTo(new[] { "Today" }));
    }

    [Test]
    public void Search_FiltersBySeverity()
    {
        InsertRows((At(22), 2, "Info message", null), (At(23), 4, "Error message", null), (At(24), 3, "Warning message", null));

        var results = svc.Search(new LogSearchRequest
        {
            Since = new DateTime(2026, 4, 5, 0, 0, 0),
            MinSeverity = "Warning",
            MaxResults = 100
        });

        Assert.That(results, Has.Count.EqualTo(2));
        Assert.That(results.All(r => r.Level is "Warning" or "Error"), Is.True);
    }

    [Test]
    public void Search_FiltersBySeverity_ShortForm()
    {
        InsertRows((At(22), 2, "Info message", null), (At(23), 4, "Error message", null));

        var results = svc.Search(new LogSearchRequest { Since = new DateTime(2026, 4, 5), MinSeverity = "err" });

        Assert.That(results.Select(r => r.Level), Is.EqualTo(new[] { "Error" }));
    }

    [Test]
    public void Search_FiltersBySearchText_CaseInsensitive()
    {
        InsertRows((At(22), 2, "Application started", null), (At(23), 2, "Database connected", null));

        var results = svc.Search(new LogSearchRequest
        {
            Since = new DateTime(2026, 4, 5, 0, 0, 0),
            SearchText = "database",
            MaxResults = 100
        });

        Assert.That(results, Has.Count.EqualTo(1));
        Assert.That(results[0].Message, Does.Contain("Database"));
    }

    [Test]
    public void Search_SearchTextMatchesException()
    {
        InsertRows((At(22), 4, "Something failed", "System.Exception: Bad things\n   at Foo.Bar()"), (At(23), 2, "Recovered", null));

        var results = svc.Search(new LogSearchRequest { Since = new DateTime(2026, 4, 5), SearchText = "Foo.Bar" });

        Assert.That(results, Has.Count.EqualTo(1));
        Assert.That(results[0].Level, Is.EqualTo("Error"));
        Assert.That(results[0].Exception, Does.Contain("System.Exception"));
    }

    [Test]
    public void Search_SearchTextWildcardsAreLiteral()
    {
        InsertRows((At(22), 2, "100% done", null), (At(23), 2, "100 done", null));

        var results = svc.Search(new LogSearchRequest { Since = new DateTime(2026, 4, 5), SearchText = "100%" });

        Assert.That(results.Select(r => r.Message), Is.EqualTo(new[] { "100% done" }));
    }

    [Test]
    public void Search_RespectsMaxResults()
    {
        InsertRows(Enumerable.Range(0, 50).Select(i => (At(i), 2, $"Message {i}", (string?)null)).ToArray());

        var results = svc.Search(new LogSearchRequest
        {
            Since = new DateTime(2026, 4, 5, 0, 0, 0),
            MaxResults = 10
        });

        Assert.That(results, Has.Count.EqualTo(10));
        Assert.That(results[0].Message, Is.EqualTo("Message 49"));
    }

    [Test]
    public void Search_MergesEveryDatabaseNewestFirst()
    {
        var otherDb = Path.Combine(tempDir, "Mcp.MindAttic.Log.db");
        InsertRows((At(22), 2, "Hub early", null), (At(24), 2, "Hub late", null));
        InsertRowsInto(otherDb, (At(23), 2, "Mcp middle", null));
        var both = new LoggingService([dbPath, otherDb]);

        var results = both.Search(new LogSearchRequest { Since = new DateTime(2026, 4, 5) });

        Assert.That(results.Select(r => r.Message), Is.EqualTo(new[] { "Hub late", "Mcp middle", "Hub early" }));
    }

    // ── Level names ─────────────────────────────────────────

    [TestCase(0, "Verbose")]
    [TestCase(1, "Debug")]
    [TestCase(2, "Information")]
    [TestCase(3, "Warning")]
    [TestCase(4, "Error")]
    [TestCase(5, "Fatal")]
    public void Search_MapsStoredLevelToName(int level, string expected)
    {
        InsertRows((At(22), level, "Test message", null));

        var results = svc.Search(new LogSearchRequest
        {
            Since = new DateTime(2026, 4, 5, 0, 0, 0),
            MaxResults = 100
        });

        Assert.That(results, Has.Count.EqualTo(1));
        Assert.That(results[0].Level, Is.EqualTo(expected));
    }

    // ── GetAvailableDates ───────────────────────────────────

    [Test]
    public void GetAvailableDates_ReturnsCorrectDates()
    {
        InsertRows((At(22, day: 5), 2, "test", null), (At(22, day: 4), 2, "test", null), (At(22, day: 2), 2, "test", null));

        var dates = svc.GetAvailableDates();
        Assert.That(dates, Is.EqualTo(new[] { new DateTime(2026, 4, 5), new DateTime(2026, 4, 4), new DateTime(2026, 4, 2) }));
    }

    [Test]
    public void GetAvailableDates_NoDatabase_ReturnsEmpty()
    {
        Assert.That(svc.GetAvailableDates(), Is.Empty);
    }

    // ── GetLogSizeBytes ─────────────────────────────────────

    [Test]
    public void GetLogSizeBytes_DayWithEntries_ReturnsSize()
    {
        InsertRows((At(22), 2, "test", null));
        var size = svc.GetLogSizeBytes(new DateTime(2026, 4, 5));
        Assert.That(size, Is.GreaterThan(0));
    }

    [Test]
    public void GetLogSizeBytes_DayWithoutEntries_ReturnsZero()
    {
        InsertRows((At(22), 2, "test", null));
        var size = svc.GetLogSizeBytes(new DateTime(2099, 1, 1));
        Assert.That(size, Is.EqualTo(0));
    }
}
