using System.Text.Json;
using MindAttic.Components.Electron.Host;
using Microsoft.EntityFrameworkCore;
using Prose.Core.Data.Entities;
using Prose.Core.Services.Discussion;
using Prose.Core.Ui;
using Prose.Hub.Bridge.Generated;

namespace Prose.Hub.Hosting;

/// <summary>
/// The discuss methods of the generated <see cref="IProseMethods"/> contract (PRS-T1576), each a thin call into
/// <see cref="DiscussionUiService"/>, resolved from the call's own scope like WriterService. An answer streams to the
/// session that asked as <c>discuss.delta</c> events. Cancelling the call, or closing the window, stops the model call;
/// the question already stored stays in the thread.
/// </summary>
public sealed partial class ProseBridgeMethods
{
    private const int MaxAudioPathLength = 512;

    private DiscussionUiService Discuss => services.GetRequiredService<DiscussionUiService>();

    /// <summary>Every thread on a beat, re-anchored against the beat as it stands now (DiscussionUiService.ForBeatAsync).</summary>
    public async Task<DiscussThreads> DiscussForBeatAsync(DiscussForBeatParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        var rows = await Discuss.ForBeatAsync(bookNodeId, beatId, cancellationToken);
        return new DiscussThreads(rows.Select(r => new DiscussThreadRow(
            ToContract(r.Thread),
            new DiscussAnchor(CamelCase(r.Anchor.Outcome), r.Anchor.Start, r.Anchor.End, r.Anchor.Found),
            r.TurnCount,
            r.LastLine)).ToList());
    }

    /// <summary>A thread's turns, oldest first (DiscussionUiService.TurnsAsync).</summary>
    public async Task<DiscussTurns> DiscussTurnsAsync(DiscussTurnsParams parameters, CancellationToken cancellationToken)
    {
        var thread = await RequireThreadAsync(BridgeIds.Parse(parameters.ThreadId, "threadId"), cancellationToken);
        var turns = await Discuss.TurnsAsync(thread.Id, cancellationToken);
        return new DiscussTurns(turns.Select(t => new DiscussTurn(
            t.Role, t.Blocks.Select(ToContract).ToList(), BridgeTimes.Format(t.At), t.Cost, t.Spoken)).ToList());
    }

    /// <summary>
    /// Opens a thread on a selected passage and answers its first question; thread is null when the selection is no
    /// longer in the beat (DiscussionUiService.StartAsync).
    /// </summary>
    public async Task<DiscussStartResult> DiscussStartAsync(DiscussStartParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        var span = Required(parameters.Span, "span");
        if (string.IsNullOrWhiteSpace(span.Quote)) throw BridgeParams.Invalid("span.quote", "is required.");
        var question = DiscussQuestion(parameters.Question);
        var intent = DiscussIntent(parameters.Intent);
        var inputMode = DiscussInputMode(parameters.InputMode);
        var audioPath = DiscussAudioPath(parameters.AudioPath);

        var thread = await AnswerAsync(ProseMethodNames.DiscussStart, () => Discuss.StartAsync(
            bookNodeId, beatId,
            new DiscussionUiService.ProseEditorSpan(span.Quote, span.Prefix ?? "", span.Suffix ?? ""),
            question, intent, inputMode, audioPath, DiscussDeltas(parameters.RequestId), cancellationToken), cancellationToken);
        return new DiscussStartResult(thread is null ? null : ToContract(thread));
    }

    /// <summary>Asks a follow-up on a thread (DiscussionUiService.AskAsync).</summary>
    public async Task<ProseDone> DiscussAskAsync(DiscussAskParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        var threadId = BridgeIds.Parse(parameters.ThreadId, "threadId");
        var question = DiscussQuestion(parameters.Question);
        var intent = DiscussIntent(parameters.Intent);
        var inputMode = DiscussInputMode(parameters.InputMode);
        var audioPath = DiscussAudioPath(parameters.AudioPath);
        await RequireThreadAsync(threadId, bookNodeId, beatId, cancellationToken);

        return await AnswerAsync(ProseMethodNames.DiscussAsk, async () =>
        {
            await Discuss.AskAsync(bookNodeId, beatId, threadId, question, intent, inputMode, audioPath,
                DiscussDeltas(parameters.RequestId), cancellationToken);
            return new ProseDone(true);
        }, cancellationToken);
    }

    /// <summary>One proposal, with whether it was applied; null when there is none (DiscussionUiService.ProposalAsync).</summary>
    public async Task<DiscussProposalResult> DiscussProposalAsync(DiscussProposalParams parameters, CancellationToken cancellationToken)
    {
        var proposal = await Discuss.ProposalAsync(BridgeIds.Parse(parameters.ProposalId, "proposalId"), cancellationToken);
        return new DiscussProposalResult(proposal is null ? null : new DiscussProposal(
            BridgeIds.Format(proposal.Id), proposal.Replacement, proposal.Status, proposal.Applied, proposal.Blocker));
    }

    /// <summary>
    /// Writes an approved proposal and reviews what it left disagreeing (DiscussionUiService.ApproveAsync). A beat that
    /// changed under the proposal, and a second approve of the same one, answer a refusal and write nothing.
    /// </summary>
    public async Task<DiscussSpanWriteOutcome> DiscussApproveAsync(DiscussApproveParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        var threadId = BridgeIds.Parse(parameters.ThreadId, "threadId");
        var proposalId = BridgeIds.Parse(parameters.ProposalId, "proposalId");
        await RequireThreadAsync(threadId, bookNodeId, beatId, cancellationToken);
        var (proposalThreadId, proposalBeatId) = await RequireProposalAsync(proposalId, cancellationToken);
        if (proposalThreadId != threadId || proposalBeatId != beatId) throw ProposalGone(proposalId);

        // Not cancellable from here: a window closed between the beat's write and the end of the call would put the
        // proposal back to proposed, and it could then be written a second time.
        cancellationToken.ThrowIfCancellationRequested();
        var outcome = await Discuss.ApproveAsync(bookNodeId, beatId, threadId, proposalId, CancellationToken.None);
        return new DiscussSpanWriteOutcome(
            outcome.Applied, outcome.NewText, outcome.Reason, CamelCase(outcome.Refusal), outcome.RemovedText);
    }

    /// <summary>Rejects a proposal; one already handled is left as it is (DiscussionUiService.RejectProposalAsync).</summary>
    public async Task<ProseDone> DiscussRejectAsync(DiscussRejectParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var proposalId = BridgeIds.Parse(parameters.ProposalId, "proposalId");
        var (threadId, _) = await RequireProposalAsync(proposalId, cancellationToken);
        var thread = await RequireThreadAsync(threadId, cancellationToken);
        if (thread.BookNodeId != bookNodeId) throw ProposalGone(proposalId);
        await Discuss.RejectProposalAsync(bookNodeId, proposalId, cancellationToken);
        return new ProseDone(true);
    }

    /// <summary>The whole conversation as markdown; null when the thread is gone (DiscussionUiService.ExportThreadAsync).</summary>
    public async Task<DiscussExport> DiscussExportAsync(DiscussExportParams parameters, CancellationToken cancellationToken) =>
        new(await Discuss.ExportThreadAsync(
            BridgeIds.Parse(parameters.BookNodeId, "bookNodeId"), BridgeIds.Parse(parameters.ThreadId, "threadId"), cancellationToken));

    /// <summary>Marks a thread resolved (DiscussionUiService.ResolveAsync).</summary>
    public async Task<ProseDone> DiscussResolveAsync(DiscussResolveParams parameters, CancellationToken cancellationToken)
    {
        var thread = await RequireThreadAsync(BridgeIds.Parse(parameters.ThreadId, "threadId"), cancellationToken);
        await Discuss.ResolveAsync(thread.Id, cancellationToken);
        return new ProseDone(true);
    }

    /// <summary>Reopens a resolved thread (DiscussionUiService.ReopenAsync).</summary>
    public async Task<ProseDone> DiscussReopenAsync(DiscussReopenParams parameters, CancellationToken cancellationToken)
    {
        var thread = await RequireThreadAsync(BridgeIds.Parse(parameters.ThreadId, "threadId"), cancellationToken);
        await Discuss.ReopenAsync(thread.Id, cancellationToken);
        return new ProseDone(true);
    }

    /// <summary>
    /// Runs one exchange with the model and types its failures. A provider's own message can quote the request or part
    /// of a key, and the Hub's log lines go out as observer.log events, so neither the error nor the log carries it.
    /// </summary>
    private async Task<T> AnswerAsync<T>(string method, Func<Task<T>> exchange, CancellationToken cancellationToken)
    {
        try
        {
            return await exchange();
        }
        catch (DiscussionUiService.NoCredentialsException ex)
        {
            throw new HostMethodException(ProseBridgeErrors.NoCredentials, ex.Message);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            // Whatever the abandoned request threw, the caller stopped it: the host answers Cancelled.
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or IOException or JsonException
            or TimeoutException or OperationCanceledException)
        {
            var status = (int?)(ex as HttpRequestException)?.StatusCode;
            logger.LogWarning("{Method}: the model could not answer ({Failure}, HTTP status {Status})", method, ex.GetType().Name, status);
            throw new HostMethodException(ProseBridgeErrors.AnswerFailed,
                "The assistant could not answer. Your question is kept in the thread; try again.", new { status });
        }
    }

    /// <summary>Sends each piece of an answer to the calling session only; null (the buffered path) when no id was sent.</summary>
    private Func<string, Task>? DiscussDeltas(string? requestId)
    {
        if (string.IsNullOrEmpty(requestId) || call.Context?.Session is not { } session || !session.Has("events")) return null;
        return text =>
        {
            session.Notify("event." + ProseEventNames.DiscussDelta, JsonSerializer.SerializeToNode(new DiscussDeltaEvent(requestId, text)));
            return Task.CompletedTask;
        };
    }

    /// <summary>The thread, or a typed <see cref="JsonRpcErrorCodes.NotFound"/> error when it is gone.</summary>
    private async Task<DiscussionThread> RequireThreadAsync(Guid threadId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        return await db.DiscussionThreads.AsNoTracking().FirstOrDefaultAsync(t => t.Id == threadId, cancellationToken)
            ?? throw ThreadGone(threadId);
    }

    /// <summary>The same, for a thread that must also be on this beat of this book.</summary>
    private async Task RequireThreadAsync(Guid threadId, Guid bookNodeId, Guid beatId, CancellationToken cancellationToken)
    {
        var thread = await RequireThreadAsync(threadId, cancellationToken);
        if (thread.BookNodeId != bookNodeId || thread.BeatId != beatId) throw ThreadGone(threadId);
    }

    /// <summary>
    /// The thread and beat of a discussion's proposal. ChangeProposals also holds canon, entity and structural
    /// proposals, which these methods must not touch: those answer not found, as a missing one does.
    /// </summary>
    private async Task<(Guid ThreadId, Guid BeatId)> RequireProposalAsync(Guid proposalId, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
        var proposal = await db.ChangeProposals.AsNoTracking()
            .Where(p => p.Id == proposalId)
            .Select(p => new { p.Target, p.RequestId })
            .FirstOrDefaultAsync(cancellationToken);
        return proposal is not null && ProposalService.ParseBeatId(proposal.Target) is { } beatId
            && Guid.TryParse(proposal.RequestId, out var threadId)
            ? (threadId, beatId)
            : throw ProposalGone(proposalId);
    }

    private static HostMethodException ThreadGone(Guid threadId) =>
        new(JsonRpcErrorCodes.NotFound, "The discussion no longer exists.", new { threadId = BridgeIds.Format(threadId) });

    private static HostMethodException ProposalGone(Guid proposalId) =>
        new(JsonRpcErrorCodes.NotFound, "The proposal no longer exists.", new { proposalId = BridgeIds.Format(proposalId) });

    private static string DiscussQuestion(string? question) =>
        string.IsNullOrWhiteSpace(question) ? throw BridgeParams.Invalid("question", "is required.") : question.Trim();

    private static string DiscussIntent(string? intent) =>
        intent is DiscussionIntent.Clarify or DiscussionIntent.Edit or DiscussionIntent.Auto
            ? intent
            : throw BridgeParams.Invalid("intent", "must be clarify, edit or auto.");

    private static string DiscussInputMode(string? inputMode) => inputMode switch
    {
        null => DiscussionInputMode.Typed,
        DiscussionInputMode.Typed or DiscussionInputMode.Voice => inputMode,
        _ => throw BridgeParams.Invalid("inputMode", "must be typed or voice."),
    };

    private static string? DiscussAudioPath(string? audioPath) =>
        audioPath is { Length: > MaxAudioPathLength }
            ? throw BridgeParams.Invalid("audioPath", $"must be {MaxAudioPathLength} characters or fewer.")
            : audioPath;

    private static string CamelCase<T>(T value) where T : struct, Enum => JsonNamingPolicy.CamelCase.ConvertName(value.ToString());

    private static DiscussThread ToContract(DiscussionThread t) => new(
        BridgeIds.Format(t.Id),
        BridgeIds.Format(t.BookNodeId),
        t.TargetKind,
        BridgeIds.Format(t.TargetId),
        t.TargetField,
        t.BeatId is { } beatId ? BridgeIds.Format(beatId) : null,
        t.AnchorQuote,
        t.AnchorPrefix,
        t.AnchorSuffix,
        t.AnchorStart,
        t.AnchorEnd,
        t.State,
        t.Title);

    private static DiscussBlock ToContract(DiscussionBlock block) => block switch
    {
        DiscussionBlock.Text b => new(DiscussBlockType.Text, Markdown: b.Markdown),
        DiscussionBlock.Quote b => new(DiscussBlockType.Quote, BeatId: BridgeIds.Format(b.BeatId), Excerpt: b.Excerpt, Label: b.Label),
        DiscussionBlock.Choice b => new(DiscussBlockType.Choice, Question: b.Question,
            Options: b.Options.Select(o => new DiscussChoiceOption(o.Label, o.Detail)).ToList(), MultiSelect: b.MultiSelect),
        DiscussionBlock.Proposal b => new(DiscussBlockType.Proposal, ProposalId: BridgeIds.Format(b.ProposalId)),
        DiscussionBlock.Confirm b => new(DiscussBlockType.Confirm, Restatement: b.Restatement, Steps: b.Steps, Caution: b.Caution),
        DiscussionBlock.Table b => new(DiscussBlockType.Table, Columns: b.Columns, Rows: b.Rows, Caption: b.Caption),
        DiscussionBlock.Chart b => new(DiscussBlockType.Chart, Title: b.Title,
            Bars: b.Bars.Select(x => new DiscussChartBar(x.Label, x.Value)).ToList(), Unit: b.Unit),
        // A block type this contract does not know yet is shown as a note, like a turn that could not be read.
        _ => new(DiscussBlockType.Text, Markdown: "*(This part of the turn could not be shown.)*"),
    };
}
