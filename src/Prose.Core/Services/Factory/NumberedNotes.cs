using System.Globalization;
using System.Text.RegularExpressions;

namespace Prose.Core.Services.Factory;

/// <summary>
/// Reads the numbered notes of a nonfiction book (docs/NONFICTION.md §1a): the prose cites a note as
/// <c>[12]</c>, and the book's one Notes chapter holds one beat per note, opening with its number
/// (<c>12 — …</c>, <c>12 …</c> or <c>[12] …</c>).
/// </summary>
public static partial class NumberedNotes
{
    [GeneratedRegex(@"^\s*(?:\[(?<n>[0-9]{1,4})\]|(?<n>[0-9]{1,4})(?=[\s.:]))")]
    private static partial Regex EntryPattern();

    // [12], and several notes in one bracket: [12, 13] or [12–14]. A verse, (1:2), is never one.
    [GeneratedRegex(@"\[\s*[0-9]{1,4}(?:\s*[,;–-]\s*[0-9]{1,4})*\s*\]")]
    private static partial Regex CitationPattern();

    [GeneratedRegex(@"(?<from>[0-9]+)(?:\s*[–-]\s*(?<to>[0-9]+))?")]
    private static partial Regex NumberOrRangePattern();

    public static bool IsNotesChapter(string? title) =>
        string.Equals(title?.Trim(), "Notes", StringComparison.OrdinalIgnoreCase);

    /// <summary>The number a Notes-chapter beat opens with; null when the beat is not a note entry.</summary>
    public static int? EntryNumber(string? text)
    {
        var m = EntryPattern().Match(BeatMarkup.StripEntityTags(text));
        return m.Success ? Number(m.Groups["n"].Value) : null;
    }

    /// <summary>Every note number the text cites. In the Notes chapter an entry's own number is not a citation.</summary>
    public static HashSet<int> Citations(string? text, bool inNotesChapter)
    {
        var plain = BeatMarkup.StripEntityTags(text);
        int? own = null;
        if (inNotesChapter && EntryPattern().Match(plain) is { Success: true } entry)
        {
            own = Number(entry.Groups["n"].Value);
            plain = plain[entry.Length..];
        }
        var cited = new HashSet<int>();
        foreach (Match bracket in CitationPattern().Matches(plain))
            foreach (Match m in NumberOrRangePattern().Matches(bracket.Value))
            {
                var from = Number(m.Groups["from"].Value);
                var to = m.Groups["to"].Success ? Number(m.Groups["to"].Value) : from;
                for (var n = from; n <= to; n++) cited.Add(n);
                cited.Add(to);
            }
        if (own is { } o) cited.Remove(o);
        return cited;
    }

    private static int Number(string digits) => int.Parse(digits, CultureInfo.InvariantCulture);
}
