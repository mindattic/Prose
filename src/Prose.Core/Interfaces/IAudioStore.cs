namespace Prose.Core.Interfaces;

/// <summary>
/// Abstraction over narrated-audio storage. Beat.AudioPath stores a
/// backend-agnostic relative path that <see cref="LocalDiskAudioStore"/> —
/// the only implementation — maps onto <c>{MutableDataDir}/nodes/{slug}/audio/…</c>
/// on local disk (PRS-T1408: Prose runs locally, so the Azure Blob backend
/// and its dual-write companion were dropped).
///
/// One contract for the workbench: it calls <see cref="WriteBeatAsync"/> /
/// <see cref="DeleteAsync"/> / <see cref="ExistsAsync"/> / <see cref="OpenReadAsync"/>
/// / <see cref="ResolveLocalPathAsync"/> without caring where the bytes
/// actually live.
/// </summary>
public interface IAudioStore
{
    /// <summary>True when callers can use absolute file paths (needed by
    /// ffmpeg's concat demuxer). Always true for the local-disk store.</summary>
    bool SupportsLocalPaths { get; }

    /// <summary>Persist one beat's audio bytes and return the relative path
    /// that should be stamped onto Beat.AudioPath. The relative path is
    /// canonical across stores: <c>{slug}/audio/{beatId:N}.{ext}</c>.</summary>
    Task<string> WriteBeatAsync(string nodeSlug, Guid beatId, string extension, byte[] bytes, CancellationToken ct = default);

    /// <summary>Persist a node's combined audio at <c>{slug}/node.{ext}</c>.
    /// Returns the relative path for Node.CombinedAudioPath.</summary>
    Task<string> WriteCombinedAsync(string nodeSlug, string extension, byte[] bytes, CancellationToken ct = default);

    /// <summary>Stream-based variant of <see cref="WriteCombinedAsync"/>.
    /// Lets backends that can sink straight to a file or HTTP body (local-
    /// disk FileStream, blob UploadAsync) avoid materializing a 100+ MB
    /// byte[] on the LOH. The default implementation buffers into memory
    /// and delegates — backends should override for the perf win.</summary>
    async Task<string> WriteCombinedFromStreamAsync(string nodeSlug, string extension, Stream src, CancellationToken ct = default)
    {
        using var ms = new MemoryStream();
        await src.CopyToAsync(ms, ct);
        return await WriteCombinedAsync(nodeSlug, extension, ms.ToArray(), ct);
    }

    /// <summary>Delete a relative path. No-op if absent — callers should not
    /// have to check first.</summary>
    Task DeleteAsync(string relativePath, CancellationToken ct = default);

    /// <summary>True if a relative path resolves to a present resource.</summary>
    Task<bool> ExistsAsync(string relativePath, CancellationToken ct = default);

    /// <summary>Open a readable stream of the bytes at <paramref name="relativePath"/>,
    /// or null when missing. Callers must dispose. Used by the audio HTTP
    /// endpoint when the backend can't hand out direct browser URLs.</summary>
    Task<Stream?> OpenReadAsync(string relativePath, CancellationToken ct = default);

    /// <summary>Resolve a relative path to an absolute local file path, or
    /// null when the backend doesn't keep a local copy (pure blob mode).
    /// ffmpeg-based silence pacing on the combined-audio export needs local
    /// paths; callers must fall back to temp-staging or the naive concat
    /// when this returns null.</summary>
    Task<string?> ResolveLocalPathAsync(string relativePath, CancellationToken ct = default);

    /// <summary>Build a URL the browser can fetch directly. For local-disk
    /// this is the app's auth-proxied API endpoint; for blob it's a
    /// short-lived SAS URL pointing at the blob itself. The optional
    /// <paramref name="cacheBust"/> token (typically Beat.LastRequestId or
    /// UpdatedAt.Ticks) is appended as a query string so a re-record
    /// invalidates the browser cache without a path change.</summary>
    string BuildPlaybackUrl(Guid nodeId, Guid beatId, string relativePath, string? cacheBust = null);

    /// <summary>Last-modified timestamp of the bytes at <paramref name="relativePath"/>,
    /// or null when the file/blob is absent. Used by the bidirectional
    /// reconciliation service to decide which side wins: newer timestamp
    /// is authoritative, ties (within ~2 s tolerance) are no-ops. Local
    /// disk reads File.GetLastWriteTimeUtc; blob reads BlobProperties.LastModified.</summary>
    Task<DateTimeOffset?> GetLastModifiedAsync(string relativePath, CancellationToken ct = default);
}
