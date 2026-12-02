using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Prose.Core.Services;

/// <summary>
/// Groups engine errors into distinct faults, read straight from the MindAttic_Log tables through
/// <see cref="LoggingService"/>. Nothing is stored: the counts and last-seen times are recomputed
/// on every read.
///
/// <para><b>Why grouping matters.</b> One broken code path produces hundreds of identical log
/// lines. Reading the log gives you volume; what you want is the handful of distinct faults, each
/// with how often and how recently it happened. Grouping is what turns "2,000 lines since Tuesday"
/// into "four things are broken".</para>
///
/// <para>This used to be LogIssueService, which also kept a triage queue in the LogIssues table.
/// That table was dropped once logging moved to MindAttic.Log 4.0.0 (PRS-T1456); the grouping
/// rules are what remained worth keeping.</para>
/// </summary>
public class LogFaultService(LoggingService logs)
{
    /// <summary>How far back an unbounded grouping looks by default.</summary>
    public const int DefaultWindowDays = 14;

    // ── Signature ───────────────────────────────────────────────────────────

    // Order matters: GUIDs before the generic number rule, or a GUID's digits get eaten first and
    // two different GUIDs stop collapsing to the same template.
    private static readonly (Regex Re, string Token)[] Normalisers =
    [
        (new Regex(@"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.Compiled), "{guid}"),
        (new Regex(@"\b[0-9a-fA-F]{32}\b", RegexOptions.Compiled), "{guid}"),
        (new Regex(@"[A-Za-z]:\\[^\s""']+", RegexOptions.Compiled), "{path}"),
        // Opaque identifiers that are not GUIDs: Blazor circuit ids, tokens, base64 hashes.
        // Found against the real logs 2026-09-12 — the single most common error in this corpus is
        // "Unhandled exception in circuit 'z-OMai2TwVd_wLJLaAS2uIV2yYw0tMfznr7d7PZKC9A'", and
        // without this rule each circuit id made its own "distinct fault", which is precisely the
        // fragmentation this service exists to prevent. Requires a digit so ordinary long words
        // and namespaced type names (Prose.Core.Services.SomethingVeryLong) are left alone.
        (new Regex(@"(?=[A-Za-z0-9_+/=-]*\d)[A-Za-z0-9_+/=-]{16,}", RegexOptions.Compiled), "{id}"),
        (new Regex(@"\b\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(\.\d+)?\b", RegexOptions.Compiled), "{time}"),
        // NOT \b\d+\b: there is no word boundary between a digit and a letter, so that pattern
        // silently fails on the most common shape in these logs — "failed after 812ms" kept its
        // timing and every occurrence became its own fault. The lookbehind instead means "a number
        // that does not continue an identifier", so 812ms normalises while SHA256 and UTF8 do not
        // lose their digits and collapse into each other. The digit in the lookbehind matters as
        // much as the letter: excluding only letters still matched "56" inside SHA256.
        (new Regex(@"(?<![A-Za-z0-9])\d+(\.\d+)?", RegexOptions.Compiled), "{n}"),
    ];

    /// <summary>
    /// Collapses one message to its template, so the same fault about different data is one fault.
    /// "Beat 41f2… failed after 812ms" and "Beat 9c07… failed after 47ms" both become
    /// "Beat {guid} failed after {n}ms".
    /// </summary>
    public static string Normalise(string message)
    {
        var s = message ?? "";
        foreach (var (re, token) in Normalisers) s = re.Replace(s, token);
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    /// <summary>Stable short hash of (level, normalised message, exception type). Short enough to
    /// type on the command line, long enough not to collide in a personal corpus.</summary>
    public static string SignatureOf(LogEntry entry)
    {
        var exceptionType = "";
        if (!string.IsNullOrWhiteSpace(entry.Exception))
        {
            // The exception block starts with "Namespace.TypeName: message". The same field can
            // also hold the continuation lines of a multi-line MESSAGE ("tokens=81234"), and
            // hashing those raw gave every occurrence its own signature — so only a line that
            // actually names an exception type counts.
            var firstLine = entry.Exception.Split('\n')[0].Trim();
            var colon = firstLine.IndexOf(':');
            var candidate = colon > 0 ? firstLine[..colon] : firstLine;
            exceptionType = Regex.IsMatch(candidate, @"^[\w.`]+(Exception|Error)$") ? candidate : "";
        }

        var payload = $"{entry.Level}|{Normalise(entry.Message)}|{exceptionType}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(payload));
        return Convert.ToHexString(hash)[..10].ToLowerInvariant();
    }

    // ── Grouping ────────────────────────────────────────────────────────────

    /// <summary>
    /// Distinct faults in the window, most recent first. <paramref name="minLevel"/> defaults to
    /// Error — warnings are noise for a fix list.
    /// </summary>
    public List<LogFault> GroupFaults(DateTime? since = null, string minLevel = "Error",
                                      string? searchText = null, int maxEntries = 20000)
    {
        var entries = logs.Search(new LogSearchRequest
        {
            Since = since ?? DateTime.Now.AddDays(-DefaultWindowDays),
            MinSeverity = minLevel,
            SearchText = searchText,
            MaxResults = maxEntries,
        });

        return entries
            .GroupBy(SignatureOf)
            .Select(g =>
            {
                var newest = g.OrderByDescending(e => e.Timestamp).First();
                return new LogFault(
                    Signature: g.Key,
                    Title: Clip(newest.Message, 200),
                    Level: newest.Level,
                    Count: g.Count(),
                    FirstSeen: g.Min(e => e.Timestamp),
                    LastSeen: g.Max(e => e.Timestamp),
                    Sample: newest);
            })
            .OrderByDescending(f => f.LastSeen)
            .ToList();
    }

    private static string Clip(string s, int max) =>
        string.IsNullOrEmpty(s) ? "" :
        s.Length <= max ? s.ReplaceLineEndings(" ") : s.ReplaceLineEndings(" ")[..max] + "…";
}

/// <summary>One distinct fault in the logs, with how often and how recently it happened.</summary>
public record LogFault(string Signature, string Title, string Level, int Count,
                       DateTime FirstSeen, DateTime LastSeen, LogEntry Sample);
