namespace Prose.Core.Data.Entities;

/// <summary>The values <see cref="Node.NarrativeMode"/> takes; see that property for what each means.</summary>
public static class NarrativeModes
{
    public const string Original = "original";
    public const string Retelling = "retelling";
    public const string Historical = "historical";

    public static readonly IReadOnlyList<string> Valid = [Original, Retelling, Historical];
}
