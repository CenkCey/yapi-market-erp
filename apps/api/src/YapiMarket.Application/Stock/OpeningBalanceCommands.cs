using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

// Commands carry values the Api has already parsed from the HTTP request (path id, If-Match via EntityTag.ParseIfMatch,
// Idempotency-Key checked with IdempotencyKeyRules, user id from the principal). Handlers are NOT part of this stage.
// Required order of checks (contract): 401, 403, 415, 400 (body validation including unknown variants), 404 (document), 428 (If-Match missing),
// then for post: idempotency (Replay/KeyReused), then 409 in the order STALE_VERSION, INVALID_STATE_TRANSITION, OPENING_BALANCE_EXISTS.

/// <summary>
/// One line as sent by the client. <see cref="Location"/> and <see cref="Quantity"/> are the raw wire strings (null when the member was
/// missing or null); <see cref="OpeningLinesValidator"/> parses them strictly.
/// </summary>
public sealed record OpeningLineRequest(int VariantId, string? Location, string? Quantity);

public sealed record CreateOpeningBalanceCommand(Guid UserId, IReadOnlyList<OpeningLineRequest>? Lines);

/// <summary><paramref name="IfMatch"/> null = header missing (428 after the 404 check).</summary>
public sealed record ReplaceOpeningBalanceLinesCommand(Guid UserId, long OpeningBalanceId, EntityTag? IfMatch, IReadOnlyList<OpeningLineRequest>? Lines);

/// <summary>No body. <paramref name="IfMatch"/> null = header missing. The idempotency scope is (UserId, <see cref="StockOperations.PostOpeningBalance"/>, IdempotencyKey).</summary>
public sealed record PostOpeningBalanceCommand(Guid UserId, long OpeningBalanceId, EntityTag? IfMatch, string IdempotencyKey)
{
    public IdempotencyScope Scope => new(UserId, StockOperations.PostOpeningBalance, IdempotencyKey);

    /// <summary>Operation + path only (no body, headers are not part of the hash).</summary>
    public string ComputeRequestHash() => RequestHash.ForOpeningBalanceAction(StockOperations.PostOpeningBalance, OpeningBalanceId);
}

/// <summary>No body, no idempotency key (a repeated cancel is STALE_VERSION or INVALID_STATE_TRANSITION).</summary>
public sealed record CancelOpeningBalanceCommand(Guid UserId, long OpeningBalanceId, EntityTag? IfMatch);

/// <summary>Result of validating request lines. <see cref="Lines"/> is only meaningful when <see cref="IsValid"/>.</summary>
public sealed record OpeningLinesValidation(IReadOnlyList<ValidationIssue> Issues, IReadOnlyList<OpeningLineInput> Lines)
{
    public bool IsValid => Issues.Count == 0;
}

/// <summary>
/// Validates the lines of create/replace requests with the contract rules and error keys (<c>lines</c>, <c>lines[i].variantId|location|quantity</c>,
/// zero-based). Parsing is strict: location is the exact wire code SHELF_AREA or WAREHOUSE; quantity is the canonical <c>Quantity</c> string.
/// Then the domain rules apply (> 0, &lt;= 999999999.999, integral for non-fractional units, unknown variant, duplicates).
/// </summary>
public static class OpeningLinesValidator
{
    /// <summary>Distinct, positive variant ids of the request, for loading <see cref="IVariantQuantityRules"/> (at most 1000 are looked at).</summary>
    public static IReadOnlyCollection<int> ExtractVariantIds(IReadOnlyList<OpeningLineRequest>? lines)
    {
        if (lines is null || lines.Count > StockLimits.MaxOpeningLines)
        {
            return [];
        }

        return lines.Where(l => l is not null && l.VariantId >= 1).Select(l => l.VariantId).Distinct().Order().ToList();
    }

    /// <param name="fractionRules">Variant id to <c>AllowsFractionalQuantity</c> for the variants that exist.</param>
    public static OpeningLinesValidation Validate(IReadOnlyList<OpeningLineRequest>? lines, IReadOnlyDictionary<int, bool> fractionRules)
    {
        ArgumentNullException.ThrowIfNull(fractionRules);

        var issues = new List<ValidationIssue>();
        if (lines is null)
        {
            issues.Add(new(OpeningBalancePaths.Lines, ValidationIssueCodes.Required, "lines is required."));
            return new OpeningLinesValidation(issues, []);
        }

        if (OpeningBalanceLineRules.ValidateCount(lines.Count) is { } countIssue)
        {
            issues.Add(countIssue);
            return new OpeningLinesValidation(issues, []);
        }

        var typed = new List<OpeningLineInput>(lines.Count);
        var duplicateKeys = new List<(int Index, int VariantId, StockLocationCode Location)>(lines.Count);

        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line is null)
            {
                issues.Add(new(OpeningBalancePaths.Item(i), ValidationIssueCodes.Required, "A line must be an object."));
                continue;
            }

            var variantOk = OpeningBalanceLineRules.ValidateVariant(i, line.VariantId, fractionRules, issues);

            var locationOk = false;
            StockLocationCode location = default;
            if (line.Location is null)
            {
                issues.Add(new(OpeningBalancePaths.Location(i), ValidationIssueCodes.Required, "location is required."));
            }
            else if (!StockLocations.TryParse(line.Location, out location))
            {
                issues.Add(new(OpeningBalancePaths.Location(i), ValidationIssueCodes.InvalidValue, "location must be SHELF_AREA or WAREHOUSE."));
            }
            else
            {
                locationOk = OpeningBalanceLineRules.ValidateLocation(i, location, issues);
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
                    "quantity must be a canonical quantity string with exactly three decimals, for example \"12.000\"."));
            }
            else
            {
                bool? allowsFractions = fractionRules.TryGetValue(line.VariantId, out var allows) ? allows : null;
                quantityOk = OpeningBalanceLineRules.ValidateQuantity(i, quantity, allowsFractions, issues);
            }

            if (line.VariantId >= 1 && locationOk)
            {
                duplicateKeys.Add((i, line.VariantId, location));
            }

            if (variantOk && locationOk && quantityOk)
            {
                typed.Add(new OpeningLineInput(line.VariantId, location, quantity));
            }
        }

        OpeningBalanceLineRules.ValidateDuplicates(duplicateKeys, issues);
        return new OpeningLinesValidation(issues, issues.Count == 0 ? typed : []);
    }
}
