using NUnit.Framework;
using Prose.Core.Services;

namespace Prose.UnitTests;

/// <summary>
/// Pure unit tests for <see cref="EntityMentionScanner"/>'s span-aware matching and tag insertion
/// (corpus-trust-recovery Phase 1a). <c>BuildCandidateIndexAsync</c> needs a real DbContext and is
/// exercised separately; these tests cover the deterministic <c>Scan</c>/<c>ApplyTags</c> logic
/// directly against hand-built candidate lists — no DB required.
/// </summary>
[TestFixture]
public class EntityMentionScannerTests
{
    [Test]
    public void BorrowedWords_CorporationNameInsideAStubName_IsBorrowed()
    {
        var others = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Ferrogate Transit", "Praxis" };

        var supermind = EntityMentionScanner.BorrowedWords(["Ferrogate", "Transit", "SuperMind"], others);
        var ceo = EntityMentionScanner.BorrowedWords(["Chief", "executive", "of", "Ferrogate", "Transit"], others);
        var operatorFive = EntityMentionScanner.BorrowedWords(["Praxis", "Operator", "Five"], others);
        var person = EntityMentionScanner.BorrowedWords(["Declan", "Doyle"], others);

        Assert.That(supermind, Is.EquivalentTo(new[] { "Ferrogate", "Transit" }));
        Assert.That(ceo, Is.EquivalentTo(new[] { "Ferrogate", "Transit" }));
        Assert.That(operatorFive, Is.EquivalentTo(new[] { "Praxis" }));
        Assert.That(person, Is.Empty);
    }

    [Test]
    public void BorrowedWords_FullNameEqualToAnotherName_IsNotBorrowing()
    {
        var others = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Ferrogate Transit" };

        Assert.That(EntityMentionScanner.BorrowedWords(["Ferrogate", "Transit"], others), Is.Empty);
    }

    [Test]
    public void Scan_MultiWordName_MatchesCaseInsensitive()
    {
        var id = Guid.NewGuid();
        var candidates = new List<EntityMentionScanner.MentionCandidate>
        {
            new("Declan Doyle", id, "Declan Doyle", "character", RequiresStrictCase: false),
        };

        var matches = EntityMentionScanner.Scan("declan doyle went back down into the seam.", candidates);

        Assert.That(matches, Has.Count.EqualTo(1));
        Assert.That(matches[0].EntityId, Is.EqualTo(id));
        Assert.That(matches[0].Start, Is.EqualTo(0));
        Assert.That(matches[0].Length, Is.EqualTo(12));
    }

    [Test]
    public void Scan_SingleTokenName_RequiresExactCase_DoesNotMatchLowercaseCommonWord()
    {
        var id = Guid.NewGuid();
        var candidates = new List<EntityMentionScanner.MentionCandidate>
        {
            new("Silence", id, "Silence", "weapon", RequiresStrictCase: true),
        };

        // The exact "Silence" bug this whole feature is meant to fix: a named weapon sharing
        // spelling with an ordinary English word must not false-positive.
        var matches = EntityMentionScanner.Scan("he stood in silence for a long moment.", candidates);

        Assert.That(matches, Is.Empty);
    }

    [Test]
    public void Scan_SingleTokenName_MatchesWhenCapitalizedCorrectly()
    {
        var id = Guid.NewGuid();
        var candidates = new List<EntityMentionScanner.MentionCandidate>
        {
            new("Silence", id, "Silence", "weapon", RequiresStrictCase: true),
        };

        var matches = EntityMentionScanner.Scan("she drew Silence from its sheath.", candidates);

        Assert.That(matches, Has.Count.EqualTo(1));
        Assert.That(matches[0].EntityId, Is.EqualTo(id));
    }

    [Test]
    public void Scan_OverlappingNames_LongestMatchWins_ShorterAliasElsewhereStillTagged()
    {
        var doyleId = Guid.NewGuid();
        var candidates = new List<EntityMentionScanner.MentionCandidate>
        {
            new("Declan Doyle", doyleId, "Declan Doyle", "character", RequiresStrictCase: false),
            new("Doyle", doyleId, "Declan Doyle", "character", RequiresStrictCase: true),
        };

        var text = "Declan Doyle went back down. Doyle never looked up again.";
        var matches = EntityMentionScanner.Scan(text, candidates);

        Assert.That(matches, Has.Count.EqualTo(2), "the full name AND the separate later bare mention must both be tagged");
        Assert.That(matches[0].Length, Is.EqualTo(12), "the full name must win over the bare surname at the same position");
        Assert.That(matches[1].Length, Is.EqualTo(5), "the separate, non-overlapping later mention of the bare name is still tagged");
    }

    [Test]
    public void Scan_WordBoundary_DoesNotMatchInsideALongerWord()
    {
        var id = Guid.NewGuid();
        var candidates = new List<EntityMentionScanner.MentionCandidate>
        {
            new("Rowe", id, "Rowe", "character", RequiresStrictCase: true),
        };

        // "borrowed" contains the literal substring "rowe" -- must not match as a word.
        var matches = EntityMentionScanner.Scan("he had perhaps four seconds of borrowed motion left.", candidates);

        Assert.That(matches, Is.Empty);
    }

    [Test]
    public void ApplyTags_WrapsMatchedSpans_PreservingSurroundingText()
    {
        var id = Guid.NewGuid();
        var text = "Declan Doyle went back down into the seam.";
        var matches = new List<EntityMentionScanner.MentionMatch> { new(0, 12, id, "Declan Doyle", "character") };

        var tagged = EntityMentionScanner.ApplyTags(text, matches);

        Assert.That(tagged, Is.EqualTo($"""<entity repo="character" guid="{id}">Declan Doyle</entity> went back down into the seam."""));
    }

    [Test]
    public void ApplyTags_MultipleMatches_InsertsRightToLeft_KeepingEarlierOffsetsValid()
    {
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        var text = "Declan Doyle spoke to Lyra by the gate.";
        var matches = new List<EntityMentionScanner.MentionMatch>
        {
            new(0, 12, idA, "Declan Doyle", "character"),
            new(22, 4, idB, "Lyra", "character"),
        };

        var tagged = EntityMentionScanner.ApplyTags(text, matches);

        Assert.That(tagged, Is.EqualTo(
            $"""<entity repo="character" guid="{idA}">Declan Doyle</entity> spoke to <entity repo="character" guid="{idB}">Lyra</entity> by the gate."""));
    }

    [Test]
    public void ScanThenApplyTags_ThenStrip_RoundTripsToOriginalText()
    {
        var id = Guid.NewGuid();
        var candidates = new List<EntityMentionScanner.MentionCandidate>
        {
            new("Declan Doyle", id, "Declan Doyle", "character", RequiresStrictCase: false),
        };
        var original = "Declan Doyle went back down into the seam.";

        var matches = EntityMentionScanner.Scan(original, candidates);
        var tagged = EntityMentionScanner.ApplyTags(original, matches);
        var stripped = BeatMarkup.StripEntityTags(tagged);

        Assert.That(stripped, Is.EqualTo(original));
    }

    [Test]
    public void Scan_BareGivenNameAndSurname_BothTagWhenRegisteredAsCandidates()
    {
        // Mirrors EntityMentionScanner.BuildCandidateIndexAsync's derived-token behavior: a
        // multi-word character name also registers its first and last token as their own
        // candidates, so "Declan" and "Doyle" alone still tag correctly, not just "Declan Doyle".
        var id = Guid.NewGuid();
        var candidates = new List<EntityMentionScanner.MentionCandidate>
        {
            new("Declan Doyle", id, "Declan Doyle", "character", RequiresStrictCase: false),
            new("Declan", id, "Declan Doyle", "character", RequiresStrictCase: true),
            new("Doyle", id, "Declan Doyle", "character", RequiresStrictCase: true),
        };

        var text = "Declan Doyle stood in the churned ground. Declan said his own name. Doyle's hand shook.";
        var matches = EntityMentionScanner.Scan(text, candidates);

        Assert.That(matches, Has.Count.EqualTo(3));
        Assert.That(matches.All(m => m.EntityId == id), Is.True);
        // "Doyle's" -- the tag must wrap only "Doyle", leaving the possessive "'s" outside it.
        var last = matches[^1];
        Assert.That(text.Substring(last.Start, last.Length), Is.EqualTo("Doyle"));
    }

    [Test]
    public void Scan_HyphenatedCodeNameAlias_TagsAsWholeToken()
    {
        // "M-101" is a curated CharacterAlias (a Myrmidon designation), not derivable from the
        // character's Name by splitting -- exercises that a hyphenated single-token alias still
        // gets clean word-boundary matching around the hyphen.
        var id = Guid.NewGuid();
        var candidates = new List<EntityMentionScanner.MentionCandidate>
        {
            new("M-101", id, "Declan Doyle", "character", RequiresStrictCase: true),
        };

        var matches = EntityMentionScanner.Scan("\"Designation: M-101. Catalog entry: M-1018883.\"", candidates);

        Assert.That(matches, Has.Count.EqualTo(1), "must match the standalone designation but not the longer catalog number");
        Assert.That(matches[0].EntityId, Is.EqualTo(id));
    }
}

/// <summary>
/// Pure unit tests for <see cref="EntityMentionScanner.FindUnresolvedProperNouns"/> — the Bible→
/// Outline refactor Phase 4b residue check that files an <c>[outline-entity]</c> EntityDrift
/// finding for a capitalized name Scan() left untagged. No DB required: both the text and the
/// completed Scan() match list are hand-built.
/// </summary>
[TestFixture]
public class EntityMentionScannerFindUnresolvedProperNounsTests
{
    [Test]
    public void NameNotInCandidates_IsReported()
    {
        var result = EntityMentionScanner.FindUnresolvedProperNouns(
            "Marisol Vega walks into the room.", matches: []);

        Assert.That(result, Is.EquivalentTo(new[] { "Marisol Vega" }));
    }

    /// <summary>Regression for the 2026-09-06 sentence-initial fix. These are verbatim shapes from
    /// the 4,795 open EntityDrift findings this scan had produced corpus-wide (18% of the entire
    /// Findings table): outline beat lines open with a capitalised VERB, which the old
    /// position-blind regex reported as an unresolved proper noun. Every one of these was a false
    /// positive; the hand-maintained ResidueCommonWords list could never converge on them because
    /// it was trying to enumerate the English verb lexicon.</summary>
    [Test]
    public void OutlineSentenceOpeningVerbs_AreNotReportedAsNames()
    {
        var id = Guid.NewGuid();
        var text = """
            - Recontextualizes Kyle and the whole Ghost Period.
            - Orients the reader before the drop.
            - Demonstrates the cost of the choice.
            - Establishes Gantry as the fixer.
            - Turns Vey against her own crew.
            """;
        var candidates = new List<EntityMentionScanner.MentionCandidate>
        {
            new("Kyle",   id, "Kyle",   "character", RequiresStrictCase: false),
            new("Gantry", id, "Gantry", "character", RequiresStrictCase: false),
            new("Vey",    id, "Vey",    "character", RequiresStrictCase: false),
        };
        var matches = EntityMentionScanner.Scan(text, candidates);

        var result = EntityMentionScanner.FindUnresolvedProperNouns(text, matches);

        Assert.That(result, Has.No.Member("Recontextualizes Kyle"));
        Assert.That(result, Has.No.Member("Establishes Gantry"));
        Assert.That(result, Has.No.Member("Turns Vey"));
        Assert.That(result, Has.No.Member("Orients"));
        Assert.That(result, Has.No.Member("Demonstrates"));
        Assert.That(result, Has.No.Member("Recontextualizes"));
        Assert.That(result, Has.No.Member("Establishes"));
        Assert.That(result, Has.No.Member("Turns"));
    }

    /// <summary>The other half of the same fix: suppression is positional, so it must NOT swallow a
    /// real unseeded name just because the sentence happens to start with it. "Marisol" alone would
    /// be dropped, but a second capital immediately after it is not explained by position.</summary>
    [Test]
    public void SentenceOpeningMultiWordName_IsStillReported()
    {
        var result = EntityMentionScanner.FindUnresolvedProperNouns(
            "Marisol Vega walks in. Orients herself. Marisol Vega waits.", matches: []);

        Assert.That(result, Has.Member("Marisol Vega"));
        Assert.That(result, Has.No.Member("Orients"));
    }

    /// <summary>A single-token name that only ever opens sentences would be lost to a naive
    /// positional rule, so the fix keeps it when the same word also appears capitalised
    /// mid-sentence anywhere in the text (the "evidenced" pass).</summary>
    [Test]
    public void SingleWordName_EvidencedMidSentence_IsStillReported()
    {
        var result = EntityMentionScanner.FindUnresolvedProperNouns(
            "Gantry opened the door. The fixer they called Gantry never knocked.", matches: []);

        Assert.That(result, Has.Member("Gantry"));
    }

    [Test]
    public void NameCoveredByAMatch_IsNotReported()
    {
        var id = Guid.NewGuid();
        var text = "Declan Doyle walks into the room.";
        var candidates = new List<EntityMentionScanner.MentionCandidate>
        {
            new("Declan Doyle", id, "Declan Doyle", "character", RequiresStrictCase: false),
        };
        var matches = EntityMentionScanner.Scan(text, candidates);

        var result = EntityMentionScanner.FindUnresolvedProperNouns(text, matches);

        Assert.That(result, Is.Empty);
    }

    [Test]
    public void MixOfTaggedAndUntagged_OnlyUntaggedReported()
    {
        var id = Guid.NewGuid();
        var text = "Declan Doyle meets Marisol Vega at the dock.";
        var candidates = new List<EntityMentionScanner.MentionCandidate>
        {
            new("Declan Doyle", id, "Declan Doyle", "character", RequiresStrictCase: false),
        };
        var matches = EntityMentionScanner.Scan(text, candidates);

        var result = EntityMentionScanner.FindUnresolvedProperNouns(text, matches);

        Assert.That(result, Is.EquivalentTo(new[] { "Marisol Vega" }));
    }

    [Test]
    public void CommonSentenceOpeners_NeverReported()
    {
        var result = EntityMentionScanner.FindUnresolvedProperNouns(
            "The dock was quiet. After the storm, She waited.", matches: []);

        Assert.That(result, Is.Empty);
    }

    [Test]
    public void DuplicateName_ReportedOnce()
    {
        var result = EntityMentionScanner.FindUnresolvedProperNouns(
            "Marisol Vega walked. Marisol Vega waited. Marisol Vega left.", matches: []);

        Assert.That(result, Is.EquivalentTo(new[] { "Marisol Vega" }));
    }

    [Test]
    public void ShortCapitalizedWord_NotFlagged()
    {
        // Length filter (>3 chars) exists so a short incidental capitalized word doesn't spam
        // findings — matches the same threshold ProseWriterRouter's beat-goal precheck uses.
        // "Sam" is 3 characters and does match the proper-noun regex shape (unlike "Ok"/"Go",
        // which are too short even to match the pattern at all), so it actually exercises the
        // length filter rather than the regex's own minimum-match-length falling short first.
        var result = EntityMentionScanner.FindUnresolvedProperNouns("Sam left early.", matches: []);

        Assert.That(result, Is.Empty);
    }

    // ── Per-occurrence suppression (PRS-T16) ─────────────────────────────────────────────────

    [Test]
    public void MergeSuppressedMentions_OverridesAnOverlappingNameMatch()
    {
        var zaragoza = Guid.NewGuid();
        var nameMatches = new List<EntityMentionScanner.MentionMatch> { new(0, 3, zaragoza, "Can Zaragoza", "character") };
        var suppressed = new List<BeatMarkup.SuppressedMention> { new(0, 3, "Can") };

        var merged = EntityMentionScanner.MergeSuppressedMentions(nameMatches, suppressed);

        Assert.That(merged, Has.Count.EqualTo(1));
        Assert.That(merged[0].EntityId, Is.EqualTo(Guid.Empty), "the suppression wins over the name match it overlaps");
        Assert.That(merged[0].EntityType, Is.EqualTo(BeatMarkup.NotACharacterRepo));
    }

    [Test]
    public void MergeSuppressedMentions_LeavesANonOverlappingNameMatchAlone()
    {
        var zaragoza = Guid.NewGuid();
        // "Can" suppressed at 0..3; a genuine "Can Zaragoza" mention elsewhere in the same beat,
        // at a different position, must still tag normally (true per-occurrence granularity).
        var nameMatches = new List<EntityMentionScanner.MentionMatch> { new(20, 12, zaragoza, "Can Zaragoza", "character") };
        var suppressed = new List<BeatMarkup.SuppressedMention> { new(0, 3, "Can") };

        var merged = EntityMentionScanner.MergeSuppressedMentions(nameMatches, suppressed);

        Assert.That(merged, Has.Count.EqualTo(2));
        Assert.That(merged.Any(m => m.EntityId == zaragoza && m.Start == 20), Is.True);
        Assert.That(merged.Any(m => m.EntityId == Guid.Empty && m.Start == 0), Is.True);
    }

    [Test]
    public void MergeSuppressedMentions_NoSuppressions_ReturnsMatchesUnchanged()
    {
        var id = Guid.NewGuid();
        var nameMatches = new List<EntityMentionScanner.MentionMatch> { new(0, 3, id, "Foo", "character") };

        var merged = EntityMentionScanner.MergeSuppressedMentions(nameMatches, []);

        Assert.That(merged, Is.EqualTo(nameMatches));
    }
}
