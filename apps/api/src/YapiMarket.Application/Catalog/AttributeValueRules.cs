using YapiMarket.Domain.Catalog;

namespace YapiMarket.Application.Catalog;

/// <summary>
/// Semantic rules of a variant's attribute value set (contract 0.5.4), shared by replaceVariantAttributes, createVariant and updateVariant.
/// Errors go to <see cref="CatalogIssues"/> under <c>{prefix}[i].attributeDefinitionId|optionId|value</c>; a missing REQUIRED attribute (A1) under <c>{prefix}</c>.
/// </summary>
internal static class AttributeValueRules
{
    /// <summary>The normalised set, or null when <paramref name="issues"/> got an error.</summary>
    public static IReadOnlyList<AttributeValueInput>? Validate(
        IReadOnlyList<AttributeValueInput> input, IReadOnlyList<AttributeRule> rules, string prefix, CatalogIssues issues)
    {
        var result = new List<AttributeValueInput>(input.Count);
        var seen = new HashSet<int>();
        var failed = false;
        if (input.Count > CatalogLimits.MaxVariantAttributeValues)
        {
            issues.Add(prefix, $"{prefix} must contain at most {CatalogLimits.MaxVariantAttributeValues} items.");
            return null;
        }

        for (var i = 0; i < input.Count; i++)
        {
            var item = input[i];
            var key = $"{prefix}[{i}]";
            var rule = rules.FirstOrDefault(r => r.Id == item.AttributeDefinitionId);
            if (rule is null)
            {
                issues.Add($"{key}.attributeDefinitionId", "attributeDefinitionId must be an attribute definition of the family's category.");
                failed = true;
                continue;
            }

            if (!seen.Add(rule.Id))
            {
                issues.Add($"{key}.attributeDefinitionId", "The attribute is repeated; each definition may appear once.");
                failed = true;
                continue;
            }

            if (rule.Type == AttributeType.Option)
            {
                if (item.Value is not null) { issues.Add($"{key}.value", "value must be null for an OPTION attribute."); failed = true; }
                else if (item.OptionId is not { } optionId || !rule.Options.Any(o => o.OptionId == optionId && o.IsActive))
                {
                    issues.Add($"{key}.optionId", "optionId must be an active option of this attribute.");
                    failed = true;
                }
                else result.Add(item);
                continue;
            }

            if (item.OptionId is not null) { issues.Add($"{key}.optionId", "optionId must be null for a non-OPTION attribute."); failed = true; continue; }
            if (AttributeValueFormats.Normalize(rule.Type, item.Value) is not { } value)
            {
                issues.Add($"{key}.value", rule.Type switch
                {
                    AttributeType.Text => $"value must be 1 to {CatalogLimits.AttributeTextValueMaxLength} characters.",
                    AttributeType.Number => "value must be a canonical decimal string (at most 12 integer and 6 fraction digits, no exponent or leading zeros).",
                    _ => "value must be \"true\" or \"false\".",
                });
                failed = true;
                continue;
            }

            result.Add(item with { Value = value });
        }

        CheckRequired(rules, seen, prefix, issues);
        return failed ? null : result; // a missing required attribute is in issues; callers check issues.Any
    }

    /// <summary>A1: every REQUIRED definition of the category must have a value in <paramref name="present"/>.</summary>
    public static void CheckRequired(IReadOnlyList<AttributeRule> rules, IReadOnlySet<int> present, string prefix, CatalogIssues issues)
    {
        var missing = rules.Where(r => r.IsRequired && !present.Contains(r.Id)).Select(r => r.Key).ToList();
        if (missing.Count > 0) issues.Add(prefix, $"Required attributes without a value: {string.Join(", ", missing)}.");
    }
}
