using Microsoft.EntityFrameworkCore;
using MindAttic.Components.Electron.Host;
using Prose.Core.Data;
using Prose.Core.Services.Factory;

namespace Prose.Hub.Hosting;

/// <summary>
/// The Hub as the Electron app's UiHost (PRS-T1547, docs/SPEC.md section 9): MindAttic.Components.Electron.Host
/// serves the Bridge socket at <c>/bridge</c> on the Hub's own loopback port, writes
/// <c>%LOCALAPPDATA%\MindAttic\Prose\uihost.json</c> (and the user-only <c>uihost.token</c>) once Kestrel listens,
/// and removes them when the Hub stops. There is no separate Prose.UiHost process.
/// </summary>
public static class HubBridge
{
    /// <summary>The app name: the discovery folder under <c>%LOCALAPPDATA%\MindAttic</c> and the <c>app://prose</c> origin.</summary>
    public const string AppName = "Prose";

    /// <summary>The host name reported in hello and in <c>uihost.json</c>.</summary>
    public const string HostName = "Prose.Hub";

    /// <summary>The origin the Electron renderer loads from; the Hub's own WebSocket middleware must let it through.</summary>
    public const string AppOrigin = "app://prose";

    /// <summary>The state path of the Hub slice (<see cref="HubState"/>).</summary>
    public const string StatePath = "hub";

    /// <summary>
    /// Adds the Electron host. The kit binds Kestrel with an explicit <c>Listen</c>, which replaces the Hub's
    /// <c>UseUrls</c>, so the port is pinned to the Hub's own (<see cref="HubHosting.LocalBaseUrl"/>): every existing
    /// client keeps reaching 127.0.0.1:5900 and the Bridge shares it. The Hub already writes MindAttic.Log itself,
    /// so the kit's logging is off; the Hub has its own idle shutdown, so the kit's is left off too.
    /// </summary>
    public static WebApplicationBuilder AddHubBridge(this WebApplicationBuilder builder)
    {
        builder.AddElectronHost(options =>
        {
            options.AppName = AppName;
            options.HostName = HostName;
            options.Port = new Uri(HubHosting.LocalBaseUrl).Port;
            options.UseMindAtticLog = false;
        });
        return builder;
    }

    /// <summary>
    /// Maps the Bridge socket, registers <c>hub.health</c>, <c>hub.info</c> and <c>hub.stop</c>, and publishes the
    /// <c>hub</c> state slice, which turns to <c>stopping</c> when the Hub begins to shut down.
    /// </summary>
    public static WebApplication MapHubBridge(this WebApplication app)
    {
        app.MapElectronHost();
        app.MapHostMethods<HubBridgeMethods>();

        var state = app.Services.GetRequiredService<IElectronState>();
        state.Set(StatePath, HubState.Starting());
        app.Lifetime.ApplicationStarted.Register(() =>
            state.Update<HubState>(StatePath, current => (current ?? HubState.Starting()) with { Status = "running" }));
        app.Lifetime.ApplicationStopping.Register(() =>
            state.Update<HubState>(StatePath, current => (current ?? HubState.Starting()) with { Status = "stopping" }));
        return app;
    }
}

/// <summary>
/// The <c>hub</c> state slice every window can subscribe to: whether the Hub is starting, running or stopping, which
/// process and build it is, and the last health check any client ran.
/// </summary>
public sealed record HubState(
    string Status,
    int Pid,
    string? Build,
    string StartedAt,
    string BaseUrl,
    HubHealth? Health)
{
    internal static HubState Starting() => new(
        "starting",
        Environment.ProcessId,
        HubBuildInfo.Build,
        StartTimeUtc().ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
        HubHosting.LocalBaseUrl,
        null);

    internal static DateTime StartTimeUtc()
    {
        try
        {
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            return self.StartTime.ToUniversalTime();
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return DateTime.UtcNow;
        }
    }
}

/// <summary>
/// <c>hub.health</c>'s result: the same fail-closed contract as <c>GET /api/health</c>, where <c>ok</c> means the Hub
/// can reach its database, not only that the process is alive.
/// </summary>
public sealed record HubHealth(string Status, string? Reason, string? Detail, string CheckedAt);

/// <summary><c>hub.info</c>'s result: which Hub this is and where its HTTP surface lives.</summary>
public sealed record HubInfo(string App, string Host, int Pid, string? Build, string StartedAt, string BaseUrl, string Bridge);

/// <summary><c>hub.stop</c>'s result.</summary>
public sealed record HubStopResult(bool Stopping);

/// <summary>The Hub's own Bridge methods (the <c>hub.</c> prefix).</summary>
public sealed class HubBridgeMethods(
    IDbContextFactory<ProseDbContext> dbFactory,
    IElectronState state,
    IElectronHostInfo info,
    IElectronHostLifetime lifetime,
    ILogger<HubBridgeMethods> logger)
{
    /// <summary>Checks the database the way <c>/api/health</c> does and records the result in the <c>hub</c> slice.</summary>
    [HostMethod("hub.health")]
    public async Task<HubHealth> HealthAsync(CancellationToken cancellationToken)
    {
        HubHealth health;
        var now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            await using var ctx = await dbFactory.CreateDbContextAsync(cancellationToken);
            health = await ctx.Database.CanConnectAsync(cancellationToken)
                ? new HubHealth("ok", null, null, now)
                : new HubHealth("unhealthy", "db_unreachable", null, now);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            health = new HubHealth("unhealthy", "db_error", ex.Message, now);
        }

        state.Update<HubState>(HubBridge.StatePath, current => (current ?? HubState.Starting()) with { Health = health });
        return health;
    }

    /// <summary>Which Hub answered: process, build, start time and addresses.</summary>
    [HostMethod("hub.info")]
    public HubInfo Info()
    {
        var slice = state.Get<HubState>(HubBridge.StatePath) ?? HubState.Starting();
        return new HubInfo(info.AppName, info.HostName, info.Pid, HubBuildInfo.Build, slice.StartedAt,
            HubHosting.LocalBaseUrl, info.Url.ToString());
    }

    /// <summary>
    /// Stops the Hub, as the tray's "Stop the Hub" does. The answer goes out first; then every session is told
    /// <c>host.shuttingDown</c> and closed, and the Hub stops (its own stopping hooks still run).
    /// </summary>
    [HostMethod("hub.stop")]
    public HubStopResult Stop(HostCallContext context)
    {
        logger.LogInformation("hub.stop requested by session {SessionId} ({Client})", context.Session.Id, context.Session.Client);
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            lifetime.Shutdown("hub.stop");
        });
        return new HubStopResult(true);
    }
}
