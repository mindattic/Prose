using System.Globalization;
using Microsoft.Data.Sqlite;
using Prose.Core.Interfaces;

namespace Prose.Core.Services;

/// <summary>
/// Reads and searches Prose's durable log: the <c>MindAttic_Log</c> table that MindAttic.Log 4.0.0's
/// SQLite sink writes into each app's standalone <c>MindAttic.Log.db</c> under Vault's shared
/// Logging root (Prose.Hub and Prose.Mcp, see their Program.cs). Supports filtering by time range,
/// severity level, and free-text search. MindAttic.Log itself has no search API (that lives in
/// MindAttic.Log.Reader), so the table is queried directly, read-only (PRS-T1455; before this it
/// parsed Serilog's log-*.txt files).
/// </summary>
public class LoggingService
{
    /// <summary>MindAttic.Log's <c>LogSchema.TableName</c>; Prose.Core does not reference the package.</summary>
    internal const string TableName = "MindAttic_Log";

    /// <summary>The MindAttic.Log applications whose databases Prose searches.</summary>
    internal static readonly string[] Applications = ["Prose.Hub", "Prose.Mcp"];

    private readonly IReadOnlyList<string> dbPaths;

    // IPathProvider stays in the signature so the DI registration and every caller are unchanged;
    // the log no longer lives under the data root.
    public LoggingService(IPathProvider paths)
        : this(Applications.Select(app => MindAttic.Vault.Paths.VaultPaths.LoggingDbPath(app)))
    {
    }

    /// <summary>Search the given MindAttic.Log databases instead of Prose's own (tests).</summary>
    internal LoggingService(IEnumerable<string> dbPaths)
    {
        this.dbPaths = dbPaths.ToList();
    }

    /// <summary>The MindAttic.Log databases this service reads.</summary>
    public IReadOnlyList<string> DatabasePaths => dbPaths;

    /// <summary>
    /// Search log entries across every Prose app's MindAttic.Log database, newest first.
    /// </summary>
    public List<LogEntry> Search(LogSearchRequest request)
    {
        var cutoff = request.Since ?? DateTime.Now.AddDays(-1);
        var minRank = request.MinSeverity != null ? GetSeverityRank(request.MinSeverity) : 0;
        var max = Math.Max(0, request.MaxResults);
        var results = new List<LogEntry>();
        if (max == 0) return results;

        foreach (var db in dbPaths)
        {
            try
            {
                WithDatabase(db, connection =>
                {
                    using var cmd = connection.CreateCommand();
                    var sql = $"SELECT TimestampUtc, Level, Message, Exception FROM {TableName} " +
                              "WHERE TimestampUtc >= $since AND Level >= $minLevel";
                    cmd.Parameters.AddWithValue("$since", ToStored(cutoff));
                    cmd.Parameters.AddWithValue("$minLevel", minRank);
                    if (!string.IsNullOrWhiteSpace(request.SearchText))
                    {
                        // SQLite LIKE is case-insensitive for ASCII, matching the old OrdinalIgnoreCase.
                        sql += " AND (Message LIKE $pattern ESCAPE '\\' OR Exception LIKE $pattern ESCAPE '\\')";
                        cmd.Parameters.AddWithValue("$pattern", "%" + EscapeLike(request.SearchText) + "%");
                    }
                    sql += " ORDER BY TimestampUtc DESC LIMIT $max";
                    cmd.Parameters.AddWithValue("$max", max);
                    cmd.CommandText = sql;

                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        results.Add(new LogEntry
                        {
                            Timestamp = FromStored(reader.GetString(0)),
                            Level = LevelName(reader.GetInt32(1)),
                            Message = reader.GetString(2),
                            Exception = reader.IsDBNull(3) ? null : reader.GetString(3),
                        });
                    }
                });
            }
            catch (Exception ex) { Serilog.Log.Warning(ex, "Skipping unreadable log database {DbPath}", db); }
        }

        return results.OrderByDescending(e => e.Timestamp).Take(max).ToList();
    }

    /// <summary>Local dates that have at least one log entry, newest first.</summary>
    public List<DateTime> GetAvailableDates()
    {
        var dates = new HashSet<DateTime>();
        foreach (var db in dbPaths)
        {
            try
            {
                WithDatabase(db, connection =>
                {
                    using var range = connection.CreateCommand();
                    range.CommandText = $"SELECT MIN(TimestampUtc), MAX(TimestampUtc) FROM {TableName}";
                    using var reader = range.ExecuteReader();
                    if (!reader.Read() || reader.IsDBNull(0)) return;
                    var first = FromStored(reader.GetString(0)).Date;
                    var last = FromStored(reader.GetString(1)).Date;
                    reader.Close();

                    // Retention keeps a week or so, so probing each day on the timestamp index is cheap.
                    using var probe = connection.CreateCommand();
                    probe.CommandText = $"SELECT EXISTS(SELECT 1 FROM {TableName} WHERE TimestampUtc >= $from AND TimestampUtc < $to)";
                    var from = probe.Parameters.Add("$from", SqliteType.Text);
                    var to = probe.Parameters.Add("$to", SqliteType.Text);
                    for (var day = last; day >= first; day = day.AddDays(-1))
                    {
                        if (dates.Contains(day)) continue;
                        from.Value = ToStored(day);
                        to.Value = ToStored(day.AddDays(1));
                        if (Convert.ToInt64(probe.ExecuteScalar(), CultureInfo.InvariantCulture) != 0)
                            dates.Add(day);
                    }
                });
            }
            catch (Exception ex) { Serilog.Log.Warning(ex, "Skipping unreadable log database {DbPath}", db); }
        }

        return dates.OrderByDescending(d => d).ToList();
    }

    /// <summary>
    /// Approximate stored size of one local day's log entries: the summed length of their text
    /// columns (there is no longer one file per day to measure).
    /// </summary>
    public long GetLogSizeBytes(DateTime date)
    {
        long total = 0;
        foreach (var db in dbPaths)
        {
            try
            {
                WithDatabase(db, connection =>
                {
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText =
                        "SELECT COALESCE(SUM(length(TimestampUtc) + length(Message) + COALESCE(length(MessageTemplate), 0) " +
                        "+ COALESCE(length(Exception), 0) + COALESCE(length(PropertiesJson), 0) + COALESCE(length(Category), 0)), 0) " +
                        $"FROM {TableName} WHERE TimestampUtc >= $from AND TimestampUtc < $to";
                    cmd.Parameters.AddWithValue("$from", ToStored(date.Date));
                    cmd.Parameters.AddWithValue("$to", ToStored(date.Date.AddDays(1)));
                    total += Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
                });
            }
            catch (Exception ex) { Serilog.Log.Warning(ex, "Skipping unreadable log database {DbPath}", db); }
        }
        return total;
    }

    /// <summary>
    /// Opens <paramref name="dbPath"/> read-only (never creating it) and runs <paramref name="action"/>;
    /// a missing file, or a database with no MindAttic_Log table yet, is skipped silently.
    /// </summary>
    private static void WithDatabase(string dbPath, Action<SqliteConnection> action)
    {
        if (!File.Exists(dbPath)) return;
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            // No pooled handle left holding the file (the sink prunes and vacuums it).
            Pooling = false,
        }.ToString();
        using var connection = new SqliteConnection(cs);
        connection.Open();

        using (var exists = connection.CreateCommand())
        {
            exists.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name";
            exists.Parameters.AddWithValue("$name", TableName);
            if (exists.ExecuteScalar() == null) return;
        }

        action(connection);
    }

    // The sink stores evt.Timestamp.UtcDateTime.ToString("o"), so a UTC round-trip string compares
    // correctly as text. Request dates are local (DateTime.Now-based), as LogEntry.Timestamp is.
    internal static string ToStored(DateTime local) =>
        local.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);

    private static DateTime FromStored(string stored) =>
        DateTime.Parse(stored, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToLocalTime();

    private static string EscapeLike(string text) =>
        text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    // MindAttic.Log's LogSeverity: Verbose 0 .. Fatal 5 (Serilog's LogEventLevel order).
    private static string LevelName(int level) => level switch
    {
        0 => "Verbose",
        1 => "Debug",
        2 => "Information",
        3 => "Warning",
        4 => "Error",
        5 => "Fatal",
        _ => level.ToString(CultureInfo.InvariantCulture),
    };

    // Case-insensitive, and the short forms too: "--level warning" ranked 0 and the minimum
    // severity filter stopped filtering anything.
    private static int GetSeverityRank(string? level) => level?.Trim().ToLowerInvariant() switch
    {
        "verbose" or "vrb" => 0,
        "debug" or "dbg" => 1,
        "information" or "info" or "inf" => 2,
        "warning" or "warn" or "wrn" => 3,
        "error" or "err" => 4,
        "fatal" or "ftl" => 5,
        _ => 0,
    };
}

public class LogEntry
{
    public DateTime Timestamp { get; set; }
    public string Level { get; set; } = "";
    public string Message { get; set; } = "";
    public string? Exception { get; set; }
}

public class LogSearchRequest
{
    public DateTime? Since { get; set; }
    public string? MinSeverity { get; set; }
    public string? SearchText { get; set; }
    public int MaxResults { get; set; } = 500;
}
