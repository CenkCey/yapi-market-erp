using YapiMarket.Application.Stock;

namespace YapiMarket.Api.Stock;

/// <summary>
/// Parsing of the request parts of the guarded stock writes into the contract's 400 shape. Every method records errors under the contract
/// key (<c>openingBalanceId</c>, <c>Idempotency-Key</c>, <c>If-Match</c>) so one 400 can name all problems. A MISSING If-Match is not an error
/// here (428, decided after the 404 check): it parses to null.
/// </summary>
internal static class StockHeaders
{
    public const string IdempotencyKeyName = "Idempotency-Key";
    public const string IfMatchName = "If-Match";
    public const string PathIdName = "openingBalanceId";
    public const string SaleIdName = "saleId";
    public const string StockCountIdName = "stockCountId";
    public const string ReplenishmentRequestIdName = "replenishmentRequestId";
    public const string ReplenishmentShipmentIdName = "replenishmentShipmentId";

    public static long? PathId(string? raw, IDictionary<string, string[]> errors, string name = PathIdName)
    {
        if (DocumentIdRules.TryParse(raw, out var id))
        {
            return id;
        }

        errors[name] = [name + " must be a positive integer (ASCII digits only, 1 to 9007199254740991)."];
        return null;
    }

    /// <summary>Missing, empty, repeated or malformed (1..128 visible ASCII, no space) is 400 with key <c>Idempotency-Key</c>, never 428.</summary>
    public static string? IdempotencyKey(IHeaderDictionary headers, IDictionary<string, string[]> errors)
    {
        var values = headers[IdempotencyKeyName];
        if (values.Count == 1 && IdempotencyKeyRules.IsValid(values[0]))
        {
            return values[0];
        }

        errors[IdempotencyKeyName] = values.Count > 1
            ? ["The Idempotency-Key header must be sent exactly once."]
            : ["The Idempotency-Key header is required (1 to 128 visible ASCII characters)."];
        return null;
    }

    /// <summary>null = header absent (428 later). Repeated, weak, list, <c>*</c>, unquoted or otherwise malformed is 400 with key <c>If-Match</c>.</summary>
    public static EntityTag? IfMatch(IHeaderDictionary headers, IDictionary<string, string[]> errors)
    {
        if (!headers.TryGetValue(IfMatchName, out var values))
        {
            return null;
        }

        var parsed = values.Count == 1 ? EntityTag.ParseIfMatch(values[0]) : default;
        if (values.Count == 1 && parsed.State == IfMatchState.Valid)
        {
            return parsed.Tag;
        }

        errors[IfMatchName] = ["The If-Match header must contain exactly one strong entity tag in double quotes, unchanged from the ETag header."];
        return null;
    }
}
