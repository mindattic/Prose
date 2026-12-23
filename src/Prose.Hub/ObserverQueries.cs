using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Prose.Core.Data;
using Prose.Core.Data.Entities;
using Prose.Core.Services;
using Prose.Hub.Contracts;
using Prose.Hub.Logging;
using Prose.ObserverUi;

namespace Prose.Hub;

/// <summary>
/// The Hub's in-process answer to every query Prose.ObserverUi makes (PRS-T1546): the same
/// logic the /api/logs/recent, /api/dcm/runs* endpoints and the MCP ledger/node/repository/
/// beat-archive tools run, called directly instead of over a loopback HTTP round trip. The
/// endpoints in Program.cs call the shared row/payload methods here, so there is one code
/// path. Registered scoped over <see cref="ObserverHttpClient"/> (which stays for out-of-process
/// hosts). MCP-backed reads go through <see cref="ToolDispatch.InvokeCoreAsync"/> so the
/// argument binding and universe rules are identical; unlike the HTTP route they write no
/// command-ledger row (an observer refresh is not a command).
/// </summary>
public sealed class ObserverQueries(
    IServiceProvider sp,
    IDbContextFactory<ProseDbContext> dbFactory,
    RingBufferLoggerProvider logs) : IObserverQueries
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);

    // ── Shared with the /api endpoints ───────────────────────────────────────

    public IReadOnlyList<LogLineDto> RecentLogs(int take) => logs.Recent(take <= 0 ? 200 : take);

    public async Task<List<DcmRun>> DcmRunRowsAsync(int? take)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.DcmRuns.AsNoTracking()
            .OrderByDescending(r => r.StartedAt)
            .Take(take is > 0 ? take.Value : 50)
            .ToListAsync();
    }

    public async Task<List<DcmBeatSnapshot>> DcmBeatRowsAsync(Guid runId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        return await db.DcmBeatSnapshots.AsNoTracking()
            .Where(b => b.RunId == runId)
            .OrderBy(b => b.BeatIndex)
            .ToListAsync();
    }

    /// <summary>The live-push payload rebuilt from persisted snapshots; null if the run is unknown.</summary>
    public async Task<string?> DcmPayloadJsonAsync(Guid runId)
    {
        await using var db = await dbFactory.CreateDbContextAsync();
        var run = await db.DcmRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId);
        if (run == null) return null;

        var rows = await DcmBeatRowsAsync(runId);
        var snapshots = rows.Select(r =>
        {
            var docs = JsonSerializer.Deserialize<List<DcmVisualizationService.DocEntry>>(r.FullActiveSetJson ?? r.DocsJson) ?? [];
            return new DcmVisualizationService.BeatSnapshot(r.BeatIndex, r.BeatTitle, docs);
        }).ToList();
        return DcmVisualizationService.BuildPayloadJson(run.NodeSlug, snapshots);
    }

    // ── IObserverQueries ─────────────────────────────────────────────────────

    public Task<List<LogLineDto>> GetRecentLogsAsync(int take = 200) => Task.FromResult(RecentLogs(take).ToList());

    public async Task<List<DcmRunDto>> GetDcmRunsAsync(int take = 50) =>
        (await DcmRunRowsAsync(take)).Select(r => new DcmRunDto(
            r.Id, r.NodeId, r.NodeSlug, r.Label, r.DocContextEnabled, r.StartedAt, r.EndedAt,
            r.BaselineScore, r.BaselineFlow, r.FinalScore, r.FinalFlow)).ToList();

    // The rows hold the docs and entities as JSON columns.
    public async Task<List<DcmBeatDto>> GetDcmRunBeatsAsync(Guid runId) =>
        (await DcmBeatRowsAsync(runId)).Select(b => new DcmBeatDto(
            b.RunId, b.BeatIndex, b.BeatId, b.BeatTitle, b.StartedAt, b.DurationMs, b.ProseChars,
            JsonSerializer.Deserialize<List<DcmDocLoadDto>>(b.DocsJson, JsonOpts) ?? [],
            JsonSerializer.Deserialize<List<DcmEntityLoadDto>>(b.EntitiesJson, JsonOpts) ?? [])).ToList();

    public Task<string?> GetDcmRunPayloadAsync(Guid runId) => DcmPayloadJsonAsync(runId);

    public async Task<List<LogSearchResultDto>> SearchLogsAsync(string? since, string? severity, string? text, int take = 200) =>
        await InvokeAsync<List<LogSearchResultDto>>("LedgerTools", "SearchLogs", new { since, severity, text, take })
        ?? throw new InvalidOperationException("LedgerTools.SearchLogs returned no data.");

    public async Task<List<CommandLedgerDto>> GetCommandLogAsync(int take = 20) =>
        await InvokeAsync<List<CommandLedgerDto>>("LedgerTools", "CommandLog", new { take })
        ?? throw new InvalidOperationException("LedgerTools.CommandLog returned no data.");

    public async Task<List<DecisionLedgerDto>> GetDecisionLogAsync(int take = 20) =>
        await InvokeAsync<List<DecisionLedgerDto>>("LedgerTools", "DecisionLog", new { take })
        ?? throw new InvalidOperationException("LedgerTools.DecisionLog returned no data.");

    public Task<ReadBeatsResultDto?> ReadBeatsAsync(string idOrSlug, int? from, int? to) =>
        TryInvokeAsync<ReadBeatsResultDto>("NodeTools", "ReadBeats", new { idOrSlug, from, to }, "total");

    public async Task<List<RepositoryTypeCountDto>> ListRepositoryTypesAsync() =>
        await TryInvokeAsync<List<RepositoryTypeCountDto>>("RepositoryTools", "BrowseRepository", new { }, null) ?? [];

    public Task<BrowseRepositoryResultDto?> BrowseRepositoryAsync(string type, string? search, int page, int pageSize) =>
        TryInvokeAsync<BrowseRepositoryResultDto>("RepositoryTools", "BrowseRepository", new { type, search, page, pageSize }, "total");

    public Task<BeatArchiveDto?> GetBeatArchiveAsync(string beatId) =>
        TryInvokeAsync<BeatArchiveDto>("BeatArchiveTools", "GetBeatArchive", new { beatId }, "beat");

    // ── Plumbing ─────────────────────────────────────────────────────────────

    private async Task<string> InvokeRawAsync(string toolClass, string method, object args)
    {
        var req = new ToolDispatch.InvokeRequest(toolClass, method, JsonSerializer.SerializeToElement(args, JsonOpts));
        var (_, success, output, error) = await ToolDispatch.InvokeCoreAsync(req, sp);
        if (!success || output == null)
            throw new InvalidOperationException($"{toolClass}.{method} failed: {error ?? "no output"}");
        return output;
    }

    private async Task<T?> InvokeAsync<T>(string toolClass, string method, object args) =>
        JsonSerializer.Deserialize<T>(await InvokeRawAsync(toolClass, method, args), JsonOpts);

    /// <summary>Null (not a throw) when the tool reports an "error" payload or lacks the expected
    /// success field, matching <see cref="ObserverHttpClient"/>.</summary>
    private async Task<T?> TryInvokeAsync<T>(string toolClass, string method, object args, string? requiredProperty)
    {
        var raw = await InvokeRawAsync(toolClass, method, args);
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("error", out _)) return default;
                if (requiredProperty != null && !doc.RootElement.TryGetProperty(requiredProperty, out _)) return default;
            }
            return JsonSerializer.Deserialize<T>(raw, JsonOpts);
        }
        catch (JsonException)
        {
            return default;
        }
    }
}
