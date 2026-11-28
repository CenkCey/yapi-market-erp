using System.Globalization;
using System.Text.RegularExpressions;

namespace YapiMarket.Domain.Catalog;

/// <summary>One item of a value set as sent by the client: OPTION definitions use <see cref="OptionId"/>, the other types use <see cref="Value"/>.</summary>
public sealed record AttributeValueInput(int AttributeDefinitionId, int? OptionId, string? Value);

/// <summary>
/// The value a variant has for one attribute definition (ADR-047 slice S3). Key (VariantId, AttributeDefinitionId): at most one value per
/// definition. Exactly one of <see cref="OptionId"/> (type OPTION) and <see cref="Value"/> (TEXT, NUMBER, BOOLEAN) is set. Rows are replaced as a set.
/// </summary>
public class VariantAttributeValue
{
    private VariantAttributeValue() { } // EF Core

    public VariantAttributeValue(int variantId, int attributeDefinitionId, int? optionId, string? value)
    {
        VariantId = Guard.PositiveId(variantId, nameof(variantId));
        AttributeDefinitionId = Guard.PositiveId(attributeDefinitionId, nameof(attributeDefinitionId));
        if ((optionId is null) == (value is null)) throw new ArgumentException("Exactly one of optionId and value must be set.");
        OptionId = optionId is { } id ? Guard.PositiveId(id, nameof(optionId)) : null;
        Value = value is null ? null : Guard.RequiredText(value, CatalogLimits.AttributeTextValueMaxLength, nameof(value));
    }

    public int VariantId { get; private set; }
    public int AttributeDefinitionId { get; private set; }
    public int? OptionId { get; private set; }
    public string? Value { get; private set; }
}

/// <summary>Format rules of the non-OPTION value types (contract <c>AttributeType</c>).</summary>
public static partial class AttributeValueFormats
{
    // NUMBER: precision 18, scale 6 -> at most 12 integer digits and 6 fraction digits; no exponent, no '+', no leading zeros.
    [GeneratedRegex(@"^-?(0|[1-9][0-9]{0,11})(\.[0-9]{1,6})?\z", RegexOptions.CultureInvariant)]
    private static partial Regex NumberPattern();

    /// <summary>The stored form of <paramref name="raw"/> for a TEXT, NUMBER or BOOLEAN value, or null when it is not valid for the type.</summary>
    public static string? Normalize(AttributeType type, string? raw)
    {
        switch (type)
        {
            case AttributeType.Text:
                var text = raw?.Trim() ?? string.Empty;
                return text.Length is >= 1 and <= CatalogLimits.AttributeTextValueMaxLength ? text : null;
            case AttributeType.Number:
                // "-0" and "-0.0" are not canonical (negative zero).
                return raw is not null && NumberPattern().IsMatch(raw)
                    && !(raw[0] == '-' && decimal.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture) == 0m) ? raw : null;
            case AttributeType.Boolean:
                return raw is "true" or "false" ? raw : null;
            default:
                return null;
        }
    }
}
