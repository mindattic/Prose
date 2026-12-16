using MindAttic.Components.Electron.Host;
using Prose.Hub.Bridge.Generated;

namespace Prose.Hub.Hosting;

/// <summary>
/// The writer and read methods of the generated <see cref="IProseMethods"/> contract, declared by PRS-T1681 ahead of
/// their implementations (writer: PRS-T1565 and the Writer window stories; read: PRS-T1584), and the wiki, texts,
/// discuss, findings and ledger methods declared by PRS-T1682. Until each lands it
/// answers a typed <see cref="ProseBridgeErrors.NotImplemented"/> error naming the method, so a client sees a clear
/// failure instead of an unknown method. Each implementing ticket deletes its stub here and adds the real method in
/// its namespace's own partial file.
/// </summary>
public sealed partial class ProseBridgeMethods
{
    public Task<WriterSaveResult> WriterSaveAsync(WriterSaveParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterSaveResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterSave));

    public Task<ProseDone> WriterSetIntentAsync(WriterSetIntentParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterSetIntent));

    public Task<WriterSaveGateResult> WriterSaveGateAsync(WriterSaveGateParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterSaveGateResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterSaveGate));

    public Task<WriterBookCheckResult> WriterCheckBookAsync(WriterCheckBookParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WriterBookCheckResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterCheckBook));

    public Task<ProseDone> WriterDismissGateFindingAsync(WriterDismissGateFindingParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WriterDismissGateFinding));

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

    public Task<WikiRepositories> WikiRepositoriesAsync(WikiRepositoriesParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WikiRepositories>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WikiRepositories));

    public Task<WikiEntityList> WikiEntitiesAsync(WikiEntitiesParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WikiEntityList>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WikiEntities));

    public Task<WikiResolveResult> WikiResolveAsync(WikiResolveParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WikiResolveResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WikiResolve));

    public Task<WikiRouteResult> WikiRouteAsync(WikiRouteParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WikiRouteResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WikiRoute));

    public Task<WikiPreviewResult> WikiPreviewAsync(WikiPreviewParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WikiPreviewResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WikiPreview));

    public Task<WikiPageResult> WikiPageAsync(WikiPageParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WikiPageResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WikiPage));

    public Task<WikiVersions> WikiVersionsAsync(WikiVersionsParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WikiVersions>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WikiVersions));

    public Task<WikiDiff> WikiDiffAsync(WikiDiffParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WikiDiff>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WikiDiff));

    public Task<WikiSaveOutcome> WikiSaveAsync(WikiSaveParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WikiSaveOutcome>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WikiSave));

    public Task<WikiMentionCount> WikiMentionCountAsync(WikiMentionCountParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WikiMentionCount>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WikiMentionCount));

    public Task<WikiContradictionScan> WikiScanContradictionsAsync(WikiScanContradictionsParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<WikiContradictionScan>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.WikiScanContradictions));

    public Task<TextsUniverses> TextsUniversesAsync(TextsUniversesParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<TextsUniverses>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.TextsUniverses));

    public Task<TextsList> TextsListAsync(TextsListParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<TextsList>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.TextsList));

    public Task<TextsQueue> TextsQueueAsync(TextsQueueParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<TextsQueue>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.TextsQueue));

    public Task<TextsRecordResult> TextsRecordAsync(TextsRecordParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<TextsRecordResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.TextsRecord));

    public Task<TextsFindings> TextsFindingsAsync(TextsFindingsParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<TextsFindings>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.TextsFindings));

    public Task<TextsActionResult> TextsApproveAsync(TextsApproveParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<TextsActionResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.TextsApprove));

    public Task<TextsBulkResult> TextsPreviewBulkApproveAsync(TextsPreviewBulkApproveParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<TextsBulkResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.TextsPreviewBulkApprove));

    public Task<TextsBulkResult> TextsBulkApproveAsync(TextsBulkApproveParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<TextsBulkResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.TextsBulkApprove));

    public Task<TextsVerifyResult> TextsVerifyAsync(TextsVerifyParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<TextsVerifyResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.TextsVerify));

    public Task<ProseDone> TextsTriageAsync(TextsTriageParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.TextsTriage));

    public Task<ProseDone> TextsDismissAsync(TextsDismissParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.TextsDismiss));

    public Task<DiscussThreads> DiscussForBeatAsync(DiscussForBeatParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<DiscussThreads>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.DiscussForBeat));

    public Task<DiscussTurns> DiscussTurnsAsync(DiscussTurnsParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<DiscussTurns>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.DiscussTurns));

    public Task<DiscussStartResult> DiscussStartAsync(DiscussStartParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<DiscussStartResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.DiscussStart));

    public Task<ProseDone> DiscussAskAsync(DiscussAskParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.DiscussAsk));

    public Task<DiscussProposalResult> DiscussProposalAsync(DiscussProposalParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<DiscussProposalResult>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.DiscussProposal));

    public Task<DiscussSpanWriteOutcome> DiscussApproveAsync(DiscussApproveParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<DiscussSpanWriteOutcome>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.DiscussApprove));

    public Task<ProseDone> DiscussRejectAsync(DiscussRejectParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.DiscussReject));

    public Task<DiscussExport> DiscussExportAsync(DiscussExportParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<DiscussExport>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.DiscussExport));

    public Task<ProseDone> DiscussResolveAsync(DiscussResolveParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.DiscussResolve));

    public Task<ProseDone> DiscussReopenAsync(DiscussReopenParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.DiscussReopen));

    public Task<FindingsList> FindingsForBookAsync(FindingsForBookParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<FindingsList>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.FindingsForBook));

    public Task<ProseDone> FindingsTriageAsync(FindingsTriageParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.FindingsTriage));

    public Task<ProseDone> FindingsDismissAsync(FindingsDismissParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<ProseDone>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.FindingsDismiss));

    public Task<LedgerLoad> LedgerLoadAsync(LedgerLoadParams parameters, CancellationToken cancellationToken) =>
        Task.FromException<LedgerLoad>(ProseBridgeErrors.NotYetImplemented(ProseMethodNames.LedgerLoad));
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
