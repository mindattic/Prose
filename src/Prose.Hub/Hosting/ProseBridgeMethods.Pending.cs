using MindAttic.Components.Electron.Host;
using Prose.Hub.Bridge.Generated;

namespace Prose.Hub.Hosting;

/// <summary>
/// The writer and read methods of the generated <see cref="IProseMethods"/> contract, declared by PRS-T1681 ahead of
/// their implementations (writer: PRS-T1565 and the Writer window stories; read: PRS-T1584). Until each lands it
/// answers a typed <see cref="ProseBridgeErrors.NotImplemented"/> error naming the method, so a client sees a clear
/// failure instead of an unknown method. Each implementing ticket deletes its stub here and adds the real method in
/// its namespace's own partial file.
/// </summary>
public sealed partial class ProseBridgeMethods
{
    public Task<WriterBooks> WriterBooksAsync(WriterBooksParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterBooks>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterBooks));

    public Task<WriterSpine> WriterSpineAsync(WriterSpineParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterSpine>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterSpine));

    public Task<WriterBeatResult> WriterBeatAsync(WriterBeatParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterBeatResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterBeat));

    public Task<WriterSaveResult> WriterSaveAsync(WriterSaveParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterSaveResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterSave));

    public Task<ProseDone> WriterSetIntentAsync(WriterSetIntentParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterSetIntent));

    public Task<WriterSaveGateResult> WriterSaveGateAsync(WriterSaveGateParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterSaveGateResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterSaveGate));

    public Task<WriterBookCheckResult> WriterCheckBookAsync(WriterCheckBookParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterBookCheckResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterCheckBook));

    public Task<WriterPreviousText> WriterPreviousTextAsync(WriterPreviousTextParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterPreviousText>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterPreviousText));

    public Task<ProseDone> WriterDismissGateFindingAsync(WriterDismissGateFindingParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterDismissGateFinding));

    public Task<WriterSessions> WriterSessionsAsync(WriterSessionsParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterSessions>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterSessions));

    public Task<WriterBeatCreated> WriterSplitAsync(WriterSplitParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterBeatCreated>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterSplit));

    public Task<WriterBeatInserted> WriterInsertAsync(WriterInsertParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterBeatInserted>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterInsert));

    public Task<ProseDone> WriterMoveAsync(WriterMoveParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterMove));

    public Task<ProseDone> WriterJoinAsync(WriterJoinParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterJoin));

    public Task<ProseDone> WriterDeleteAsync(WriterDeleteParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterDelete));

    public Task<WriterSweepReport> WriterSweepAsync(WriterSweepParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterSweepReport>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterSweep));

    public Task<WriterEntitySearch> WriterSearchEntitiesAsync(WriterSearchEntitiesParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterEntitySearch>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterSearchEntities));

    public Task<WriterExportResult> WriterExportAsync(WriterExportParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterExportResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterExport));

    public Task<ReadBooks> ReadBooksAsync(ReadBooksParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ReadBooks>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ReadBooks));

    public Task<ReadPages> ReadPagesAsync(ReadPagesParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ReadPages>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ReadPages));

    public Task<ProseDone> ReadMarkAsync(ReadMarkParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ReadMark));

    public Task<ReadMarks> ReadMarksAsync(ReadMarksParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ReadMarks>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.ReadMarks));
}

/// <summary>The Prose Bridge's own JSON-RPC error codes (apps use 2000 up; see <see cref="HostMethodException"/>).</summary>
public static class ProseBridgeErrors
{
    /// <summary>The method is declared in the contract but its implementing ticket has not landed yet.</summary>
    public const int NotImplemented = 2001;

    /// <summary>The <see cref="NotImplemented"/> error for <paramref name="method"/>; its data carries the method name.</summary>
    public static HostMethodException NotYetImplemented(string method) =>
        new(NotImplemented, $"{method} is declared in the Prose contract but not implemented yet.", new { method });
}
