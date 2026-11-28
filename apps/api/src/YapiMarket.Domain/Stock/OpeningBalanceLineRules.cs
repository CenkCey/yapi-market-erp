using System.Globalization;

namespace YapiMarket.Domain.Stock;

/// <summary>One typed line of a create/replace request (already parsed, so the quantity is a valid non-negative <see cref="Quantity"/>).</summary>
public readonly record struct OpeningLineInput(int VariantId, StockLocationCode Location, Quantity Quantity);

/// <summary>Error paths of opening-balance lines (contract keys <c>lines</c> and <c>lines[i].variantId|location|quantity</c>, zero-based).</summary>
public static class OpeningBalancePaths
{
    public const string Lines = "lines";

    public static string VariantId(int index) => Line(index, "variantId");

    public static string Location(int index) => Line(index, "location");

    public static string Quantity(int index) => Line(index, "quantity");

    public static string Item(int index) => string.Create(CultureInfo.InvariantCulture, $"lines[{index}]");

    private static string Line(int index, string field) => string.Create(CultureInfo.InvariantCulture, $"lines[{index}].{field}");
}

/// <summary>
/// Line rules of an opening-balance document (ADR-020, ADR-039 D12, contract 0.5.0): 1..1000 lines; variant must exist (inactive is
/// fine, ADR-041 D10); location SHELF_AREA or WAREHOUSE; quantity &gt; 0 and &lt;= <see cref="StockLimits.MaxOpeningLineQuantity"/>, integral
/// when the variant's unit disallows fractions; the same variant x location at most once per document. Duplicates are reported on
/// the <c>variantId</c> key of every later occurrence. Whether a variant x location was already opened is NOT checked here (post time).
/// <paramref name="fractionRules"/> maps a variant id to <c>Unit.AllowsFractionalQuantity</c>; a missing key means the variant does not exist.
/// </summary>
public static class OpeningBalanceLineRules
{
    public static ValidationIssue? ValidateCount(int count) =>
        count is >= StockLimits.MinOpeningLines and <= StockLimits.MaxOpeningLines
            ? null
            : new ValidationIssue(
                OpeningBalancePaths.Lines,
                count < StockLimits.MinOpeningLines ? ValidationIssueCodes.Required : ValidationIssueCodes.OutOfRange,
                $"lines must contain {StockLimits.MinOpeningLines}..{StockLimits.MaxOpeningLines} items.");

    /// <summary>Returns true when the variant is acceptable; otherwise adds an issue on <c>lines[i].variantId</c>.</summary>
    public static bool ValidateVariant(int index, int variantId, IReadOnlyDictionary<int, bool> fractionRules, ICollection<ValidationIssue> issues)
    {
        if (variantId < 1)
        {
            issues.Add(new(OpeningBalancePaths.VariantId(index), ValidationIssueCodes.OutOfRange, "variantId must be a positive integer."));
            return false;
        }

        if (!fractionRules.ContainsKey(variantId))
        {
            issues.Add(new(OpeningBalancePaths.VariantId(index), ValidationIssueCodes.UnknownVariant, "The variant does not exist."));
            return false;
        }

        return true;
    }

    public static bool ValidateLocation(int index, StockLocationCode location, ICollection<ValidationIssue> issues)
    {
        if (Enum.IsDefined(location) && StockLocations.IsOpeningTarget(location))
        {
            return true;
        }

        issues.Add(new(OpeningBalancePaths.Location(index), ValidationIssueCodes.LocationNotAllowed, "location must be SHELF_AREA or WAREHOUSE."));
        return false;
    }

    /// <param name="variantAllowsFractions">null when the variant is unknown (then the fraction rule is skipped; the variant itself is reported).</param>
    public static bool ValidateQuantity(int index, Quantity quantity, bool? variantAllowsFractions, ICollection<ValidationIssue> issues)
    {
        var path = OpeningBalancePaths.Quantity(index);
        if (!quantity.IsPositive)
        {
            issues.Add(new(path, ValidationIssueCodes.NotPositive, "quantity must be greater than 0.000."));
            return false;
        }

        if (!quantity.IsWithinSingleLineBound)
        {
            issues.Add(new(path, ValidationIssueCodes.ExceedsMaximum, "quantity must be at most 999999999.999."));
            return false;
        }

        if (variantAllowsFractions == false && !quantity.IsIntegral)
        {
            issues.Add(new(path, ValidationIssueCodes.FractionNotAllowed, "The unit of this variant does not allow fractional quantities."));
            return false;
        }

        return true;
    }

    /// <summary>Adds an issue on <c>lines[i].variantId</c> for every occurrence of a (variant, location) pair after its first.</summary>
    public static void ValidateDuplicates(IEnumerable<(int Index, int VariantId, StockLocationCode Location)> keys, ICollection<ValidationIssue> issues)
    {
        var seen = new HashSet<(int, StockLocationCode)>();
        foreach (var (index, variantId, location) in keys)
        {
            if (!seen.Add((variantId, location)))
            {
                issues.Add(new(OpeningBalancePaths.VariantId(index), ValidationIssueCodes.Duplicate,
                    "The same variant and location appear more than once in this document."));
            }
        }
    }

    /// <summary>Full validation of typed lines. With a bad line count only the <c>lines</c> issue is returned (no per-line work).</summary>
    public static IReadOnlyList<ValidationIssue> Validate(IReadOnlyList<OpeningLineInput> lines, IReadOnlyDictionary<int, bool> fractionRules)
    {
        ArgumentNullException.ThrowIfNull(lines);
        ArgumentNullException.ThrowIfNull(fractionRules);

        var issues = new List<ValidationIssue>();
        if (ValidateCount(lines.Count) is { } countIssue)
        {
            issues.Add(countIssue);
            return issues;
        }

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            ValidateVariant(i, line.VariantId, fractionRules, issues);
            ValidateLocation(i, line.Location, issues);
            bool? allowsFractions = fractionRules.TryGetValue(line.VariantId, out var allows) ? allows : null;
            ValidateQuantity(i, line.Quantity, allowsFractions, issues);
        }

        ValidateDuplicates(lines.Select((l, i) => (i, l.VariantId, l.Location)), issues);
        return issues;
    }
}
