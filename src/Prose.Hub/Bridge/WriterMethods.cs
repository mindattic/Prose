using System.Globalization;
using MindAttic.Components.Electron.Host;
using Prose.Core.Ui;
using Prose.Hub.Bridge.Generated;

namespace Prose.Hub.Hosting;

/// <summary>
/// The writer navigation methods of the generated <see cref="IProseMethods"/> contract (PRS-T1565): writer.books,
/// writer.spine, writer.beat, writer.previousText and writer.sessions, each a thin call into
/// <see cref="WriterService"/>. WriterService is resolved from the call's own scope, so its flow-universe pin belongs
/// to this one call and the hub.* methods never build it.
/// </summary>
public sealed partial class ProseBridgeMethods
{
    private WriterService Writer => services.GetRequiredService<WriterService>();

    /// <summary>The books the Writer can open (WriterService.ListBooksAsync).</summary>
    public async Task<WriterBooks> WriterBooksAsync(WriterBooksParams parameters, CancellationToken cancellationToken)
    {
        var books = await Writer.ListBooksAsync(cancellationToken);
        return new WriterBooks(books.Select(b => new WriterBook(BridgeIds.Format(b.Id), b.Slug, b.Title, b.NodeCode)).ToList());
    }

    /// <summary>A book's beats in reading order (WriterService.GetSpineAsync).</summary>
    public async Task<WriterSpine> WriterSpineAsync(WriterSpineParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var spine = await Writer.GetSpineAsync(bookNodeId, cancellationToken);
        return new WriterSpine(spine.Select(s => new WriterSpineItem(
            BridgeIds.Format(s.BeatId), BridgeIds.Format(s.ChapterNodeId), s.Ordinal, s.Label, s.ChapterTitle,
            s.Summary, s.Words, s.Empty)).ToList());
    }

    /// <summary>Opens one beat; beat is null when it is gone (WriterService.GetBeatAsync).</summary>
    public async Task<WriterBeatResult> WriterBeatAsync(WriterBeatParams parameters, CancellationToken cancellationToken)
    {
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        var beat = await Writer.GetBeatAsync(beatId, cancellationToken);
        return new WriterBeatResult(beat is null ? null : ToContract(beat));
    }

    /// <summary>The beat's text before its last save (WriterService.PreviousBeatTextAsync).</summary>
    public async Task<WriterPreviousText> WriterPreviousTextAsync(WriterPreviousTextParams parameters, CancellationToken cancellationToken)
    {
        var beatId = BridgeIds.Parse(parameters.BeatId, "beatId");
        return new WriterPreviousText(await Writer.PreviousBeatTextAsync(beatId, cancellationToken));
    }

    /// <summary>Other sessions that have the book open (WriterService.OpenSessionsAsync).</summary>
    public async Task<WriterSessions> WriterSessionsAsync(WriterSessionsParams parameters, CancellationToken cancellationToken)
    {
        var bookNodeId = BridgeIds.Parse(parameters.BookNodeId, "bookNodeId");
        var sessions = await Writer.OpenSessionsAsync(bookNodeId, cancellationToken);
        return new WriterSessions(sessions.Select(s => new WriterOtherSession(s.Label, s.Kind, BridgeTimes.Format(s.StartedAt))).ToList());
    }

    /// <summary>
    /// The contract shape of an open beat. updatedAt keeps every tick (round-trip form), because writer.save hands
    /// it back as the concurrency token and a truncated time would read as a conflict.
    /// </summary>
    internal static WriterOpenBeat ToContract(WriterService.OpenBeat beat) => new(
        BridgeIds.Format(beat.Id),
        BridgeIds.Format(beat.ChapterNodeId),
        beat.Text,
        BridgeTimes.Format(beat.UpdatedAt),
        beat.Version,
        beat.Number,
        beat.Description,
        beat.DescriptionState);
}

/// <summary>GUID strings on the wire: written as plain lowercase "D" form, read back with a typed invalid-params error.</summary>
internal static class BridgeIds
{
    internal static string Format(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    /// <summary>Parses <paramref name="value"/> as a GUID; a bad one answers -32602 naming <paramref name="field"/>.</summary>
    internal static Guid Parse(string? value, string field) =>
        Guid.TryParse(value, out var id)
            ? id
            : throw new HostMethodException(JsonRpcErrorCodes.InvalidParams, $"{field} must be a GUID.", new { fields = new[] { field } });
}

/// <summary>Times on the wire: ISO 8601 UTC with full precision (a time stored without a kind is taken as UTC).</summary>
internal static class BridgeTimes
{
    internal static string Format(DateTime time)
    {
        var utc = time.Kind switch
        {
            DateTimeKind.Utc => time,
            DateTimeKind.Local => time.ToUniversalTime(),
            _ => DateTime.SpecifyKind(time, DateTimeKind.Utc),
        };
        return utc.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);
    }
}
