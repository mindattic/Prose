using Prose.Hub.Contracts;

namespace Prose.ObserverUi;

/// <summary>
/// Every read the observer tabs make against the Hub. <see cref="ObserverHttpClient"/> answers
/// them over HTTP (a host in another process, e.g. Prose.Maui); the Hub registers its own
/// in-process <c>ObserverQueries</c> over it, so its own /app UI never makes the round trip.
/// </summary>
public interface IObserverQueries
{
    Task<List<LogLineDto>> GetRecentLogsAsync(int take = 200);
    Task<List<DcmRunDto>> GetDcmRunsAsync(int take = 50);
    Task<List<DcmBeatDto>> GetDcmRunBeatsAsync(Guid runId);
    Task<string?> GetDcmRunPayloadAsync(Guid runId);
    Task<List<LogSearchResultDto>> SearchLogsAsync(string? since, string? severity, string? text, int take = 200);
    Task<List<CommandLedgerDto>> GetCommandLogAsync(int take = 20);
    Task<List<DecisionLedgerDto>> GetDecisionLogAsync(int take = 20);
    Task<ReadBeatsResultDto?> ReadBeatsAsync(string idOrSlug, int? from, int? to);
    Task<List<RepositoryTypeCountDto>> ListRepositoryTypesAsync();
    Task<BrowseRepositoryResultDto?> BrowseRepositoryAsync(string type, string? search, int page, int pageSize);
    Task<BeatArchiveDto?> GetBeatArchiveAsync(string beatId);
}
