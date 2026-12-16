namespace Prose.Core.Models.Graph;

/// <summary>
/// The standard relation vocabulary (PRS-T1688): every link in a universe's graph uses one of these types, each stored
/// in one direction only. The value is the type's inverse — the same relationship read from the other end — and a
/// symmetric type names itself. A link written under an inverse name ("child_of", "manufactures") is turned around
/// onto the standard type ("parent_of", "manufactured_by"). Free wordings ("Haul-master / foster father") reach a
/// standard type through the RelationTypeAliases registry and keep their wording as the link's description.
/// </summary>
public static class RelationVocabulary
{
    public static readonly IReadOnlyDictionary<string, string> Standard = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // making, selling, owning
        ["manufactured_by"] = "manufactures",
        ["distributed_by"] = "distributes",
        ["available_at"] = "sells",
        ["owned_by"] = "owns",
        ["subsidiary_of"] = "parent_company_of",
        ["ceo_of"] = "led_by",
        ["run_by_supermind"] = "runs",
        ["published_by"] = "publishes",
        ["reports_for"] = "has_reporter",
        ["works_for"] = "employer_of",
        ["member_of"] = "has_member",
        ["supervises"] = "reports_to",
        // place
        ["located_at"] = "location_of",
        ["lives_at"] = "home_of",
        ["frequents"] = "frequented_by",
        ["adjacent_to"] = "adjacent_to",
        ["controls_territory"] = "territory_of",
        ["governs"] = "governed_by",
        // things
        ["wields"] = "wielded_by",
        ["wears"] = "worn_by",
        ["uses"] = "used_by",
        ["built_on"] = "basis_of",
        ["enables"] = "enabled_by",
        ["made_of"] = "material_of",
        ["part_of"] = "has_part",
        // supply chains (law 01a27d93: every chain ends in corruption)
        ["supplied_by"] = "supplies",
        ["extracted_at"] = "extraction_site_of",
        ["complicit_in"] = "implicates",
        // people
        ["parent_of"] = "child_of",
        ["sibling_of"] = "sibling_of",
        ["spouse_of"] = "spouse_of",
        ["romantic_partner_of"] = "romantic_partner_of",
        ["family_of"] = "family_of",
        ["friend_of"] = "friend_of",
        ["knows"] = "knows",
        ["neighbor_of"] = "neighbor_of",
        ["mentor_of"] = "mentored_by",
        ["allied_with"] = "allied_with",
        ["rival_of"] = "rival_of",
        ["enemy_of"] = "enemy_of",
        ["client_of"] = "serves",
        ["owes"] = "owed_by",
        ["informant_of"] = "informed_by",
        ["investigates"] = "investigated_by",
        ["treats"] = "patient_of",
        ["protects"] = "protected_by",
        ["attacked"] = "attacked_by",
        ["killed"] = "killed_by",
        // story
        ["witnessed"] = "witnessed_by",
        ["caused"] = "caused_by",
        ["attributed_to"] = "said",
        ["associated_with"] = "associated_with",
        ["mentioned_in"] = "mentions",
    };

    /// <summary>Inverse name -> the standard type it is the reverse of ("child_of" -> "parent_of").</summary>
    public static readonly IReadOnlyDictionary<string, string> InverseOf = Standard
        .Where(kv => kv.Value != kv.Key && !Standard.ContainsKey(kv.Value))
        .ToDictionary(kv => kv.Value, kv => kv.Key, StringComparer.Ordinal);

    /// <summary>The registry's normal form of a wording: trimmed, lower case, spaces as underscores.</summary>
    public static string Normalize(string wording) => wording.Trim().ToLowerInvariant().Replace(' ', '_');

    /// <summary>
    /// A wording -> (standard type, turned around?). Standard names and inverse names resolve directly; anything else
    /// through <paramref name="aliases"/> (normalized wording -> standard or inverse name). Null when unknown.
    /// </summary>
    public static (string Type, bool Reversed)? Resolve(string wording, IReadOnlyDictionary<string, string> aliases)
    {
        var key = Normalize(wording);
        if (Standard.ContainsKey(key)) return (key, false);
        if (InverseOf.TryGetValue(key, out var std)) return (std, true);
        if (aliases.TryGetValue(key, out var mapped))
        {
            if (Standard.ContainsKey(mapped)) return (mapped, false);
            if (InverseOf.TryGetValue(mapped, out var std2)) return (std2, true);
        }
        return null;
    }

    /// <summary>A wording a person wrote (spaces, slashes, capitals, punctuation) rather than a snake_case synonym.</summary>
    public static bool IsHandWritten(string wording) =>
        wording.Any(c => c == ' ' || c == '/' || c == ',' || c == ';' || c == '(' || c == '—' || char.IsUpper(c));
}
