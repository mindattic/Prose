using Prose.Hub.Bridge.Generated;

namespace Prose.Hub.Hosting;

/// <summary>
/// The speech, codex and kdp methods of the generated <see cref="IProseMethods"/> contract, declared by
/// PRS-T1683 ahead of their implementations (speech: PRS-T1582; codex: PRS-T1613). As in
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
