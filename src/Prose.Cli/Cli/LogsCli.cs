using Prose.Core.Services;

namespace Prose.Cli;

/// <summary>
/// <c>prose --logs</c> — engine errors grouped into distinct faults.
///
/// <para>The log already holds every error, but reading it gives you volume, not a work list:
/// one broken code path writes hundreds of identical lines. This groups them into distinct
/// faults, each with how often and how recently it happened.</para>
///
/// <list type="table">
/// <item><term>--logs</term><description>distinct faults in the last 24h, newest first</description></item>
/// <item><term>--logs --since 2h|3d</term><description>widen the window (default 24h)</description></item>
/// <item><term>--logs --level Warning</term><description>default is Error; warnings are noise for a fix list</description></item>
/// <item><term>--logs --search "circuit"</term><description>free text over message and exception</description></item>
/// <item><term>--logs --detail &lt;sig&gt;</term><description>full message + stack for one fault</description></item>
/// <item><term>--logs --raw</term><description>ungrouped lines, for when grouping hides what you need</description></item>
/// </list>
///
/// <para>The triage queue (--track/--issues/--resolve/--ignore/--reopen) and its LogIssues table
/// were dropped in PRS-T1456 once logging moved to MindAttic.Log 4.0.0.</para>
///
/// <para>Free: reads the MindAttic_Log tables. No LLM call.</para>
/// </summary>
public static class LogsCli
{
    public static Task<int> RunAsync(string[] args, IServiceProvider services)
    {
        string? since = null, level = null, search = null, detail = null;
        var raw = args.Contains("--raw");
        var limit = 40;

        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--since":   if (i + 1 < args.Length) since = args[++i]; break;
                case "--level":   if (i + 1 < args.Length) level = args[++i]; break;
                case "--search":  if (i + 1 < args.Length) search = args[++i]; break;
                case "--detail":  if (i + 1 < args.Length) detail = args[++i]; break;
                case "--limit":   if (i + 1 < args.Length && int.TryParse(args[++i], out var l)) limit = l; break;
                case "--track" or "--issues" or "--resolve" or "--ignore" or "--reopen":
                    Console.Error.WriteLine($"[logs] {args[i]} is gone: the LogIssues triage queue was removed (PRS-T1456). " +
                                            "`prose --logs` still lists distinct faults.");
                    return Task.FromResult(2);
            }
        }

        var svc = services.GetRequiredService<LogFaultService>();

        // A --since that does not parse ("2 days") used to fall back to 24h as if it were absent.
        if (since != null && ParseSince(since) == null)
        {
            Console.Error.WriteLine($"[logs] --since is not a window or date: '{since}' (use 90m, 6h, 3d, or ISO).");
            return Task.FromResult(2);
        }
        var window = ParseSince(since) ?? DateTime.Now.AddDays(-1);

        if (raw)
        {
            var svcLogs = services.GetRequiredService<LoggingService>();
            var entries = svcLogs.Search(new LogSearchRequest
            {
                Since = window, MinSeverity = level ?? "Error", SearchText = search, MaxResults = limit,
            });
            foreach (var e in entries.OrderByDescending(e => e.Timestamp).Take(limit))
                Console.WriteLine($"{e.Timestamp:MM-dd HH:mm:ss} [{e.Level,-11}] {Clip(e.Message, 140)}");
            Console.WriteLine($"\n[logs] {entries.Count} line(s) since {window:yyyy-MM-dd HH:mm}.");
            return Task.FromResult(0);
        }

        var faults = svc.GroupFaults(window, level ?? "Error", search);

        // --detail addresses a fault by signature prefix.
        if (detail != null)
        {
            var match = faults.FirstOrDefault(f => f.Signature.StartsWith(detail, StringComparison.OrdinalIgnoreCase));
            if (match == null)
            {
                Console.Error.WriteLine($"[logs] No fault matching '{detail}' in this window. " +
                    "Widen it with --since 7d, or run `prose --logs` to list what is there.");
                return Task.FromResult(1);
            }

            Console.WriteLine($"[logs] {match.Signature}  {match.Level}  x{match.Count}");
            Console.WriteLine($"       first {match.FirstSeen:yyyy-MM-dd HH:mm:ss}   last {match.LastSeen:yyyy-MM-dd HH:mm:ss}");
            Console.WriteLine();
            Console.WriteLine(match.Sample.Message);
            if (!string.IsNullOrWhiteSpace(match.Sample.Exception))
            {
                Console.WriteLine();
                Console.WriteLine(match.Sample.Exception);
            }
            return Task.FromResult(0);
        }

        if (faults.Count == 0)
        {
            Console.WriteLine($"[logs] No {(level ?? "Error").ToLowerInvariant()}-level entries since {window:yyyy-MM-dd HH:mm}. " +
                              "Widen with --since 7d, or lower with --level Warning.");
            return Task.FromResult(0);
        }

        Console.WriteLine($"{"SIG",-12} {"LEVEL",-11} {"N",-6} {"LAST SEEN",-17} TITLE");
        Console.WriteLine(new string('-', 110));
        foreach (var f in faults.Take(limit))
            Console.WriteLine($"{f.Signature,-12} {f.Level,-11} {f.Count,-6} {f.LastSeen:MM-dd HH:mm:ss}   {Clip(f.Title, 52)}");

        Console.WriteLine();
        Console.WriteLine($"[logs] {faults.Count} distinct fault(s) since {window:yyyy-MM-dd HH:mm}, " +
                          $"{faults.Sum(f => f.Count)} line(s) in total.");
        Console.WriteLine($"       Inspect:  prose --logs --detail {faults[0].Signature}");
        return Task.FromResult(0);
    }

    /// <summary>Accepts 90m / 6h / 3d, or anything DateTime.TryParse understands.</summary>
    private static DateTime? ParseSince(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;

        var trimmed = s.Trim();
        var unit = char.ToLowerInvariant(trimmed[^1]);
        if (unit is 'm' or 'h' or 'd' && double.TryParse(trimmed[..^1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var qty))
        {
            // "99999999d" / "Infinityd" reached before year 1 and AddDays threw; that window is "everything".
            try
            {
                return unit switch
                {
                    'm' => DateTime.Now.AddMinutes(-qty),
                    'h' => DateTime.Now.AddHours(-qty),
                    _   => DateTime.Now.AddDays(-qty),
                };
            }
            catch (ArgumentOutOfRangeException) { return qty > 0 ? DateTime.MinValue : DateTime.MaxValue; }
        }

        return DateTime.TryParse(trimmed, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var abs) ? abs : null;
    }

    // Measure AFTER flattening: "\r\n" → " " shortens the string, so a message just over max with
    // a few CRLFs was sliced past its new end and the whole listing threw.
    private static string Clip(string s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var flat = s.ReplaceLineEndings(" ");
        return flat.Length <= max ? flat : flat[..max] + "…";
    }
}
