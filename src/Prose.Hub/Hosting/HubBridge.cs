using Microsoft.EntityFrameworkCore;
using MindAttic.Components.Electron.Host;
using Prose.Hub.Bridge.Generated;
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
    public const string StatePath = ProseStatePaths.Hub;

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
        builder.AddContract<IProseMethods, ProseBridgeMethods>();
        builder.Services.AddSingleton<ObservabilityEvents>();
        return builder;
    }

    /// <summary>
    /// Maps the Bridge socket (which maps the generated <see cref="IProseMethods"/> contract, src/Prose.Electron.Contract,
    /// that <see cref="AddHubBridge"/> registered) and publishes the <c>hub</c> state slice, which turns to
    /// <c>stopping</c> when the Hub begins to shut down, and the <c>observer</c> slice and events.
    /// </summary>
    public static WebApplication MapHubBridge(this WebApplication app)
    {
        app.MapElectronHost();

        var state = app.Services.GetRequiredService<IElectronState>();
        state.Set(StatePath, HubStates.Starting());
        // After ObservabilityBridge.Wire (Program.cs), which assigns the log callback this adds to.
        app.Services.GetRequiredService<ObservabilityEvents>().Wire();
        app.Lifetime.ApplicationStarted.Register(() =>
            state.Update<HubState>(StatePath, current => (current ?? HubStates.Starting()) with { Status = HubStatus.Running }));
        app.Lifetime.ApplicationStopping.Register(() =>
            state.Update<HubState>(StatePath, current => (current ?? HubStates.Starting()) with { Status = HubStatus.Stopping }));
        return app;
    }
}

/// <summary>Builds the generated <see cref="HubState"/> (the <c>hub</c> slice) as it stands when the Hub starts.</summary>
internal static class HubStates
{
    internal static HubState Starting() => new(
        HubStatus.Starting,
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
/// The Hub's implementation of the generated <see cref="IProseMethods"/> contract (src/Prose.Electron.Contract,
/// PRS-T1549). Partial: each namespace's methods live in their own file as their tickets add them; this file holds
/// the <c>hub.</c> methods.
/// </summary>
public sealed partial class ProseBridgeMethods(
    IDbContextFactory<ProseDbContext> dbFactory,
    IElectronState state,
    IElectronHostInfo info,
    IElectronHostLifetime lifetime,
    IHostCallContextAccessor call,
    ILogger<ProseBridgeMethods> logger,
    IServiceProvider services) : IProseMethods
{
    /// <summary>Checks the database the way <c>/api/health</c> does and records the result in the <c>hub</c> slice.</summary>
    public async Task<HubHealth> HubHealthAsync(HubHealthParams parameters, CancellationToken cancellationToken)
    {
        HubHealth health;
        var now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        try
        {
            await using var ctx = await dbFactory.CreateDbContextAsync(cancellationToken);
            health = await ctx.Database.CanConnectAsync(cancellationToken)
                ? new HubHealth(HubHealthStatus.Ok, null, null, now)
                : new HubHealth(HubHealthStatus.Unhealthy, "db_unreachable", null, now);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            health = new HubHealth(HubHealthStatus.Unhealthy, "db_error", ex.Message, now);
        }

        state.Update<HubState>(HubBridge.StatePath, current => (current ?? HubStates.Starting()) with { Health = health });
        return health;
    }

    /// <summary>Which Hub answered: process, build, start time and addresses.</summary>
    public Task<HubInfo> HubInfoAsync(HubInfoParams parameters, CancellationToken cancellationToken)
    {
        var slice = state.Get<HubState>(HubBridge.StatePath) ?? HubStates.Starting();
        return Task.FromResult(new HubInfo(info.AppName, info.HostName, info.Pid, HubBuildInfo.Build, slice.StartedAt,
            HubHosting.LocalBaseUrl, info.Url.ToString()));
    }

    /// <summary>
    /// Stops the Hub, as the tray's "Stop the Hub" does. The answer goes out first; then every session is told
    /// <c>host.shuttingDown</c> and closed, and the Hub stops (its own stopping hooks still run).
    /// </summary>
    public Task<HubStopResult> HubStopAsync(HubStopParams parameters, CancellationToken cancellationToken)
    {
        var session = call.Context?.Session;
        logger.LogInformation("hub.stop requested by session {SessionId} ({Client})", session?.Id, session?.Client);
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(200));
            lifetime.Shutdown("hub.stop");
        });
        return Task.FromResult(new HubStopResult(true));
    }
}
