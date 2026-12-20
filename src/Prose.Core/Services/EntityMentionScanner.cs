using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Prose.Core.Data;
using Prose.Core.Data.Entities;

namespace Prose.Core.Services;

/// <summary>
/// Deterministic, zero-LLM span-aware entity-mention detector — the core mechanism behind inline
/// <c>&lt;entity guid="..."&gt;word&lt;/entity&gt;</c> tagging (corpus-trust-recovery Phase 1a).
/// Extends the word-boundary + case-sensitivity heuristic already proven in
/// <see cref="SceneContextAssembler"/>'s <c>ScanNames</c>/<c>RequiresStrictCase</c> (which exists
/// specifically to stop bare common-noun-shaped names like "Echo" or "The Ledger" from firing on
/// ordinary lowercase prose — the "BLST contamination vector") to also capture match OFFSETS, not
/// just presence, and to pick a single non-overlapping tagging over the whole text.
///
/// Deliberately scoped to explicit textual naming only — no pronoun/coreference resolution ("she
/// stood by the door" with no literal name is never tagged). That is the correct, honest scope
/// boundary for a mechanism whose whole value proposition is being a FACT (an exact link to a
/// real Entities.Id row), not an inference.
/// </summary>
public static class EntityMentionScanner
{
    /// <summary>
    /// Entity types that must never be tagging anchors.
    ///
    /// <para><b><c>quote</c> added 2026-09-03.</b> A quote row is stored as an Entity whose
    /// <c>Name</c> is its SPEAKER's name — "Kressida Haun" has 46 of them
    /// (<c>kressida-haun-q002</c>, <c>q005</c>, …). Left in the candidate pool, every quoted
    /// character's own name is claimed by dozens of entities at once, so the ambiguity rule below
    /// drops the name entirely and the character can never be tagged — and an older scanner
    /// without that rule picked one arbitrarily, which is how TRUCE beat #16174 ended up tagging a
    /// QUOTE row as the character. It also made <c>--backfill-character-relationships</c> report
    /// "Kressida Haun matches 46 entities in the same universe", which reads like a duplicate-data
    /// disaster and is really just this. A quote is a record ABOUT a speaker, never a thing prose
    /// refers to by name.</para>
    /// <para>An archetype joined 2026-09-23 (BCODA read) for the same reason: it is a
    /// classification OF characters ("War Dog", "Ghost", "Fence", "dead weight"), never a thing
    /// the prose names. BCODA carried 13 archetype tags and none was right — five of them sat on
    /// the character War Dog.</para>
    /// </summary>
    private static readonly HashSet<string> ExcludedTypes =
        new(StringComparer.OrdinalIgnoreCase) { "chapter", "book", "node", "series", "beat", "quote", "archetype" };

    // A bare article/connective is never a valid standalone tagging anchor, no matter which source
    // offers it as a candidate: given-name/surname derivation skips these when splitting a full name
    // ("Aldric von Hess" derives "Aldric"/"Hess", never "von"), AND the final candidate-list filter
    // below drops any candidate whose entire Text is one of these outright. The latter exists
    // because live data proved this isn't hypothetical: a 2026-08-11 batch process left dozens of
    // "The X"-named entities (e.g. "The Petrified Colossus") with a literal `CharacterAliases.Value
    // = "The"` row. Without this filter that bad alias makes EVERY capitalized "The" in a book's
    // prose tag as that entity — the exact "Silence" false-positive class this whole scanner exists
    // to prevent, just reached through a curated-alias source instead of a common noun. The bad rows
    // themselves are a separate, tracked data cleanup (see plan's "Also track"); this filter is the
    // root-cause code fix that stays correct regardless of whether that cleanup ever runs.
    //
    // "first" joined this set 2026-08-22 (VIGL logic sweep): the given-name/surname derivation
    // below takes tokens[0] of ANY multi-word character name as a candidate, with no way to tell
    // a personal given name from a leading rank/title word. "First Archivist Aurel Verlaine" derived
    // bare "First" as a standalone tag, so every ordinary occurrence of the word "First" anywhere
    // in the book's prose (e.g. "First light") got mistagged as that character. Same failure class
    // as the "The X"-alias bug above, just reached through name-derivation instead of a curated
    // alias row -- any future title-word/ordinal found doing this should be added here the same way.
    //
    // "sunday"/"unit"/"last"/"patient"/"can" joined 2026-08-22 (BCODA logic sweep), same exact
    // failure mode as "first": each is tokens[0] of a real multi-word character name -- "Sunday
    // Alarcon", "Unit 7-Gamma", "Last Word", "Patient Zero", "Can Zaragoza" -- so every ordinary-
    // English use of that word ("last week", "Can you pull...", "Unit 3", "Patient. Correct.")
    // mistagged as that character corpus-wide. NOT added here (different bug, needs a data fix
    // instead -- see plan): single-word full entity Names that are themselves ordinary words
    // ("Green", "Cut", "drifting" -- character/vocabulary entities whose canonical Name IS the
    // common word, not a derived token) and curated-alias mismatches ("the wall"/"the face"/
    // "the counter" registered as a character alias, "Eight" as an alias for "Sumi Okeke") --
    // those need per-entity alias/name cleanup, a stopword can't fix a full canonical Name match.
    //
    // "gate" joined 2026-08-24 (Kofi alias investigation), and is the first entry here derived from
    // the TRAILING token rather than tokens[0]: the character "Judas Gate" derives bare "Gate", so
    // every "Gate 3" in BCODA Ch24-25 -- a freight-yard reconciliation office, not a person -- tagged
    // as him. All 3 of that character's beat mentions corpus-wide were this false positive; he has no
    // real on-page appearance, so the derived token had nothing to lose and 5 spans to stop mistagging.
    // The full name "Judas Gate" still tags normally; only the bare derived token is suppressed.
    //
    // "director" joined 2026-09-10 (BCODA Able-arc consolidation), same exact failure mode as
    // "first": tokens[0] of the real multi-word character "Director Harlan Cross" (a different,
    // unrelated book) derives bare "Director" as a standalone tag, so every ordinary corpo-title
    // use of the word ("a Director", "the Director") anywhere in the corpus mistagged as him --
    // independently of, and in addition to, a since-removed CharacterAlias row ("the director" on
    // an unrelated "Marcus") that was poisoning the same word through the alias path. Both had to
    // go: the alias row was deleted as a data fix (see feedback_no_duplicate_first_names-class
    // cleanup), and this stopword entry is the code-side half, because a re-save/re-tag kept
    // re-deriving the same bare token straight from Harlan Cross's own canonical Name regardless
    // of the alias fix. The full name "Director Harlan Cross" still tags normally; only the bare
    // derived token is suppressed.
    //
    // "war" joined 2026-09-24 (BCODA read 5): tokens[0] of the character "War Dog" derives bare
    // "War" as a standalone tag, so the ordinary phrase "the carbon of Block War" (Ch34, "35th and
    // Halsted") mistagged as him -- he'd been disabled and gone over the rail 28 chapters earlier,
    // in Ch6. The full name "War Dog" still tags normally; only the bare derived token is
    // suppressed.
    private static readonly HashSet<string> Stopwords =
        new(new[] { "the", "a", "an", "of", "von", "van", "de", "der", "la", "le", "el", "al", "first", "sunday", "unit", "last", "patient", "can", "gate", "director", "war" }
            // Pronouns are never a name to scan for; their tags are positional (BeatMarkup.ExtractPronounTags).
            .Concat(BeatMarkup.Pronouns), StringComparer.OrdinalIgnoreCase);

    // Ordinary words that are only ever a stray token of a longer character name (2026-10-09, VIGL
    // book-report pass): multi-word character names derived the bare tokens "Iron", "Wall" and
    // "Sergeant" (found in VIGL), so every "the Wall", "iron" and "Sergeant" in the book's prose tagged as that
    // character. Unlike <see cref="Stopwords"/> this applies ONLY at token derivation, never in the
    // final candidate guard, so an entity whose canonical Name or curated alias is literally "Iron"
    // or "Wall" (a place, a material) and the full multi-word names still tag normally.
    //
    // "ghost" and "big" joined 2026-10-14 (WO:01a13bfc, full-factory pass): the synthetic
    // character "Ghost Protocol" derived bare "Ghost", so every Ghost in the GLMZ catalog (Pixel's
    // trade, "Ghost decks", "Ghost-run frame") retagged to it on each save and undid hand fixes; and
    // "Big Rig" derived bare "Big" the same way.
    //
    // "block" joined 2026-12-02 (PRS-T1260, SCON beats 23/51/59/60): the character "The Bread
    // Baker of Block 9" derives the trailing token "Block" (the numeral "9" itself is already
    // dropped by the length-3 floor), so every ordinary "Block 9" address reference in the prose
    // re-tagged to him on each `--beat update`, undoing the author's hand-removal every time —
    // the author's untag never survived because the derived candidate kept winning on re-scan,
    // not because an explicit per-occurrence suppression was lost. The full name "The Bread Baker
    // of Block 9" still tags normally; only the bare derived token is suppressed.
    private static readonly HashSet<string> DerivedOnlyStopwords =
        new(StringComparer.OrdinalIgnoreCase) { "iron", "wall", "sergeant", "ghost", "big", "block" };

    /// <summary>
    /// The words of a character's name that belong to another entity's whole name: every word of
    /// every contiguous span of <paramref name="words"/> that equals one of
    /// <paramref name="otherWholeNames"/> ("Ferrogate Transit" inside "Ferrogate Transit
    /// SuperMind"). Names are a handful of words, so every span is checked directly.
    /// </summary>
    internal static HashSet<string> BorrowedWords(IReadOnlyList<string> words, IReadOnlySet<string> otherWholeNames)
    {
        var borrowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var start = 0; start < words.Count; start++)
            for (var end = start; end < words.Count; end++)
            {
                // A whole name the full character name equals is not borrowing: that collision is
                // the ambiguity guard's to arbitrate.
                if (start == 0 && end == words.Count - 1) continue;
                var span = string.Join(' ', words.Skip(start).Take(end - start + 1));
                if (!otherWholeNames.Contains(span)) continue;
                for (var i = start; i <= end; i++) borrowed.Add(words[i]);
            }
        return borrowed;
    }

    // Numerals are a closed class, never a name on their own, so they are excluded as a class
    // rather than one incident at a time (2026-09-23, BCODA read): "Praxis Operator Five" derived
    // bare "Five", and every sentence that began with the number five tagged as him — 18 of the
    // 23 "Five" tags in the book ("Five shells meant five chances"). The full name, and a tag a
    // writer placed by hand, still tag normally; only the bare derived numeral is suppressed.
    private static readonly HashSet<string> NumberWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "zero", "one", "two", "three", "four", "five", "six", "seven", "eight", "nine", "ten",
        "eleven", "twelve", "thirteen", "fourteen", "fifteen", "sixteen", "seventeen", "eighteen", "nineteen",
        "twenty", "thirty", "forty", "fifty", "sixty", "seventy", "eighty", "ninety", "hundred", "thousand", "million", "billion",
        "second", "third", "fourth", "fifth", "sixth", "seventh", "eighth", "ninth", "tenth", "eleventh", "twelfth",
        "thirteenth", "fourteenth", "fifteenth", "sixteenth", "seventeenth", "eighteenth", "nineteenth", "twentieth",
        "hundredth", "thousandth",
        // Calendar words are the same kind of closed class (2026-09-23, BCODA read): "August Kade"
        // derived bare "August", so "the light you get in July or August" tagged as him. "sunday"
        // had been patched in as a one-off stopword in August; the class covers it now.
        "january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december",
        "monday", "tuesday", "wednesday", "thursday", "friday", "saturday", "sunday",
    };

    // Connectives are a closed class too (2026-09-25): "The Dioscuri (Castor and Polydeuces)" drops
    // "The" as a stopword and its two bracket-edged words, which left [Dioscuri, and] — and the last
    // of those, "and", was derived as the twins' name, so every "and" in four planning docs (496)
    // tagged as them. A conjunction or preposition is never a name, derived or curated; the class is
    // excluded whole rather than one word per incident, like the numerals above.
    private static readonly HashSet<string> ConnectiveWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "and", "or", "nor", "but", "yet", "so", "for", "with", "without", "from", "into", "onto",
        "upon", "unto", "than", "then", "that", "this", "these", "those", "not", "via", "per",
        "to", "in", "on", "at", "by", "as", "if", "is",
    };

    public sealed record MentionCandidate(string Text, Guid EntityId, string Name, string EntityType, bool RequiresStrictCase);

    public sealed record MentionMatch(int Start, int Length, Guid EntityId, string Name, string EntityType);

    /// <summary>Every entity/alias name this book's beats may reference: universe-wide entities
    /// (<c>OriginNodeId == null</c>) plus entities scoped specifically to this book — mirrors
    /// <see cref="EntityDisambiguationService"/>'s resolution semantics rather than inventing a
    /// new one. Explicit <paramref name="universeId"/> filter (with <c>IgnoreQueryFilters</c>) so
    /// this doesn't silently depend on whatever universe happens to be ambient on the caller's
    /// <see cref="ProseDbContext"/>.</summary>
    public static async Task<List<MentionCandidate>> BuildCandidateIndexAsync(
        ProseDbContext db, Guid universeId, Guid? bookNodeId, CancellationToken ct = default)
    {
        var (candidates, _) = await BuildCandidateIndexCoreAsync(db, universeId, bookNodeId, ct);
        return candidates;
    }

    /// <summary>A text the ambiguity guard in <see cref="BuildCandidateIndexCoreAsync"/> refused to
    /// anchor a tag to — claimed by more than one entity with no book-scoped tiebreaker — together
    /// with every entity that claims it. Used only by the diagnostic in
    /// <see cref="BeatContributionService"/> that flags a bare mention of one of these names sitting
    /// untagged in a beat's prose (the "Sable" class of silent loss, author 2026-10-13): the ambiguity
    /// refusal itself is correct and unchanged, this only makes its casualties visible instead of
    /// discoverable only by a human noticing a missing contribution line.</summary>
    public sealed record DroppedMention(string Text, IReadOnlyList<Guid> Owners, bool RequiresStrictCase);

    /// <summary>Same candidate index as <see cref="BuildCandidateIndexAsync"/>, plus every text the
    /// ambiguity guard dropped along the way. See <see cref="DroppedMention"/>.</summary>
    public static async Task<(List<MentionCandidate> Candidates, List<DroppedMention> DroppedAmbiguous)> BuildCandidateIndexWithDroppedAsync(
        ProseDbContext db, Guid universeId, Guid? bookNodeId, CancellationToken ct = default)
        => await BuildCandidateIndexCoreAsync(db, universeId, bookNodeId, ct);

    private static async Task<(List<MentionCandidate> Candidates, List<DroppedMention> DroppedAmbiguous)> BuildCandidateIndexCoreAsync(
        ProseDbContext db, Guid universeId, Guid? bookNodeId, CancellationToken ct = default)
    {
        var entities = await db.Set<Entity>().AsNoTracking().IgnoreQueryFilters()
            .Where(e => e.UniverseId == universeId
                && e.Status != "archived"
                && (e.OriginNodeId == null || e.OriginNodeId == bookNodeId))
            .Select(e => new { e.Id, e.Name, e.EntityType, e.OriginNodeId })
            .ToListAsync(ct);
        var bookScopedIds = bookNodeId is Guid bnid
            ? entities.Where(e => e.OriginNodeId == bnid).Select(e => e.Id).ToHashSet()
            : [];

        var candidates = new List<MentionCandidate>();
        var seenIds = new HashSet<Guid>();
        var entityTypes = new Dictionary<Guid, string>();
        foreach (var e in entities)
        {
            if (ExcludedTypes.Contains(e.EntityType) || e.Name.StartsWith('(')) continue;
            seenIds.Add(e.Id);
            entityTypes[e.Id] = e.EntityType;
            // The length floor applies to the text, not the entity: filtering the entity out also
            // dropped its longer aliases ("Jo" known as "Josephine" never tagged at all).
            if (e.Name.Length >= 3)
                candidates.Add(new MentionCandidate(e.Name, e.Id, e.Name, e.EntityType, RequiresStrictCase(e.Name)));
        }

        // Character aliases ("Pixel" for a character whose canonical name differs, etc.) — same
        // alias table and same "scope to the already-universe-filtered entity id set" guard
        // SceneContextAssembler uses, since Character/CharacterAlias carry no UniverseId of their
        // own (Character.Id IS the parent Entity.Id).
        var namesById = entities.Where(e => seenIds.Contains(e.Id)).ToDictionary(e => e.Id, e => e.Name);
        var aliases = await db.Set<CharacterAlias>().AsNoTracking()
            .Where(a => a.Value.Length >= 3)
            .Select(a => new { a.CharacterId, a.Value })
            .ToListAsync(ct);
        foreach (var a in aliases)
            if (namesById.TryGetValue(a.CharacterId, out var canonical))
                candidates.Add(new MentionCandidate(a.Value, a.CharacterId, canonical, "character", RequiresStrictCase(a.Value)));

        // 2026-08-19: place/faction/corponation aliases were NEVER read here — only CharacterAlias
        // was. Confirmed live: "ArcSec" was already registered as a Corporation CommonName on
        // "Arcturus Defense Solutions," yet 3 independent tagging passes across 3 different books
        // still found it unmatched, because this method had no path to ever see it. Every
        // non-character entity type has its own alias bridge table (PlaceAliases, FactionAliases,
        // CorponationCommonNames, WeaponAliases, ...) — this wires in the three this fix's driving
        // case actually needs; the rest are a known, separate follow-up (not yet audited for the
        // same gap).
        var placeAliases = await db.Set<PlaceAlias>().AsNoTracking()
            .Where(a => a.Value.Length >= 3)
            .Select(a => new { Id = a.PlaceId, a.Value })
            .ToListAsync(ct);
        foreach (var a in placeAliases)
            if (namesById.TryGetValue(a.Id, out var canonical))
                candidates.Add(new MentionCandidate(a.Value, a.Id, canonical, "place", RequiresStrictCase(a.Value)));

        var factionAliases = await db.Set<FactionAlias>().AsNoTracking()
            .Where(a => a.Value.Length >= 3)
            .Select(a => new { Id = a.FactionId, a.Value })
            .ToListAsync(ct);
        foreach (var a in factionAliases)
            if (namesById.TryGetValue(a.Id, out var canonical))
                candidates.Add(new MentionCandidate(a.Value, a.Id, canonical, "faction", RequiresStrictCase(a.Value)));

        var corponationCommonNames = await db.Set<CorponationCommonName>().AsNoTracking()
            .Where(a => a.Value.Length >= 3)
            .Select(a => new { Id = a.CorponationId, a.Value })
            .ToListAsync(ct);
        foreach (var a in corponationCommonNames)
            if (namesById.TryGetValue(a.Id, out var canonical))
                candidates.Add(new MentionCandidate(a.Value, a.Id, canonical, "corponation", RequiresStrictCase(a.Value)));

        // 2026-08-19, same day as the Place/Faction/Corponation fix above: a second sweep found
        // the identical gap on Weapon ("Wolfpack" never resolving to the seeded "Fenris Ballistics
        // Howl FB-7 'Wolfpack'") and Pharmaceutical ("Tears" never resolving to "Lethedol (street:
        // \"Tears\")") — confirming this was never a Place/Faction/Corponation-specific bug, it's
        // structural to every non-Character alias table. Wiring these two in now; the other ~15
        // remaining alias tables (technology, cyberware, apparel, ...) are still an open follow-up.
        var weaponAliases = await db.Set<WeaponAlias>().AsNoTracking()
            .Where(a => a.Value.Length >= 3)
            .Select(a => new { Id = a.WeaponId, a.Value })
            .ToListAsync(ct);
        foreach (var a in weaponAliases)
            if (namesById.TryGetValue(a.Id, out var canonical))
                candidates.Add(new MentionCandidate(a.Value, a.Id, canonical, "weapon", RequiresStrictCase(a.Value)));

        var pharmAliases = await db.Set<PharmAlias>().AsNoTracking()
            .Where(a => a.Value.Length >= 3)
            .Select(a => new { Id = a.PharmaceuticalId, a.Value })
            .ToListAsync(ct);
        foreach (var a in pharmAliases)
            if (namesById.TryGetValue(a.Id, out var canonical))
                candidates.Add(new MentionCandidate(a.Value, a.Id, canonical, "pharmaceutical", RequiresStrictCase(a.Value)));

        // Derived given-name/surname candidates for multi-word character names ("Declan Doyle" also
        // tags bare "Declan"/"Doyle"). Ambiguity arbitration used to happen right here (a token was
        // only kept when exactly one entity claimed it) — moved to the unified cross-source pass
        // below (2026-08-24, BTL logic sweep) because doing it here meant a token claimed by two
        // entities was dropped unconditionally, with no chance for the book-scope-preference rule
        // to save it: "Kovac" claimed by both a book-scoped "Idris Kovac" and a universe-wide "Ivet
        // Kovac" was discarded right here, before the later pass ever saw a "Kovac" candidate to
        // arbitrate. Every derived token is now added unconditionally (`ClaimToken` still records
        // ownership for the unified pass to read); a book's cast can legitimately collide on a
        // token with no book-scoped tiebreaker available (found live: "Aelwyn Croft"/"Aderyn Croft"
        // both derive "Croft") — the unified pass drops those exactly as before.
        var tokenOwners = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);
        void ClaimToken(string token, Guid id)
        {
            if (!tokenOwners.TryGetValue(token, out var owners))
                tokenOwners[token] = owners = [];
            owners.Add(id);
        }
        foreach (var e in entities)
            if (seenIds.Contains(e.Id))
                ClaimToken(e.Name, e.Id);

        // Whole names of everything that is not a character (2026-12-19, PRS-T1713, Attendance
        // #9109). A character named AFTER a corporation or place does not own that name's words:
        // the materialized stubs "Ferrogate Transit SuperMind" and "Chief executive of Ferrogate
        // Transit" derived "Ferrogate" and "Transit" as a given name and a surname, so every
        // Ferrogate car, bus and lift in the catalog tagged as the corporation's SuperMind. A word
        // that sits inside a span of the character's name equal to another entity's whole name is
        // borrowed, and is never derived. The full name still tags; so does the corporation.
        var otherWholeNames = entities
            .Where(o => seenIds.Contains(o.Id) && !string.Equals(o.EntityType, "character", StringComparison.OrdinalIgnoreCase))
            .Select(o => o.Name.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var derivedByEntity = new Dictionary<Guid, List<string>>();
        foreach (var e in entities)
        {
            if (!seenIds.Contains(e.Id) || !string.Equals(e.EntityType, "character", StringComparison.OrdinalIgnoreCase))
                continue;
            var words = e.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
            var borrowed = BorrowedWords(words, otherWholeNames);
            // A leading honorific is not a name: "Captain Reyes" derived bare "Captain", so every
            // capitalised "Captain" tagged him. "Captain Reyes" offers "Reyes" alone.
            // Only a title the length floor below would NOT already have dropped ("Captain", "Dr.",
            // not "Dr"): short titles behave exactly as before.
            var titled = words.Count >= 2 && words[0].Length >= 3 && CharacterMapper.NameTitles.Contains(words[0]);
            if (titled) words.RemoveAt(0);
            // Letter- or digit-edged only: a derived "Dr." or "Jr." would match every "Dr." in the
            // book once the scan stopped depending on \b (which never matched after the period).
            var tokens = words
                .Where(t => t.Length >= 3 && !Stopwords.Contains(t) && !ConnectiveWords.Contains(t)
                            && !DerivedOnlyStopwords.Contains(t)
                            && char.IsLetterOrDigit(t[0]) && char.IsLetterOrDigit(t[^1])
                            // A lowercase word inside a name ("Royal official (Capernaum)", "Zechariah son of
                            // Barachiah") is a common noun, not a proper-name fragment: deriving it bare
                            // bound every ordinary "official"/"son" in prose to that character (PRS-T105).
                            && !char.IsLower(t[0]))
                .ToList();
            if (tokens.Count < (titled ? 1 : 2)) continue;
            // A titled name derived the title plus the surname before; it now derives the surname
            // alone. Not the given name too: that is a NEW claim ("Elena" for "Captain Elena Reyes")
            // that could collide with another character's and silently drop both.
            if (titled) tokens = [tokens[^1]];

            // The numeral is dropped from the first/last pair, not from the name: "Praxis Operator
            // Five" offers "Praxis", never "Five" — and never "Operator" by promotion.
            // A borrowed word is dropped from the pair the same way, without promoting a neighbour.
            foreach (var tok in new[] { tokens[0], tokens[^1] }.Where(t => !NumberWords.Contains(t) && !borrowed.Contains(t)).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                ClaimToken(tok, e.Id);
                if (!derivedByEntity.TryGetValue(e.Id, out var list))
                    derivedByEntity[e.Id] = list = [];
                list.Add(tok);
            }
        }
        // Who holds each text as a WHOLE name (a canonical name or a curated alias), as opposed to a
        // fragment derived from a longer name. Read by the ambiguity guard below.
        var wholeClaims = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in candidates)
        {
            if (!wholeClaims.TryGetValue(c.Text, out var holders))
                wholeClaims[c.Text] = holders = [];
            holders.Add(c.EntityId);
        }
        foreach (var (id, tokens) in derivedByEntity)
        {
            if (!namesById.TryGetValue(id, out var canonical)) continue;
            foreach (var tok in tokens)
                candidates.Add(new MentionCandidate(tok, id, canonical, "character", RequiresStrictCase(tok)));
        }

        // Cross-source ambiguity guard (2026-08-24, BTL logic sweep): the derived given-name/
        // surname loop above only arbitrates collisions AMONG derived tokens. It never sees a
        // collision between a derived token and an alias-table row, or between two alias-table
        // rows for two different entities — those are added to `candidates` directly, with no
        // ClaimToken call at all. Confirmed live: "Farai" was a curated CharacterAlias on BOTH
        // "Farai Karimi" (universe-wide) and "Farai Kessler" (BTL-scoped, the character actually
        // introduced in that book) — since alias rows never call ClaimToken, the derived-token
        // ambiguity check never saw the collision, and every bare "Farai" mention in BTL silently
        // resolved to whichever of the two candidates happened to sort first, misattributing a
        // book's own protagonist's records-clerk contact to an unrelated universe-wide character.
        // Generalize the same "ambiguous token dropped, never guessed at" rule to the WHOLE
        // candidate pool regardless of source: any Text claimed by more than one distinct entity
        // is unsafe to anchor a tag to, full stop.
        // A collision isn't always an unresolvable guess: if exactly one contender for a shared
        // Text is scoped to THIS book (OriginNodeId == bookNodeId) and the rest are universe-wide
        // or scoped elsewhere, the book-scoped one wins — that's not guessing, it's the whole
        // point of book-scoping (Farai Kessler, introduced by name in BTL, correctly outranks the
        // unrelated universe-wide "Farai Karimi" for every bare "Farai" mention in BTL's own
        // beats). Only drop the text entirely when the collision can't be broken that way (two+
        // book-scoped contenders, or none).
        var textOwners = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in candidates)
        {
            if (!textOwners.TryGetValue(c.Text, out var owners))
                textOwners[c.Text] = owners = [];
            owners.Add(c.EntityId);
        }
        bool IsAmbiguous(MentionCandidate c)
        {
            if (!textOwners.TryGetValue(c.Text, out var owners) || owners.Count <= 1) return false;
            var contenders = wholeClaims.TryGetValue(c.Text, out var whole) && whole.Count > 0
                ? owners.Where(whole.Contains).ToHashSet()
                : owners;
            if (!contenders.Contains(c.EntityId)) return true;
            if (contenders.Count == 1) return false;
            var bookScopedOwners = contenders.Where(bookScopedIds.Contains).ToList();
            if (bookScopedOwners.Count == 1) return c.EntityId != bookScopedOwners[0];
            return true; // 0 or 2+ book-scoped contenders — genuinely ambiguous, drop all.
        }
        var dropped = candidates.Where(IsAmbiguous)
            .GroupBy(c => c.Text, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .Select(c => new DroppedMention(c.Text, textOwners[c.Text].ToList(), c.RequiresStrictCase))
            .ToList();
        // A whole name outranks a fragment (2026-09-23, BCODA read): when some entity's canonical
        // name or curated alias IS this text, an entity that only derives it from a longer name is
        // out of the contest before book scope is consulted. "Praxis" is the corporation's whole
        // name and only the first word of the book-scoped "Praxis Operator Five"; book scope alone
        // gave every "Praxis soldiers" and "Praxis dissolved the architecture group" to him.
        candidates.RemoveAll(IsAmbiguous);

        // Final guard, independent of source: a candidate whose entire text is nothing but a bare
        // article/connective can never safely anchor a tag. See the Stopwords doc comment for why
        // this is a real, not hypothetical, live data hazard. A bare numeral or calendar word is the
        // same hazard from a curated alias (2026-09-23: the AI "August Kade" carries the alias
        // "August", so "July or August" re-tagged as him on every save); a tag a writer placed by
        // hand still survives through WithPinnedMentions.
        candidates.RemoveAll(c => Stopwords.Contains(c.Text.Trim()) || NumberWords.Contains(c.Text.Trim())
                                  || ConnectiveWords.Contains(c.Text.Trim()));

        // A book's incidental rulings name surfaces that, in that book, are nobody (2026-09-23,
        // BCODA entity pass). The slang vocabulary entry "Cut" (a middleman's percentage) took Kyle's
        // code, "Cut everything; cross nothing", on every save; "Big Rig" derived "Rig" onto "Rig up".
        // These are the per-entity decisions the Stopwords note above says a stopword cannot make,
        // made for one book: no candidate anchors a tag on that surface there, and other books keep
        // their own reading. A tag a writer placed by hand still survives through WithPinnedMentions.
        if (bookNodeId is Guid book)
        {
            var incidental = await db.Rulings.AsNoTracking()
                .Where(r => r.Kind == RulingKinds.Incidental && r.SupersededById == null && r.Pattern != null
                    && (r.BookId == book || (r.BookId == null && r.UniverseId == universeId)))
                .Select(r => r.Pattern!)
                .ToListAsync(ct);
            if (incidental.Count > 0)
            {
                var nobody = incidental.Select(p => p.Trim()).Where(p => p.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);
                candidates.RemoveAll(c => nobody.Contains(c.Text.Trim()));
            }
        }

        return (candidates, dropped);
    }

    /// <summary>
    /// Adds the caller's own already-tagged mentions to <paramref name="candidates"/> as pinned
    /// candidates, so a tag on an AMBIGUOUS name survives a save instead of being silently lost.
    ///
    /// <para>The ambiguity rule in <see cref="BuildCandidateIndexAsync"/> is not weakened by this
    /// and must not be: it refuses to GUESS which of five Marisols a bare "Marisol" means. A
    /// pinned mention is not a guess — it is the guid a human (or a prior tagging pass) already
    /// committed to in the markup, which is precisely the fact a name scan cannot recover. So the
    /// pinned entry is added AFTER the purge and replaces any purged entry for the same text.</para>
    ///
    /// <para>Two guards keep the staleness property that made re-derivation strip-first in the
    /// first place: a pinned guid is honoured only if it is <paramref name="liveEntities"/> (a
    /// live, non-archived entity in this book's universe), and the tag's canonical Name/EntityType
    /// come from that lookup rather than from the tag's own inner text, so a renamed entity still
    /// re-renders under its current identity.</para>
    /// </summary>
    public static List<MentionCandidate> WithPinnedMentions(
        List<MentionCandidate> candidates,
        IReadOnlyList<BeatMarkup.TaggedMention> pinned,
        IReadOnlyDictionary<Guid, (string Name, string EntityType)> liveEntities)
    {
        if (pinned.Count == 0) return candidates;

        foreach (var p in pinned)
        {
            if (!liveEntities.TryGetValue(p.EntityId, out var live)) continue;   // stale tag — still dropped
            var text = p.Text.Trim();
            if (text.Length == 0 || Stopwords.Contains(text)) continue;

            // Already resolvable to this same entity by name: nothing to pin.
            if (candidates.Any(c => string.Equals(c.Text, text, StringComparison.OrdinalIgnoreCase)
                                 && c.EntityId == p.EntityId))
                continue;

            // Any other claim on this surface text loses to the explicit one.
            candidates.RemoveAll(c => string.Equals(c.Text, text, StringComparison.OrdinalIgnoreCase));
            candidates.Add(new MentionCandidate(
                text, p.EntityId, live.Name, live.EntityType, RequiresStrictCase(text)));
        }
        return candidates;
    }

    // Bare single tokens AND article+noun names ("The Ledger", "The Spine") hold to
    // case-sensitive matching: their nouns are ordinary prose words ("the ledger is open") and
    // ignore-case containment attaches the wrong entity to the scene. Multi-word proper names
    // keep ignore-case. Identical rule to SceneContextAssembler.RequiresStrictCase by design —
    // a future pass should collapse both onto one shared implementation rather than let them
    // drift the way SceneContextAssembler's and EntityRamificationService's name indexes already
    // have (found live 2026-08-17).
    private static bool RequiresStrictCase(string name)
    {
        var tokens = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length == 1
            || (tokens.Length == 2 && tokens[0].ToLowerInvariant() is "the" or "a" or "an");
    }

    /// <summary>Scans <paramref name="text"/> for every candidate's word-boundary-safe occurrence,
    /// then greedily selects the longest, leftmost, non-overlapping set — so "Declan Doyle" claims
    /// its span before a bare "Doyle" alias is even considered for the same characters, while a
    /// genuinely separate "Doyle" occurrence elsewhere in the text is still tagged on its own.</summary>
    public static List<MentionMatch> Scan(string text, IReadOnlyList<MentionCandidate> candidates)
    {
        if (string.IsNullOrEmpty(text) || candidates.Count == 0) return [];

        var raw = new List<MentionMatch>();
        foreach (var c in candidates)
        {
            var cmp = c.RequiresStrictCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (text.IndexOf(c.Text, cmp) < 0) continue; // cheap containment pre-filter

            // Lookarounds, not \b: \b beside a name's own leading/trailing punctuation ("…'Wolfpack'",
            // "Acme, Inc.") only matches when the neighbouring text is a word character, so those
            // names never tagged even written out in full. For word-edged names this is identical.
            var pattern = $@"(?<!\w){Regex.Escape(c.Text)}(?!\w)";
            var opts = c.RequiresStrictCase ? RegexOptions.None : RegexOptions.IgnoreCase;
            foreach (Match m in Regex.Matches(text, pattern, opts))
                raw.Add(new MentionMatch(m.Index, m.Length, c.EntityId, c.Name, c.EntityType));
        }

        if (raw.Count == 0) return [];

        var claimed = new bool[text.Length];
        var accepted = new List<MentionMatch>();
        foreach (var m in raw.OrderByDescending(x => x.Length).ThenBy(x => x.Start))
        {
            var overlaps = false;
            for (var i = m.Start; i < m.Start + m.Length; i++)
                if (claimed[i]) { overlaps = true; break; }
            if (overlaps) continue;

            for (var i = m.Start; i < m.Start + m.Length; i++) claimed[i] = true;
            accepted.Add(m);
        }

        return accepted.OrderBy(x => x.Start).ToList();
    }

    // Outline entity-tag round-trip (Bible→Outline refactor Phase 4b): capitalized word-groups
    // that LOOK like proper nouns but a completed Scan() pass left untagged — the residue a
    // human should either seed as a real entity or fix as a typo. Deliberately the same coarse
    // heuristic as ProseWriterRouter.FindUnknownEntityNames (capitalized-phrase regex + a
    // common-word stoplist), independently scoped here to Scan()'s own matches rather than to
    // UniverseGraphService.AllNodes() — this method has no graph dependency, only text + matches.
    private static readonly Regex ProperNounResiduePattern =
        new(@"\b([A-Z][a-z]{2,}(?:\s+[A-Z][a-z]{2,})*)\b", RegexOptions.Compiled);

    private static readonly HashSet<string> ResidueCommonWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "The", "This", "That", "Here", "There", "When", "What", "Where", "Who", "Which",
        "And", "But", "Yet", "For", "Nor", "So", "Then", "Now", "Just", "Still",
        "He", "She", "They", "His", "Her", "Their", "Its", "Our", "Your", "My",
        "After", "Before", "During", "Inside", "Outside", "Through", "Against",
        // Outline-format labels, not names.
        "Chapter", "Beat", "Book", "Outline",

        // Sentence-initial prose words (2026-09-04). The list above was tuned on OUTLINE text,
        // which is mostly fragments and labels. Run against real prose by --unresolved-nouns,
        // the top of the report was almost entirely sentence-openers: "Three" 93x, "Something"
        // 58x, "Someone" 56x, "Every" 52x — noise that buries the actual finding (a genuinely
        // unseeded name) below dozens of rows nobody will read. Recall still beats precision
        // here, so only words that cannot plausibly BE a name on their own are listed.
        "Something", "Someone", "Somebody", "Somewhere", "Somehow", "Sometimes",
        "Nothing", "Nobody", "Nowhere", "Neither", "Everything", "Everyone", "Everybody",
        "Anything", "Anyone", "Anybody", "Whatever", "Whoever", "Whenever", "Wherever",
        "Because", "Behind", "Below", "Above", "Beyond", "Beside", "Between", "Beneath",
        "Across", "Around", "Under", "Over", "Down", "From", "Into", "Onto", "Upon", "With",
        "Both", "Each", "Every", "Some", "Most", "Many", "Much", "More", "Less", "Same",
        "Maybe", "Perhaps", "Yeah", "Okay", "Yes", "Well", "Even", "Only", "Also", "Once",
        "Come", "Tell", "Take", "Give", "Keep", "Made", "Make", "Said", "Says", "Went",
        "Good", "Better", "Best", "Bad", "Worse", "Right", "Wrong", "Left", "Long", "Last",
        "Different", "Another", "Other", "Enough", "Almost", "Always", "Never", "Nearly",
        "Later", "Again", "Away", "Back", "Since", "Until", "While", "Though", "Although",
        "Today", "Tonight", "Tomorrow", "Yesterday", "Morning", "Evening", "Night",
        // Number words: never entities, and prose is full of them at sentence start.
        "One", "Two", "Three", "Four", "Five", "Six", "Seven", "Eight", "Nine", "Ten",
        "Eleven", "Twelve", "Thirteen", "Fourteen", "Fifteen", "Sixteen", "Seventeen",
        "Eighteen", "Nineteen", "Twenty", "Thirty", "Forty", "Fifty", "Sixty", "Seventy",
        "Eighty", "Ninety", "Hundred", "Thousand", "First", "Second", "Third",
        // Contraction stems the residue regex splits off an apostrophe ("Didn't" -> "Didn").
        "Didn", "Don", "Won", "Can", "Couldn", "Wouldn", "Shouldn", "Isn", "Wasn", "Aren",
        "Weren", "Hasn", "Hadn", "Haven", "Doesn", "Ain",
        // Weekdays and months: capitalized by grammar, never an entity row.
        "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday",
        "January", "February", "March", "April", "June", "July", "August",
        "September", "October", "November", "December",
        // Second prose pass — remaining high-frequency sentence-openers.
        "Either", "Instead", "Already", "Probably", "About", "Except", "Like", "None",
        "Half", "Full", "Close", "Small", "Large", "People", "Built", "Stay", "Waiting",
        "Everywhere", "Elsewhere", "Otherwise", "However", "Meanwhile", "Finally",
        "Behind", "Ahead", "Together", "Alone", "Enough",
    };

    /// <summary>Every distinct capitalized phrase in <paramref name="text"/> whose span was NOT
    /// claimed by <paramref name="matches"/> (a completed <see cref="Scan"/> pass) — the "resolves
    /// to no entity record" residue filed as an <c>EntityDrift</c> finding by
    /// <c>NodeDocService.GenerateAsync</c> / <c>CanonDocumentService.SetNodeOutlineSectionAsync</c>.
    /// Not a grammar check: a name that legitimately isn't an entity (a one-off descriptive phrase)
    /// still surfaces here for a human to dismiss — the mechanism's job is recall, not precision.
    ///
    /// <para>2026-09-06 — sentence-initial suppression. Precision had collapsed to roughly zero on
    /// outline text: 4,795 open EntityDrift findings corpus-wide (85% of that category, 18% of the
    /// ENTIRE findings table) came from this scan, and the sample was "Recontextualizes Kyle",
    /// "Orients", "Demonstrates", "Establishes Gantry", "Turns Vey", "Season Two". Those are
    /// sentence-opening verbs and chapter titles, not names. The defence up to now was the
    /// hand-maintained <see cref="ResidueCommonWords"/> list, which had already been extended
    /// twice (2026-09-04 and a "second prose pass") and cannot ever converge — it is trying to
    /// enumerate the English verb lexicon one incident at a time.</para>
    ///
    /// <para>The real signal is positional, not lexical: a capital immediately after a sentence
    /// boundary, a newline, or a list/heading marker carries NO evidence of being a proper noun,
    /// because English capitalises there anyway. So a leading token in that position is dropped.
    /// Recall is preserved by an evidence rule — the token is only dropped if that same word never
    /// appears capitalised MID-sentence anywhere else in the text. A genuinely unseeded name
    /// ("Gantry walked in… beside Gantry") still surfaces on its mid-sentence occurrence, while a
    /// verb that only ever opens a sentence disappears. Dropping the leading token also rescues
    /// the real name behind it: "Establishes Gantry" reduces to "Gantry", which then gets tested
    /// against the claimed spans on its own merits instead of being reported as one bogus phrase.</para></summary>
    public static List<string> FindUnresolvedProperNouns(string text, IReadOnlyList<MentionMatch> matches)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var claimed = matches.Select(m => (m.Start, End: m.Start + m.Length)).ToList();
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Evidence pass: which capitalised words ever appear MID-sentence? Those are real proper
        // nouns wherever they occur; everything else is only ever capitalised by position.
        var evidenced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in ProperNounResiduePattern.Matches(text))
        {
            if (StartsSentence(text, m.Index)) continue;
            foreach (var w in m.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                evidenced.Add(w);
        }

        foreach (Match m in ProperNounResiduePattern.Matches(text))
        {
            // Split the capitalised run into tokens, drop the ones a real entity already claims,
            // and regroup what is left into consecutive sub-runs. This is what separates
            // "Establishes Gantry" (Gantry is claimed → leaves the bare verb "Establishes") from
            // "Marisol Vega" (nothing claimed → stays one two-word candidate). Testing the whole
            // run against only its FIRST index, as this used to, made those two cases identical.
            var tokens = new List<(string Word, int Index)>();
            foreach (Match w in WordInRunPattern.Matches(m.Value))
                tokens.Add((w.Value, m.Index + w.Index));

            var run = new List<(string Word, int Index)>();
            foreach (var t in tokens)
            {
                if (claimed.Any(r => t.Index >= r.Start && t.Index < r.End))
                {
                    Emit(run);
                    run.Clear();
                    continue;
                }
                run.Add(t);
            }
            Emit(run);
        }
        return found;

        void Emit(List<(string Word, int Index)> run)
        {
            if (run.Count == 0) return;

            // A lone capital sitting where English capitalises by rule is not evidence of a name.
            // Only applied to a SINGLE surviving token: if two capitals stand together, position
            // explains the first but not the second, so the pair is a real candidate.
            if (run.Count == 1 && StartsSentence(text, run[0].Index) && !evidenced.Contains(run[0].Word))
                return;

            var name = string.Join(' ', run.Select(t => t.Word));
            if (name.Length <= 3 || ResidueCommonWords.Contains(name)) return;
            if (seen.Add(name)) found.Add(name);
        }
    }

    private static readonly Regex WordInRunPattern = new(@"[A-Z][a-z]{2,}", RegexOptions.Compiled);

    /// <summary>True when the capital at <paramref name="index"/> sits where English capitalises
    /// by rule rather than because the word is a name: start of text, after terminal punctuation,
    /// after a newline, or after a list/heading/label marker (outline text is full of "- ", "* ",
    /// "# ", "**", "1. " and "Label: " openers, all of which force a capital).</summary>
    private static bool StartsSentence(string text, int index)
    {
        int i = index - 1;
        for (; i >= 0; i--)
        {
            var c = text[i];
            if (c is ' ' or '\t' or '"' or '\'' or '(' or '[' or '_') continue;

            if (c is '\n' or '\r') return true;          // line start
            if (c is '.' or '!' or '?') return true;      // sentence end
            if (c is ':') return true;                    // "POV: Kyle" outline label

            // List/heading markers force a capital ONLY at line start. Mid-sentence these are
            // ordinary punctuation ("the thing—Kyle's thing"), where a capital IS name evidence,
            // so do not suppress there. Note ',' and ';' are deliberately absent from this whole
            // set: neither capitalises in English, so a capital after one is real evidence.
            if (c is '-' or '—' or '–' or '*' or '#' or '•' or '|' or '>')
            {
                for (int j = i - 1; j >= 0; j--)
                {
                    var p = text[j];
                    if (p is ' ' or '\t' or '-' or '—' or '–' or '*' or '#' or '•' or '|' or '>') continue;
                    return p is '\n' or '\r';
                }
                return true; // marker at start of text
            }
            return false;
        }
        return true; // start of text
    }

    /// <summary>
    /// The name matches plus the pronoun tags the writer placed, as one list for
    /// <see cref="ApplyTags"/>. A pronoun tag is kept exactly where it was written: its surface
    /// text cannot say who it means, so it is never re-derived. Any name match overlapping a
    /// pronoun span gives way (pronouns are stopwords, so this only guards odd aliases).
    /// <paramref name="pronounEntities"/> gives each tagged entity's current name and type; the
    /// "not a character" mark (empty guid) keeps <see cref="BeatMarkup.NotACharacterRepo"/>.
    /// </summary>
    public static List<MentionMatch> MergePronounTags(
        IReadOnlyList<MentionMatch> nameMatches,
        IReadOnlyList<BeatMarkup.PronounTag> pronounTags,
        IReadOnlyDictionary<Guid, (string Name, string EntityType)> pronounEntities)
    {
        if (pronounTags.Count == 0) return [.. nameMatches];
        var fixedMatches = pronounTags.Select(t => t.EntityId == Guid.Empty
            ? new MentionMatch(t.PlainStart, t.Length, Guid.Empty, BeatMarkup.NotACharacterRepo, BeatMarkup.NotACharacterRepo)
            : new MentionMatch(t.PlainStart, t.Length, t.EntityId,
                pronounEntities.TryGetValue(t.EntityId, out var e) ? e.Name : "",
                pronounEntities.TryGetValue(t.EntityId, out var e2) ? e2.EntityType : (t.Repo.Length > 0 ? t.Repo : "character")))
            .ToList();
        var kept = nameMatches.Where(n => !fixedMatches.Any(f => n.Start < f.Start + f.Length && f.Start < n.Start + n.Length));
        return kept.Concat(fixedMatches).OrderBy(m => m.Start).ToList();
    }

    /// <summary>The name matches plus any per-occurrence suppressions the writer placed
    /// (<see cref="BeatMarkup.SuppressedMention"/>, PRS-T16), as one list for <see cref="ApplyTags"/>.
    /// Exactly like <see cref="MergePronounTags"/>'s "not a character" handling, generalized to
    /// ordinary name text: a suppression at a position wins over any name match claiming that same
    /// span, and is written back as the same mark so it survives every future save undisturbed —
    /// unlike a <see cref="Stopwords"/> entry, it silences only the one occurrence it wraps, not
    /// every occurrence of that text corpus-wide.</summary>
    public static List<MentionMatch> MergeSuppressedMentions(
        IReadOnlyList<MentionMatch> nameMatches,
        IReadOnlyList<BeatMarkup.SuppressedMention> suppressed)
    {
        if (suppressed.Count == 0) return [.. nameMatches];
        var fixedMatches = suppressed
            .Select(s => new MentionMatch(s.PlainStart, s.Length, Guid.Empty, BeatMarkup.NotACharacterRepo, BeatMarkup.NotACharacterRepo))
            .ToList();
        var kept = nameMatches.Where(n => !fixedMatches.Any(f => n.Start < f.Start + f.Length && f.Start < n.Start + n.Length));
        return kept.Concat(fixedMatches).OrderBy(m => m.Start).ToList();
    }

    /// <summary>Wraps each accepted match in
    /// <c>&lt;entity repo="..." guid="..."&gt;matchedText&lt;/entity&gt;</c>, working right-to-left
    /// so earlier offsets stay valid as the string grows. <c>repo</c> carries the entity's
    /// <c>EntityType</c> (e.g. "character", "place") purely as a lookup-speed hint for future
    /// consumers — resolving a tag no longer requires a blind scan across every entity subtype
    /// table, just the one <c>repo</c> names.</summary>
    public static string ApplyTags(string text, IReadOnlyList<MentionMatch> matches)
    {
        if (matches.Count == 0) return text;

        var sb = new StringBuilder(text);
        foreach (var m in matches.OrderByDescending(x => x.Start))
        {
            var inner = sb.ToString(m.Start, m.Length);
            sb.Remove(m.Start, m.Length);
            sb.Insert(m.Start, $"""<entity repo="{m.EntityType}" guid="{m.EntityId}">{inner}</entity>""");
        }
        return sb.ToString();
    }

    /// <summary>Derives <c>BeatEntityMentions</c> for one beat directly from the tags already
    /// present in its (already-tagged) text — parsing, not re-scanning. Replaces the entity's
    /// canonical Name/EntityType from a fresh <c>Entities</c> lookup rather than trusting the
    /// tag's own inner text, since a renamed entity's tag can carry stale display text between
    /// edits (the tag's `guid` is the permanent fact; its inner text is not). Same
    /// replace-all-for-beat semantics as the name/alias-scan mechanism this supersedes
    /// (<see cref="EntityRamificationService.IndexBeatMentionsAsync"/>, left intact for
    /// not-yet-retagged beats via <c>--scan-entity-mentions</c>).</summary>
    public static async Task DeriveAndSaveMentionsAsync(
        IDbContextFactory<ProseDbContext> dbFactory, Guid beatId, string taggedText, CancellationToken ct = default)
    {
        var guids = BeatMarkup.ExtractEntityGuids(taggedText).ToList();

        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var entities = guids.Count == 0
            ? []
            : await db.Set<Entity>().AsNoTracking().IgnoreQueryFilters()
                .Where(e => guids.Contains(e.Id))
                .Select(e => new { e.Id, e.Name, e.EntityType })
                .ToListAsync(ct);

        var mentions = entities.Select(e => new BeatEntityMention
        {
            BeatId     = beatId,
            EntityId   = e.Id,
            EntityName = e.Name,
            EntityType = e.EntityType,
            CreatedAt  = DateTime.UtcNow,
        }).ToList();

        // ExecuteDelete commits on its own: without the transaction a failed insert left the beat
        // with no mention rows at all (the same fix as EntityRamificationService.IndexBeatMentionsAsync).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.BeatEntityMentions.Where(m => m.BeatId == beatId).ExecuteDeleteAsync(ct);
        if (mentions.Count > 0)
        {
            db.BeatEntityMentions.AddRange(mentions);
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
    }
}
