using Prose.Hub.Bridge.Generated;

namespace Prose.Hub.Hosting;

/// <summary>
/// The speech, observer, codex and kdp methods of the generated <see cref="IProseMethods"/> contract, declared by
/// PRS-T1683 ahead of their implementations (speech: PRS-T1582; observer: PRS-T1590; codex: PRS-T1613). As in
/// ProseBridgeMethods.Pending.cs, each answers a typed <see cref="ProseBridgeErrors.NotImplemented"/> error until its
/// implementing ticket deletes the stub and adds the real method in its namespace's own partial file.
/// </summary>
public sealed partial class ProseBridgeMethods
{
    public Task<SpeechProbe> SpeechProbeAsync(SpeechProbeParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<SpeechProbe>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.SpeechProbe));

    public Task<SpeechHeard> SpeechTranscribeAsync(SpeechTranscribeParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<SpeechHeard>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.SpeechTranscribe));

    public Task<SpeechReadAloudProbe> SpeechReadAloudProbeAsync(SpeechReadAloudProbeParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<SpeechReadAloudProbe>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.SpeechReadAloudProbe));

    public Task<SpeechSpoken> SpeechSpeakAsync(SpeechSpeakParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<SpeechSpoken>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.SpeechSpeak));

    public Task<ObserverRecentLogs> ObserverRecentLogsAsync(ObserverRecentLogsParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ObserverRecentLogs>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ObserverRecentLogs));

    public Task<ObserverLogSearch> ObserverSearchLogsAsync(ObserverSearchLogsParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ObserverLogSearch>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ObserverSearchLogs));

    public Task<ObserverCommandLog> ObserverCommandLogAsync(ObserverCommandLogParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ObserverCommandLog>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ObserverCommandLog));

    public Task<ObserverDecisionLog> ObserverDecisionLogAsync(ObserverDecisionLogParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ObserverDecisionLog>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ObserverDecisionLog));

    public Task<ObserverDcmRuns> ObserverDcmRunsAsync(ObserverDcmRunsParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ObserverDcmRuns>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ObserverDcmRuns));

    public Task<ObserverDcmRunBeats> ObserverDcmRunBeatsAsync(ObserverDcmRunBeatsParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ObserverDcmRunBeats>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ObserverDcmRunBeats));

    public Task<ObserverDcmRunPayload> ObserverDcmRunPayloadAsync(ObserverDcmRunPayloadParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ObserverDcmRunPayload>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ObserverDcmRunPayload));

    public Task<ObserverReadBeatsResult> ObserverReadBeatsAsync(ObserverReadBeatsParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ObserverReadBeatsResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ObserverReadBeats));

    public Task<ObserverRepositoryTypes> ObserverRepositoryTypesAsync(ObserverRepositoryTypesParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ObserverRepositoryTypes>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ObserverRepositoryTypes));

    public Task<ObserverBrowseRepositoryResult> ObserverBrowseRepositoryAsync(ObserverBrowseRepositoryParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ObserverBrowseRepositoryResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ObserverBrowseRepository));

    public Task<ObserverBeatArchiveResult> ObserverBeatArchiveAsync(ObserverBeatArchiveParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ObserverBeatArchiveResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ObserverBeatArchive));

    public Task<CodexSearchResult> CodexSearchAsync(CodexSearchParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<CodexSearchResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.CodexSearch));

    public Task<KdpBooks> KdpBooksAsync(KdpBooksParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<KdpBooks>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.KdpBooks));

    public Task<KdpBookResult> KdpBookAsync(KdpBookParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<KdpBookResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.KdpBook));

    public Task<KdpSignOffResult> KdpSignOffAsync(KdpSignOffParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<KdpSignOffResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.KdpSignOff));

    public Task<KdpRuns> KdpRunsAsync(KdpRunsParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<KdpRuns>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.KdpRuns));

    public Task<KdpStatus> KdpStatusAsync(KdpStatusParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<KdpStatus>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.KdpStatus));
}
