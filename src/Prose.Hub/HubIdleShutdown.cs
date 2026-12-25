using System.Diagnostics;
using Prose.Core.Services;

namespace Prose.Hub;

/// <summary>
/// Idle self-shutdown (PRS-T129). The Hub holds ~900 MB resident (the graph, the context
/// stacks, the EF model) and used to stay up forever after the last Prose session closed.
/// Nothing is lost by stopping it: the SessionStart hook (.prose/hooks/start-prose-hub.ps1)
/// starts it again for the next CLI session, and Writer relaunches it when opened.
///
/// <para>The Hub stops itself, gracefully (so the ApplicationStopping hook marks an open DCM run
/// and flushes the log), once ALL of these have held for <see cref="IdleWindow"/>:</para>
/// <list type="bullet">
/// <item>no Prose client process is running: Prose.Mcp (one per Claude Code session, alive for
/// the session's whole life), Prose.Cli, Writer, KdpPublish, Launcher, and no MindAttic CliLite chat is open on the
/// Prose repo (its claude.exe is ended between answers, PRS-T1714);</item>
/// <item>no HTTP request is in flight (a Writer page, the observer's SignalR stream or a long
/// command keeps the Hub up) and none has started within the window, health probes excepted so
/// a status poller cannot keep the Hub alive on its own;</item>
/// <item>no DCM run is active.</item>
/// </list>
/// <para>The window starts at Hub startup, so a freshly started Hub gets the full window for its
/// first client to connect. Config <c>Hub:IdleShutdownMinutes</c> (env
/// <c>Hub__IdleShutdownMinutes</c>) sets the window; 0 turns idle shutdown off. Default 5.</para>
/// </summary>
public sealed class HubIdleShutdown : BackgroundService
{
    public const string ConfigKey = "Hub:IdleShutdownMinutes";
    public const int DefaultMinutes = 5;

    /// <summary>Process names whose presence means a Prose session is open.</summary>
    public static readonly IReadOnlyList<string> ClientProcessNames =
        ["Prose.Mcp", "Prose.Cli", "Writer", "KdpPublish", "Launcher"];

    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(30);

    private readonly IHostApplicationLifetime lifetime;
    private readonly ContextTelemetryService telemetry;
    private readonly ILogger<HubIdleShutdown> logger;
    private readonly Func<bool> clientProcessAlive;

    private int inFlight;
    private long lastActivityTicks = DateTime.UtcNow.Ticks;

    public TimeSpan IdleWindow { get; }

    public HubIdleShutdown(IConfiguration config, IHostApplicationLifetime lifetime,
        ContextTelemetryService telemetry, ILogger<HubIdleShutdown> logger)
        : this(ReadWindow(config), lifetime, telemetry, logger, AnyClientProcessAlive) { }

    internal HubIdleShutdown(TimeSpan idleWindow, IHostApplicationLifetime lifetime,
        ContextTelemetryService telemetry, ILogger<HubIdleShutdown> logger, Func<bool> clientProcessAlive)
    {
        IdleWindow = idleWindow;
        this.lifetime = lifetime;
        this.telemetry = telemetry;
        this.logger = logger;
        this.clientProcessAlive = clientProcessAlive;
    }

    public static TimeSpan ReadWindow(IConfiguration config)
    {
        var minutes = config.GetValue<int?>(ConfigKey) ?? DefaultMinutes;
        return TimeSpan.FromMinutes(Math.Max(0, minutes));
    }

    /// <summary>The pure decision: shut down only when idle on every signal for the whole window.</summary>
    public static bool ShouldShutDown(TimeSpan idleWindow, bool clientProcessAlive, int requestsInFlight,
        bool dcmRunActive, DateTime lastActivityUtc, DateTime nowUtc) =>
        idleWindow > TimeSpan.Zero
        && !clientProcessAlive
        && requestsInFlight == 0
        && !dcmRunActive
        && nowUtc - lastActivityUtc >= idleWindow;

    /// <summary>Middleware: counts in-flight requests and stamps activity. Health probes are
    /// neither counted nor stamped.</summary>
    public async Task TrackAsync(HttpContext context, Func<Task> next)
    {
        // /healthz is hosted mode's bare liveness probe (PRS-T1004); like /api/health it is not activity.
        if (context.Request.Path.StartsWithSegments("/api/health") || context.Request.Path.StartsWithSegments("/healthz"))
        {
            await next();
            return;
        }

        Touch();
        // A real request is also what keeps periodic background work (HomeStatsRefreshService) running.
        // Only requests count here, not an open-but-silent client process, so an idle Hub goes quiet.
        ProseActivity.Touch();
        Interlocked.Increment(ref inFlight);
        try { await next(); }
        finally
        {
            Interlocked.Decrement(ref inFlight);
            Touch();
        }
    }

    internal int RequestsInFlight => Volatile.Read(ref inFlight);

    internal DateTime LastActivityUtc => new(Interlocked.Read(ref lastActivityTicks), DateTimeKind.Utc);

    internal void Touch() => Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);

    /// <summary>One check; true when it asked the host to stop.</summary>
    internal bool CheckOnce(DateTime nowUtc)
    {
        var clientAlive = clientProcessAlive();
        // A live client resets the clock, so the window counts from the moment the last one left.
        if (clientAlive) Touch();

        if (!ShouldShutDown(IdleWindow, clientAlive, RequestsInFlight, telemetry.IsActive, LastActivityUtc, nowUtc))
            return false;

        var msg = $"[{DateTime.Now:HH:mm:ss}] *** Hub idle for {IdleWindow.TotalMinutes:0.#} min with no Prose session open - shutting down (the next session's hook restarts it) ***";
        HubConsoleEcho.Out.WriteLine(msg);
        logger.LogInformation("Hub idle shutdown: no Prose client process, no requests and no DCM run for {Minutes} min", IdleWindow.TotalMinutes);
        lifetime.StopApplication();
        return true;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (IdleWindow <= TimeSpan.Zero)
        {
            logger.LogInformation("Hub idle shutdown disabled ({Key}=0)", ConfigKey);
            return;
        }

        using var timer = new PeriodicTimer(CheckInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    if (CheckOnce(DateTime.UtcNow)) return;
                }
                catch (Exception ex)
                {
                    // A failed check must never take the Hub down; it just tries again next tick.
                    logger.LogWarning(ex, "Hub idle check failed");
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private static bool AnyClientProcessAlive() => AnyClientProcessRunning() || CliLiteOpenOnProse(OpenChatsFile(), ProcessStartedUtc);

    /// <summary>The repo folder name a CliLite chat's working folder is under when it works on Prose (PRS-T1714).</summary>
    public const string ProseRepoName = "Prose";

    /// <summary>Where MindAttic ChatHost lists its open chats (M.ORCH-T5513): %LOCALAPPDATA%\MindAttic\Orchestrator\open-chats.json.</summary>
    public static string OpenChatsFile() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MindAttic", "Orchestrator", "open-chats.json");

    /// <summary>
    /// Whether a CliLite chat is open on the Prose repo (PRS-T1714): ChatHost ends a CliLite's claude.exe (and so its Prose.Mcp)
    /// seconds after each answer, so the process check alone would stop the Hub under a chat still in use. True when
    /// <paramref name="file"/> was written by a ChatHost still running and lists a chat whose folder is the Prose repo or
    /// inside it. <paramref name="startedUtc"/> gives the start time of a running pid, null when there is none; a process
    /// started after the file's "at" stamp only reuses a dead ChatHost's pid.
    /// </summary>
    public static bool CliLiteOpenOnProse(string file, Func<int, DateTime?> startedUtc)
    {
        try
        {
            if (!File.Exists(file)) return false;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            if (!root.TryGetProperty("pid", out var pid) || !pid.TryGetInt32(out var hostPid)) return false;
            if (!root.TryGetProperty("at", out var at) || !at.TryGetDateTimeOffset(out var writtenAt)) return false;
            if (startedUtc(hostPid) is not { } started || started > writtenAt.UtcDateTime) return false;
            if (!root.TryGetProperty("chats", out var chats) || chats.ValueKind != System.Text.Json.JsonValueKind.Array) return false;
            foreach (var chat in chats.EnumerateArray())
            {
                if (chat.TryGetProperty("cwd", out var cwd) && cwd.GetString() is { } folder && IsProseFolder(folder)) return true;
            }
            return false;
        }
        catch (Exception)
        {
            // A half-read or odd file never keeps the Hub up nor takes it down; the next check reads it again.
            return false;
        }
    }

    /// <summary>Whether <paramref name="folder"/> is the Prose repo or inside it: one of its path segments is "Prose".</summary>
    public static bool IsProseFolder(string folder) =>
        folder.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => string.Equals(segment, ProseRepoName, StringComparison.OrdinalIgnoreCase));

    private static DateTime? ProcessStartedUtc(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : process.StartTime.ToUniversalTime();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static bool AnyClientProcessRunning()
    {
        foreach (var name in ClientProcessNames)
        {
            var procs = Process.GetProcessesByName(name);
            try
            {
                if (procs.Length > 0) return true;
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
        return false;
    }
}
