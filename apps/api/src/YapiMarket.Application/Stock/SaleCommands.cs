using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

// Commands carry values the Api has already parsed (path id, If-Match via EntityTag.ParseIfMatch, Idempotency-Key checked with IdempotencyKeyRules, user id).
// Check order (contract 0.5.6): 401, 403, 415, 400 (headers, path, body incl. unknown variants), 404, 428, idempotency, 409 in the order STALE_VERSION,
// INVALID_STATE_TRANSITION (cancel) / VARIANT_INACTIVE, FRACTION_NOT_ALLOWED, INSUFFICIENT_STOCK (create).

/// <summary>One line as sent by the client; <see cref="Quantity"/> is the raw wire string (null when missing or null).</summary>
public sealed record SaleLineRequest(int VariantId, string? Quantity);

public sealed record CreateSaleCommand(Guid UserId, string IdempotencyKey, IReadOnlyList<SaleLineRequest>? Lines)
{
    public IdempotencyScope Scope => new(UserId, StockOperations.CreateSale, IdempotencyKey);
}

/// <summary><paramref name="IfMatch"/> null = header missing (428 after the 404 check). <paramref name="Reason"/> is the raw wire value.</summary>
public sealed record CancelSaleCommand(Guid UserId, long SaleId, EntityTag? IfMatch, string IdempotencyKey, string? Reason)
{
    public IdempotencyScope Scope => new(UserId, StockOperations.CancelSale, IdempotencyKey);
}

/// <summary>Result of validating request lines. <see cref="Lines"/> carries a zero unit price (the price is read under the lock) and is only meaningful when valid.</summary>
public sealed record SaleLinesValidation(IReadOnlyList<ValidationIssue> Issues, IReadOnlyList<SaleLineInput> Lines)
{
    public bool IsValid => Issues.Count == 0;
}

/// <summary>
/// Validates the lines of <c>createSale</c> with the contract error keys (<c>lines</c>, <c>lines[i].variantId|quantity</c>, zero-based). Parsing is strict
/// (canonical <c>Quantity</c> string). Fractions are NOT checked here: they depend on the committed unit and are 409 FRACTION_NOT_ALLOWED in the handler.
/// </summary>
public static class SaleLinesValidator
{
    public static IReadOnlyCollection<int> ExtractVariantIds(IReadOnlyList<SaleLineRequest>? lines)
    {
        if (lines is null || lines.Count > StockLimits.MaxSaleLines)
        {
            return [];
        }

        return lines.Where(l => l is not null && l.VariantId >= 1).Select(l => l.VariantId).Distinct().Order().ToList();
    }

    /// <param name="existingVariantIds">Ids of the variants that exist (inactive included: VARIANT_INACTIVE is a 409 under the lock).</param>
    public static SaleLinesValidation Validate(IReadOnlyList<SaleLineRequest>? lines, IReadOnlySet<int> existingVariantIds)
    {
        ArgumentNullException.ThrowIfNull(existingVariantIds);

        var issues = new List<ValidationIssue>();
        if (lines is null)
        {
            issues.Add(new(OpeningBalancePaths.Lines, ValidationIssueCodes.Required, "lines is required."));
            return new SaleLinesValidation(issues, []);
        }

        if (SaleLineRules.ValidateCount(lines.Count) is { } countIssue)
        {
            issues.Add(countIssue);
            return new SaleLinesValidation(issues, []);
        }

        var typed = new List<SaleLineInput>(lines.Count);
        var duplicateKeys = new List<(int Index, int VariantId)>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line is null)
            {
                issues.Add(new(OpeningBalancePaths.Item(i), ValidationIssueCodes.Required, "A line must be an object."));
                continue;
            }

            var variantOk = false;
            if (line.VariantId < 1)
            {
                issues.Add(new(OpeningBalancePaths.VariantId(i), ValidationIssueCodes.OutOfRange, "variantId must be a positive integer."));
            }
            else if (!existingVariantIds.Contains(line.VariantId))
            {
                issues.Add(new(OpeningBalancePaths.VariantId(i), ValidationIssueCodes.UnknownVariant, "The variant does not exist."));
            }
            else
            {
                variantOk = true;
            }

            var quantityOk = false;
            Quantity quantity = default;
            if (line.Quantity is null)
            {
                issues.Add(new(OpeningBalancePaths.Quantity(i), ValidationIssueCodes.Required, "quantity is required."));
            }
            else if (!Quantity.TryParse(line.Quantity, out quantity))
            {
                issues.Add(new(OpeningBalancePaths.Quantity(i), ValidationIssueCodes.InvalidFormat,
                    "quantity must be a canonical quantity string with exactly three decimals, for example \"2.000\"."));
            }
            else
            {
                quantityOk = SaleLineRules.ValidateQuantity(i, quantity, issues);
            }

            if (line.VariantId >= 1)
            {
                duplicateKeys.Add((i, line.VariantId));
            }

            if (variantOk && quantityOk)
            {
                typed.Add(new SaleLineInput(line.VariantId, quantity, 0m));
            }
        }

        SaleLineRules.ValidateDuplicates(duplicateKeys, issues);
        return new SaleLinesValidation(issues, issues.Count == 0 ? typed : []);
    }
}
