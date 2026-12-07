namespace Prose.Core.Services;

/// <summary>
/// Fail-closed startup gate (Phase 2 of the Prose Hub migration): "the hub is running, Prose
/// is working; hub goes down, Prose is down" — an explicit user decision, not a soft preference.
/// Every entry point that depends on the Hub (Prose.Cli, Prose.Mcp) calls
/// <see cref="EnsureReachableOrExit"/> at the very start of <c>Main</c>, before the DI container
/// is even built. On failure this prints a clear, single-line diagnosis (matching
/// <c>ProviderStatusCli</c>'s "not configured / configured but failing / reachable" style) and
/// calls <see cref="Environment.Exit"/> immediately — no command runs, no silent fallback to the
/// old in-process behavior.
/// </summary>
public static class HubGate
{
    public const string DefaultBaseUrl = "http://127.0.0.1:5900/";

    /// <summary>How long a Prose.Mcp tool call waits for a Hub that is still starting. The wait sits on the
    /// first tool call, never before the MCP handshake: Claude Code gives a server 30 s to answer it.</summary>
    public static readonly TimeSpan McpStartupWait = TimeSpan.FromSeconds(100);

    /// <summary>
    /// Blocking by design — this runs before any async host/DI setup exists yet. Exits the
    /// process (never returns) if the Hub isn't reachable or reports unhealthy.
    ///
    /// Retries a few times with a short delay before giving up: the SessionStart hook
    /// auto-starts the Hub detached, so a client launched moments later can race the Hub's own
    /// build+warm-up — this is a startup grace period, not a silent degrade (it still exits
    /// hard if the Hub genuinely isn't coming up).
    /// </summary>
    /// <param name="baseUrl">The Hub's address.</param>
    /// <param name="maxWait">How long to keep retrying. Default: four tries 1.5 s apart (right for a
    /// CLI command, which a person is waiting on). Prose.Mcp passes <see cref="McpStartupWait"/>:
    /// Claude Code starts the MCP server alongside the SessionStart hook that starts the Hub, and a
    /// cold Hub (database wake, migrations, universe graph) takes far longer than six seconds. An
    /// MCP server that exits then is gone for the whole session (PRS-T1540).</param>
    public static void EnsureReachableOrExit(string baseUrl = DefaultBaseUrl, TimeSpan? maxWait = null)
    {
        if (TryReach(baseUrl, maxWait, out var lastError)) return;

        Console.Error.WriteLine(
            $"[hub] {lastError}\n" +
            "      Start it with: powershell -NoProfile -File run.ps1 -Apps Hub -Start Hub (from the Prose repo root)\n" +
            "      (it should also auto-start via the SessionStart hook — check its log if this is unexpected)");
        Environment.Exit(1);
    }

    /// <summary>The same wait as <see cref="EnsureReachableOrExit"/>, without exiting: true once the Hub answers
    /// healthy, false with <paramref name="lastError"/> when it doesn't within the wait.</summary>
    public static bool TryReach(string baseUrl, TimeSpan? maxWait, out string? lastError)
    {
        var deadline = maxWait is { } wait ? DateTime.UtcNow + wait : (DateTime?)null;
        const int attempts = 4;
        lastError = null;

        for (var i = 0; deadline is { } d ? DateTime.UtcNow < d || i == 0 : i < attempts; i++)
        {
            if (i > 0) Thread.Sleep(TimeSpan.FromSeconds(1.5));

            try
            {
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
                using var resp = http.GetAsync(new Uri(baseUrl).ToString().TrimEnd('/') + "/api/health").GetAwaiter().GetResult();
                if (resp.IsSuccessStatusCode) return true;

                var body = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                lastError = $"Prose Hub reported unhealthy ({(int)resp.StatusCode} {resp.StatusCode}) — {body}";
            }
            catch (Exception ex)
            {
                lastError = $"Prose Hub is not reachable at {baseUrl} — {ex.Message}";
            }
        }

        return false;
    }
}
