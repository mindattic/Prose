using System.Threading.Channels;
using MindAttic.Components.Electron.Host;
using Prose.Core.Services;
using Prose.Hub.Bridge.Generated;
using Prose.Hub.Contracts;
using Prose.Hub.Logging;

namespace Prose.Hub.Hosting;

/// <summary>
/// The Bridge twin of <see cref="ObservabilityBridge"/> (PRS-T1550): republishes the same sources (log lines,
/// Dynamic Context Memory runs, universe-graph changes) as <c>observer.*</c> events and keeps the <c>observer</c>
/// state slice. SignalR stays for /app, and only ObservabilityBridge writes the DCM history to the database.
///
/// Events reach every session, so a graph change names its universe and is published only while some session
/// subscribes to that universe; clients filter by it. Events are not replayed: after a reconnect, or when a session
/// falls behind and its queue is dropped, the client reads again through the observer methods.
/// </summary>
public sealed class ObservabilityEvents(
    IElectronEvents events,
    IElectronState state,
    HostSessions sessions,
    RingBufferLoggerProvider loggerProvider,
    ContextTelemetryService telemetry,
    UniverseGraphService graph,
    IUniverseContext universeContext,
    IHostApplicationLifetime lifetime,
    ILogger<ObservabilityEvents> logger)
{
    private const int LogQueueCapacity = 2000;
    private const int LogBatchSize = 100;
    private static readonly TimeSpan LogBatchDelay = TimeSpan.FromMilliseconds(100);

    // Set while this thread publishes: a full send queue logs a warning from inside Publish, which would otherwise
    // come back as a new line to publish, without end.
    [ThreadStatic] private static bool publishing;

    private readonly Channel<LogLineDto> logLines = Channel.CreateBounded<LogLineDto>(
        new BoundedChannelOptions(LogQueueCapacity) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });

    private readonly Lock gate = new();
    private readonly Dictionary<string, HashSet<string>> universesBySession = [];

    /// <summary>
    /// Sets the empty slice and subscribes to the sources. Call once, after <see cref="ObservabilityBridge.Wire"/>
    /// (which assigns <see cref="RingBufferLoggerProvider.OnLine"/>) and before any client connects.
    /// </summary>
    public void Wire()
    {
        state.Set(ProseStatePaths.Observer, Empty);

        loggerProvider.OnLine += line =>
        {
            if (!publishing && sessions.Count > 0) logLines.Writer.TryWrite(line);
        };
        lifetime.ApplicationStopping.Register(() => logLines.Writer.TryComplete());
        _ = Task.Run(PumpLogLinesAsync);

        telemetry.RunStarted += run => Guard(() =>
        {
            var dto = ObserverContract.ToContract(ObservabilityBridge.ToDto(run));
            UpdateSlice(slice => slice with { DcmRun = dto, DcmBeatCount = 0 });
            Publish(ProseEventNames.ObserverDcmRunStarted, () => dto);
        });
        telemetry.BeatRecorded += (run, beat) => Guard(() =>
        {
            var runId = BridgeIds.Format(run.RunId);
            UpdateSlice(slice => slice.DcmRun?.RunId == runId ? slice with { DcmBeatCount = run.Beats.Count } : slice);
            Publish(ProseEventNames.ObserverDcmBeat, () => ObserverContract.ToContract(ObservabilityBridge.ToDto(run.RunId, beat)));
            Publish(ProseEventNames.ObserverDcmPayload, () => new ObserverDcmPayloadEvent(runId,
                DcmVisualizationService.BuildPayloadJson(run.NodeSlug, run.Beats.Select(ObservabilityBridge.ToSnapshot).ToList())));
        });
        telemetry.RunEnded += run => Guard(() =>
        {
            var dto = ObserverContract.ToContract(ObservabilityBridge.ToDto(run));
            UpdateSlice(slice => slice.DcmRun?.RunId == dto.RunId ? slice with { DcmRun = null, DcmBeatCount = 0 } : slice);
            Publish(ProseEventNames.ObserverDcmRunEnded, () => dto);
        });

        graph.NodeAdded += (universeId, node) =>
            PublishGraph(universeId, ObserverGraphDeltaKind.NodeAdded, node: new ObserverGraphNode(node.Id, node.Name, node.NodeType));
        graph.NodeRemoved += (universeId, nodeId) =>
            PublishGraph(universeId, ObserverGraphDeltaKind.NodeRemoved, removedNodeId: nodeId);
        graph.EdgeAdded += (universeId, edge) =>
            PublishGraph(universeId, ObserverGraphDeltaKind.EdgeAdded, edge: ObserverContract.ToContract(ObservabilityBridge.ToDto(edge)));
        graph.EdgeInvalidated += (universeId, edge) =>
            PublishGraph(universeId, ObserverGraphDeltaKind.EdgeInvalidated, edge: ObserverContract.ToContract(ObservabilityBridge.ToDto(edge)));
    }

    /// <summary>
    /// Subscribes <paramref name="session"/> to a universe's graph changes until it unsubscribes or closes; returns
    /// the session's universes, or null when no universe has <paramref name="slug"/>.
    /// </summary>
    internal IReadOnlyList<string>? Subscribe(HostSession session, string slug)
    {
        var known = universeContext.ListUniverses().FirstOrDefault(u => string.Equals(u.Slug, slug, StringComparison.OrdinalIgnoreCase))?.Slug;
        if (known is null) return null;

        bool firstForSession;
        IReadOnlyList<string> mine;
        lock (gate)
        {
            firstForSession = !universesBySession.TryGetValue(session.Id, out var universes);
            if (universes is null) universesBySession[session.Id] = universes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            universes.Add(known);
            mine = Sorted(universes);
            UpdateSubscribed();
        }

        // Outside the lock: a session that already closed runs this at once.
        if (firstForSession) session.Closed.Register(() => Guard(() => Forget(session.Id)));
        return mine;
    }

    /// <summary>Ends one subscription (a no-op when there is none); returns the session's remaining universes.</summary>
    internal IReadOnlyList<string> Unsubscribe(HostSession session, string slug)
    {
        lock (gate)
        {
            // The entry stays, even empty, until the session closes: its close handler is registered once.
            if (!universesBySession.TryGetValue(session.Id, out var universes)) return [];
            universes.Remove(slug);
            UpdateSubscribed();
            return Sorted(universes);
        }
    }

    private void Forget(string sessionId)
    {
        lock (gate)
        {
            if (universesBySession.Remove(sessionId)) UpdateSubscribed();
        }
    }

    private static ObserverState Empty => new(null, 0, []);

    // Called under the gate, so the slice always ends on the latest set.
    private void UpdateSubscribed()
    {
        var all = Sorted(universesBySession.Values.SelectMany(u => u).Distinct(StringComparer.OrdinalIgnoreCase));
        UpdateSlice(slice => slice with { SubscribedUniverses = all });
    }

    private void UpdateSlice(Func<ObserverState, ObserverState> change) =>
        state.Update<ObserverState>(ProseStatePaths.Observer, current => change(current ?? Empty));

    private static List<string> Sorted(IEnumerable<string> slugs) => slugs.Order(StringComparer.OrdinalIgnoreCase).ToList();

    private void PublishGraph(Guid universeId, ObserverGraphDeltaKind kind, ObserverGraphNode? node = null, ObserverGraphEdge? edge = null, string? removedNodeId = null) =>
        Guard(() =>
        {
            lock (gate)
            {
                if (universesBySession.Count == 0) return;
            }

            var slug = universeContext.ListUniverses().FirstOrDefault(u => u.Id == universeId)?.Slug;
            if (slug is null) return;
            lock (gate)
            {
                if (!universesBySession.Values.Any(u => u.Contains(slug))) return;
            }

            Publish(ProseEventNames.ObserverGraphDelta, () => new ObserverGraphDeltaEvent(slug, kind, node, edge, removedNodeId));
        });

    /// <summary>Publishes log lines in batches: one event per line would fill a session's send queue in a burst.</summary>
    private async Task PumpLogLinesAsync()
    {
        var reader = logLines.Reader;
        while (await reader.WaitToReadAsync())
        {
            await Task.Delay(LogBatchDelay);
            var batch = new List<ObserverLogLine>();
            while (batch.Count < LogBatchSize && reader.TryRead(out var line)) batch.Add(ObserverContract.ToContract(line));
            Guard(() => Publish(ProseEventNames.ObserverLog, () => new ObserverLogEvent(batch)));
        }
    }

    // The payload is built only when somebody is connected to receive it.
    private void Publish(string name, Func<object> payload)
    {
        if (sessions.Count == 0) return;
        var outer = publishing;
        publishing = true;
        try
        {
            events.Publish(name, payload());
        }
        finally
        {
            publishing = outer;
        }
    }

    // The sources raise their events inside the write that caused them; a failed push must not fail that write.
    private void Guard(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            var outer = publishing;
            publishing = true;
            try
            {
                logger.LogWarning(ex, "[observability-events] a Bridge push failed");
            }
            finally
            {
                publishing = outer;
            }
        }
    }
}

/// <summary>Maps the observability DTOs (Prose.Hub.Contracts) onto the generated contract records.</summary>
internal static class ObserverContract
{
    internal static ObserverLogLine ToContract(LogLineDto line) =>
        new(BridgeTimes.Format(line.At), line.Level, line.Category, line.Message, line.Exception);

    internal static ObserverDcmRun ToContract(DcmRunDto run) => new(
        BridgeIds.Format(run.RunId), BridgeIds.Format(run.NodeId), run.NodeSlug, run.Label, run.DocContextEnabled,
        BridgeTimes.Format(run.StartedAt), run.EndedAt is { } ended ? BridgeTimes.Format(ended) : null,
        run.BaselineScore, run.BaselineFlow, run.FinalScore, run.FinalFlow);

    internal static ObserverDcmBeat ToContract(DcmBeatDto beat) => new(
        BridgeIds.Format(beat.RunId), beat.BeatIndex, beat.BeatId, beat.BeatTitle, BridgeTimes.Format(beat.StartedAt),
        beat.DurationMs, beat.ProseChars,
        beat.Docs.Select(d => new ObserverDcmDocLoad(d.Path, d.Tier, d.Reason, d.Score, d.Chars)).ToList(),
        beat.Entities.Select(e => new ObserverDcmEntityLoad(e.Name, e.Type, e.MatchSource, e.Score, e.Depth)).ToList());

    internal static ObserverGraphEdge ToContract(GraphEdgeDto edge) =>
        new(edge.Source, edge.Target, edge.RelationType, edge.Weight, edge.Sentiment, edge.Description);
}

/// <summary>
/// The observer subscription methods of the generated <see cref="IProseMethods"/> contract (PRS-T1550):
/// observer.subscribeUniverse and observer.unsubscribeUniverse, for the calling session.
/// </summary>
public sealed partial class ProseBridgeMethods
{
    private ObservabilityEvents Observability => services.GetRequiredService<ObservabilityEvents>();

    private HostSession CallingSession => call.Context?.Session
        ?? throw new HostMethodException(JsonRpcErrorCodes.Refused, "Only a connected Bridge session can subscribe.");

    /// <summary>Starts observer.graphDelta events for one universe.</summary>
    public Task<ObserverSubscriptions> ObserverSubscribeUniverseAsync(ObserverSubscribeUniverseParams parameters, CancellationToken cancellationToken)
    {
        var slug = Required(parameters.Universe, "universe");
        var universes = Observability.Subscribe(CallingSession, slug)
            ?? throw new HostMethodException(JsonRpcErrorCodes.NotFound, "No universe has that slug.", new { universe = slug });
        return Task.FromResult(new ObserverSubscriptions(universes));
    }

    /// <summary>Ends the calling session's subscription to one universe.</summary>
    public Task<ObserverSubscriptions> ObserverUnsubscribeUniverseAsync(ObserverUnsubscribeUniverseParams parameters, CancellationToken cancellationToken) =>
        Task.FromResult(new ObserverSubscriptions(Observability.Unsubscribe(CallingSession, Required(parameters.Universe, "universe"))));
}
