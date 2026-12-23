using System.Text.Json;
using MindAttic.Components.Electron.Host;
using Prose.Core.Services;
using Prose.Core.Ui;
using Prose.Hub.Bridge.Generated;

namespace Prose.Hub.Hosting;

/// <summary>
/// The game texts methods of the generated <see cref="IProseMethods"/> contract (PRS-T1615), each a thin call into
/// <see cref="TextsUiService"/>, resolved from the call's own scope. Approval stays the author's action: texts.approve
/// and texts.bulkApprove run only when called and record the name the caller gives; a missing name, unknown text or
/// non-draft version comes back in the result's errors, as the service reports it.
/// </summary>
public sealed partial class ProseBridgeMethods
{
    private TextsUiService Texts => services.GetRequiredService<TextsUiService>();

    /// <summary>Every universe that has game texts (TextsUiService.ListUniversesAsync).</summary>
    public async Task<TextsUniverses> TextsUniversesAsync(TextsUniversesParams parameters, CancellationToken cancellationToken)
    {
        var universes = await Texts.ListUniversesAsync(cancellationToken);
        return new TextsUniverses(universes.Select(u => new TextsUniverse(
            u.Slug, u.Name, u.Total, u.ByStatus.ToDictionary(s => s.Key, s => (long)s.Value), u.Pending)).ToList());
    }

    /// <summary>A universe's texts at their newest version, filtered (TextsUiService.ListTextsAsync).</summary>
    public async Task<TextsList> TextsListAsync(TextsListParams parameters, CancellationToken cancellationToken)
    {
        var rows = await InKnownUniverse(() => Texts.ListTextsAsync(parameters.Universe, parameters.Kind, parameters.Key,
            parameters.Entity, parameters.Status, cancellationToken));
        return new TextsList(rows.Select(ToContract).ToList());
    }

    /// <summary>Every pending draft, grouped by kind (TextsUiService.QueueAsync).</summary>
    public async Task<TextsQueue> TextsQueueAsync(TextsQueueParams parameters, CancellationToken cancellationToken)
    {
        var groups = await InKnownUniverse(() => Texts.QueueAsync(parameters.Universe, cancellationToken));
        return new TextsQueue(groups.Select(g => new TextsQueueGroup(
            g.Kind, g.Drafts.Select(ToContract).ToList(), g.WithFindings)).ToList());
    }

    /// <summary>Every version of one text; record is null when there is no such text (TextsUiService.GetRecordAsync).</summary>
    public async Task<TextsRecordResult> TextsRecordAsync(TextsRecordParams parameters, CancellationToken cancellationToken)
    {
        var record = await InKnownUniverse(() => Texts.GetRecordAsync(parameters.Universe, parameters.Id, cancellationToken));
        return new TextsRecordResult(record is null ? null : ToContract(record));
    }

    /// <summary>Every finding filed on one text (TextsUiService.Findings).</summary>
    public Task<TextsFindings> TextsFindingsAsync(TextsFindingsParams parameters, CancellationToken cancellationToken)
    {
        // A blank id would widen the service's lookup to the whole universe.
        if (string.IsNullOrWhiteSpace(parameters.Id)) throw InvalidTextsParam("id", "id must name a text.");
        return Task.FromResult(new TextsFindings(Texts.Findings(parameters.Universe, parameters.Id).Select(f => new TextsFindingRow(
            f.Id, f.TextId, f.Version, f.Category, f.Severity, f.Status, f.Summary, f.Snippet,
            BridgeTimes.Format(f.DetectedAt), FormatTime(f.ResolvedAt))).ToList()));
    }

    /// <summary>The author approves one version (TextsUiService.ApproveAsync).</summary>
    public async Task<TextsActionResult> TextsApproveAsync(TextsApproveParams parameters, CancellationToken cancellationToken)
    {
        if (parameters.Version is < 1 or > int.MaxValue) throw InvalidTextsParam("version", "version must be a text version number.");
        var result = await Texts.ApproveAsync(parameters.Universe, parameters.Id, (int)parameters.Version, parameters.By, cancellationToken);
        return new TextsActionResult(result.Ids, result.Errors, result.Findings.Select(ToContract).ToList(), result.Success);
    }

    /// <summary>What a bulk approve would do, changing nothing (TextsUiService.PreviewBulkApproveAsync).</summary>
    public async Task<TextsBulkResult> TextsPreviewBulkApproveAsync(TextsPreviewBulkApproveParams parameters, CancellationToken cancellationToken) =>
        ToContract(await Texts.PreviewBulkApproveAsync(parameters.Universe, parameters.Kind, parameters.By, cancellationToken));

    /// <summary>The author approves every pending draft of one kind (TextsUiService.BulkApproveAsync).</summary>
    public async Task<TextsBulkResult> TextsBulkApproveAsync(TextsBulkApproveParams parameters, CancellationToken cancellationToken) =>
        ToContract(await Texts.BulkApproveAsync(parameters.Universe, parameters.Kind, parameters.By, cancellationToken));

    /// <summary>Runs the verifiers on one text or the whole universe; writes findings only (TextsUiService.VerifyAsync).</summary>
    public async Task<TextsVerifyResult> TextsVerifyAsync(TextsVerifyParams parameters, CancellationToken cancellationToken)
    {
        var result = await InKnownUniverse(() => Texts.VerifyAsync(parameters.Universe, parameters.Id, cancellationToken));
        return new TextsVerifyResult(result.Universe, result.TextsChecked, result.VersionsChecked,
            result.Findings.Select(ToContract).ToList(), result.Errors, result.Success);
    }

    /// <summary>Marks a text finding triaged (TextsUiService.Triage).</summary>
    public Task<ProseDone> TextsTriageAsync(TextsTriageParams parameters, CancellationToken cancellationToken) =>
        FindingDone(Texts.Triage(parameters.FindingId), parameters.FindingId);

    /// <summary>Dismisses a text finding (TextsUiService.Dismiss).</summary>
    public Task<ProseDone> TextsDismissAsync(TextsDismissParams parameters, CancellationToken cancellationToken) =>
        FindingDone(Texts.Dismiss(parameters.FindingId), parameters.FindingId);

    private static Task<ProseDone> FindingDone(bool found, long findingId) =>
        found ? Task.FromResult(new ProseDone(true)) : throw InvalidTextsParam("findingId", $"There is no finding {findingId}.");

    /// <summary>Runs <paramref name="call"/>, answering the service's "unknown universe" as a typed invalid-params error.</summary>
    private static async Task<T> InKnownUniverse<T>(Func<Task<T>> call)
    {
        try
        {
            return await call();
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("unknown universe", StringComparison.Ordinal))
        {
            throw InvalidTextsParam("universe", ex.Message);
        }
    }

    private static HostMethodException InvalidTextsParam(string field, string message) =>
        new(JsonRpcErrorCodes.InvalidParams, message, new { fields = new[] { field } });

    private static string? FormatTime(DateTime? time) => time is { } t ? BridgeTimes.Format(t) : null;

    private static TextsRow ToContract(TextsUiService.TextRow r) => new(
        r.Id, r.Kind, r.Key, r.Status, r.Version, r.LiveVersion, r.DraftVersion, r.Title, r.About, r.Speakers,
        r.Place, r.Order, r.Chapter, r.OpenFindings, r.WorstSeverity);

    private static TextsRecord ToContract(ProseTextService.TextRecord r) => new(
        r.Id, r.Universe, r.Kind, r.Retired, r.RetiredBy, FormatTime(r.RetiredAt), r.Versions.Select(ToContract).ToList());

    private static TextsVersion ToContract(ProseTextService.TextVersion v) => new(
        v.Version, v.Status, v.Key, v.About, v.Speakers,
        v.Context is { } c ? new TextsContext(c.Place, c.Chapter, c.Order, c.Trigger, c.After) : null,
        v.Payload.ValueKind == JsonValueKind.Undefined ? "null" : v.Payload.GetRawText(),
        v.Hash, BridgeTimes.Format(v.CreatedAt), v.CreatedBy, v.Batch,
        v.ApprovedBy, FormatTime(v.ApprovedAt), v.PublishedBy, FormatTime(v.PublishedAt));

    private static TextsFinding ToContract(ProseTextVerifier.TextFinding f) => new(
        f.TextId, f.Version, f.Family, f.Code, f.Category.ToString(), f.Severity.ToString(), f.Summary, f.Snippet);

    private static TextsBulkResult ToContract(ProseTextService.BulkResult r) => new(
        r.DryRun, r.Kind, r.Approved.Select(ToContract).ToList(), r.Published.Select(ToContract).ToList(),
        r.Refused.Select(x => new TextsBulkRefusal(x.Id, x.Key, x.Version, x.Errors)).ToList(),
        r.Errors, r.Findings.Select(ToContract).ToList(), r.Success);

    private static TextsBulkItem ToContract(ProseTextService.BulkItem i) => new(
        i.Id, i.Kind, i.Key, i.Version, i.Hash, i.From, i.To);
}
