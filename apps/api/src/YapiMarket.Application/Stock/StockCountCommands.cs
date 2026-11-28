using YapiMarket.Domain.Stock;

namespace YapiMarket.Application.Stock;

// Commands carry values the Api has already parsed (path id, If-Match via EntityTag.ParseIfMatch, Idempotency-Key checked with IdempotencyKeyRules, user id and the two
// count permissions of the caller). Check order (contract 0.5.7): 401, 403 (policy), 415, 400 (headers, path, body incl. unknown variants), 403 FORBIDDEN (a line's location
// needs a count permission the caller lacks), 404, 428, 403 FOUR_EYES_REQUIRED / FORBIDDEN (actor), idempotency, then 409 in the order STALE_VERSION,
// INVALID_STATE_TRANSITION (approve, reject, cancel) / FRACTION_NOT_ALLOWED, COUNT_PENDING (create) / INSUFFICIENT_STOCK (approve).

/// <summary>One line as sent by the client; every value is the raw wire form (null when missing or null).</summary>
public sealed record StockCountLineRequest(int VariantId, string? Location, string? CountedQuantity, string? Reason, string? Note);

/// <summary><paramref name="CanCountShelf"/> / <paramref name="CanCountWarehouse"/> are the caller's <c>Stock.Count.Shelf</c> / <c>Stock.Count.Warehouse</c> (ADR-048 D6, checked per line).</summary>
public sealed record CreateStockCountCommand(
    Guid UserId, string IdempotencyKey, IReadOnlyList<StockCountLineRequest>? Lines, bool CanCountShelf, bool CanCountWarehouse)
{
    public IdempotencyScope Scope => new(UserId, StockOperations.CreateStockCount, IdempotencyKey);
}

/// <summary>No body. <paramref name="IfMatch"/> null = header missing (428 after the 404 check).</summary>
public sealed record ApproveStockCountCommand(Guid UserId, long StockCountId, EntityTag? IfMatch, string IdempotencyKey)
{
    public IdempotencyScope Scope => new(UserId, StockOperations.ApproveStockCount, IdempotencyKey);
}

/// <summary>No body, no idempotency key (a repeated reject is STALE_VERSION or INVALID_STATE_TRANSITION).</summary>
public sealed record RejectStockCountCommand(Guid UserId, long StockCountId, EntityTag? IfMatch);

/// <summary>No body, no idempotency key. Only the counter may cancel.</summary>
public sealed record CancelStockCountCommand(Guid UserId, long StockCountId, EntityTag? IfMatch);

/// <summary>Result of validating request lines. <see cref="Lines"/> carries a zero system quantity (read under the lock) and is only meaningful when valid.</summary>
public sealed record StockCountLinesValidation(IReadOnlyList<ValidationIssue> Issues, IReadOnlyList<StockCountLineInput> Lines)
{
    public bool IsValid => Issues.Count == 0;
}

/// <summary>
/// Validates the lines of <c>createStockCount</c> with the contract error keys (<c>lines</c>, <c>lines[i].variantId|location|countedQuantity|reason|note</c>, zero-based).
/// Parsing is strict (exact wire codes, canonical <c>Quantity</c> string). Fractions are NOT checked here: they depend on the committed unit (409 FRACTION_NOT_ALLOWED).
/// </summary>
public static class StockCountLinesValidator
{
    public static IReadOnlyCollection<int> ExtractVariantIds(IReadOnlyList<StockCountLineRequest>? lines)
    {
        if (lines is null || lines.Count > StockLimits.MaxCountLines)
        {
            return [];
        }

        return lines.Where(l => l is not null && l.VariantId >= 1).Select(l => l.VariantId).Distinct().Order().ToList();
    }

    /// <param name="existingVariantIds">Ids of the variants that exist (inactive included: stock of a deactivated variant can still be counted).</param>
    public static StockCountLinesValidation Validate(IReadOnlyList<StockCountLineRequest>? lines, IReadOnlySet<int> existingVariantIds)
    {
        ArgumentNullException.ThrowIfNull(existingVariantIds);

        var issues = new List<ValidationIssue>();
        if (lines is null)
        {
            issues.Add(new(OpeningBalancePaths.Lines, ValidationIssueCodes.Required, "lines is required."));
            return new StockCountLinesValidation(issues, []);
        }

        if (StockCountLineRules.ValidateCount(lines.Count) is { } countIssue)
        {
            issues.Add(countIssue);
            return new StockCountLinesValidation(issues, []);
        }

        var typed = new List<StockCountLineInput>(lines.Count);
        var duplicateKeys = new List<(int Index, int VariantId, StockLocationCode Location)>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line is null)
            {
                issues.Add(new(OpeningBalancePaths.Item(i), ValidationIssueCodes.Required, "A line must be an object."));
                continue;
            }

            var ok = true;
            if (line.VariantId < 1)
            {
                issues.Add(new(OpeningBalancePaths.VariantId(i), ValidationIssueCodes.OutOfRange, "variantId must be a positive integer."));
                ok = false;
            }
            else if (!existingVariantIds.Contains(line.VariantId))
            {
                issues.Add(new(OpeningBalancePaths.VariantId(i), ValidationIssueCodes.UnknownVariant, "The variant does not exist."));
                ok = false;
            }

            StockLocationCode location = default;
            if (line.Location is null)
            {
                issues.Add(new(OpeningBalancePaths.Location(i), ValidationIssueCodes.Required, "location is required."));
                ok = false;
            }
            else if (!StockLocations.TryParse(line.Location, out location) || !StockLocations.IsOpeningTarget(location))
            {
                issues.Add(new(OpeningBalancePaths.Location(i), ValidationIssueCodes.LocationNotAllowed, "location must be SHELF_AREA or WAREHOUSE."));
                ok = false;
            }

            Quantity counted = default;
            if (line.CountedQuantity is null)
            {
                issues.Add(new(StockCountPaths.CountedQuantity(i), ValidationIssueCodes.Required, "countedQuantity is required."));
                ok = false;
            }
            else if (!Quantity.TryParse(line.CountedQuantity, out counted))
            {
                issues.Add(new(StockCountPaths.CountedQuantity(i), ValidationIssueCodes.InvalidFormat,
                    "countedQuantity must be a canonical quantity string with exactly three decimals, for example \"2.000\"."));
                ok = false;
            }
            else if (!StockCountLineRules.ValidateCounted(i, counted, issues))
            {
                ok = false;
            }

            string? note = null;
            if (line.Reason is null)
            {
                issues.Add(new(StockCountPaths.Reason(i), ValidationIssueCodes.Required, "reason is required."));
                ok = false;
            }
            else if (!StockCountReasons.TryParse(line.Reason, out var reason))
            {
                issues.Add(new(StockCountPaths.Reason(i), ValidationIssueCodes.InvalidValue, "reason must be COUNT, DAMAGE, LOSS, ENTRY_ERROR or OTHER."));
                ok = false;
            }
            else if (!StockCountLineRules.ValidateNote(i, reason, line.Note, out note, issues))
            {
                ok = false;
            }
            else if (ok)
            {
                typed.Add(new StockCountLineInput(line.VariantId, location, Quantity.Zero, counted, reason, note));
            }

            if (line.VariantId >= 1 && line.Location is not null && StockLocations.TryParse(line.Location, out var keyLocation))
            {
                duplicateKeys.Add((i, line.VariantId, keyLocation));
            }
        }

        StockCountLineRules.ValidateDuplicates(duplicateKeys, issues);
        return new StockCountLinesValidation(issues, issues.Count == 0 ? typed : []);
    }
}
