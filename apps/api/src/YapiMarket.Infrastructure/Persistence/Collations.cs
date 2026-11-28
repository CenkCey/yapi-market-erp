namespace YapiMarket.Infrastructure.Persistence;

/// <summary>
/// Column collations (ADR-037). Display names use Turkish rules so that sorting and equality treat
/// i/I/İ/ı correctly. Codes (SKU, unit code) use a culture-neutral collation so that "i" and "I" are
/// the same letter and "ı"/"İ" do not become distinct from ASCII input.
/// </summary>
public static class Collations
{
    public const string TurkishName = "Turkish_100_CI_AS";
    public const string CodeNeutral = "Latin1_General_100_CI_AS";
}
