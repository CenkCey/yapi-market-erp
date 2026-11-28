using System.Globalization;
using System.Text;
using System.Text.Json;
using YapiMarket.Api.Auth;
using YapiMarket.Application.Stock;

namespace YapiMarket.Api.Stock;

/// <summary>
/// Result of reading the body of <c>createStockCount</c> (<see cref="Lines"/>). <see cref="Readable"/> false = malformed JSON, not an object, duplicate member or over
/// the size limit: 400 without <c>errors</c>. Otherwise <see cref="Errors"/> holds the structural problems (unknown members).
/// </summary>
internal sealed record StockCountBody(bool Readable, IReadOnlyList<StockCountLineRequest>? Lines, Dictionary<string, string[]> Errors);

/// <summary>
/// Strict raw reader of the closed body <c>{"lines":[{"variantId","location","countedQuantity","reason","note"}]}</c> (contract 0.5.7): at most 262144 bytes, duplicate
/// members rejected, unknown members reported under their sanitised name. Values of the wrong JSON type become an invalid raw value (0 or an empty string), so the
/// validator reports them under the contract key. Content-Type (415) is checked by the caller before this runs.
/// </summary>
internal static class StockCountBodyReader
{
    public static async Task<StockCountBody> ReadAsync(HttpRequest request)
    {
        var bytes = await OpeningBalanceBodyReader.ReadLimitedAsync(request);
        if (bytes is null)
        {
            return Unreadable();
        }

        try
        {
            using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = 8,
                CommentHandling = JsonCommentHandling.Disallow,
                AllowTrailingCommas = false,
            });
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return Unreadable();
            }

            var errors = new Dictionary<string, string[]>(StringComparer.Ordinal);
            List<StockCountLineRequest>? lines = null;
            foreach (var member in doc.RootElement.EnumerateObject())
            {
                if (member.Name != "lines")
                {
                    errors[AuthRequestBody.SafeName(member.Name)] = ["Unknown member."];
                }
                else if (member.Value.ValueKind == JsonValueKind.Array)
                {
                    lines = ReadLines(member.Value, errors);
                }
                else if (member.Value.ValueKind != JsonValueKind.Null)
                {
                    errors["lines"] = ["lines must be an array."];
                }
            }

            return new StockCountBody(true, lines, errors);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return Unreadable();
        }
    }

    private static StockCountBody Unreadable() => new(false, null, new Dictionary<string, string[]>(StringComparer.Ordinal));

    private static List<StockCountLineRequest> ReadLines(JsonElement array, Dictionary<string, string[]> errors)
    {
        var lines = new List<StockCountLineRequest>(array.GetArrayLength());
        var index = 0;
        foreach (var element in array.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                lines.Add(null!); // the validator reports "A line must be an object." on lines[i]
                index++;
                continue;
            }

            var variantId = 0;
            string? location = null, counted = null, reason = null, note = null;
            foreach (var member in element.EnumerateObject())
            {
                switch (member.Name)
                {
                    case "variantId":
                        variantId = member.Value.ValueKind == JsonValueKind.Number && member.Value.TryGetInt32(out var id) ? id : 0;
                        break;
                    case "location":
                        location = Text(member.Value);
                        break;
                    case "countedQuantity":
                        counted = Text(member.Value);
                        break;
                    case "reason":
                        reason = Text(member.Value);
                        break;
                    case "note":
                        note = Text(member.Value);
                        if (member.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                        {
                            errors[StockCountPathsFor(index, "note")] = ["note must be a string."];
                        }

                        break;
                    default:
                        errors[string.Create(CultureInfo.InvariantCulture, $"lines[{index}].{AuthRequestBody.SafeName(member.Name)}")] = ["Unknown member."];
                        break;
                }
            }

            lines.Add(new StockCountLineRequest(variantId, location, counted, reason, note));
            index++;
        }

        return lines;
    }

    private static string StockCountPathsFor(int index, string field) => string.Create(CultureInfo.InvariantCulture, $"lines[{index}].{field}");

    /// <summary>JSON string as is, JSON null as null (= missing), any other JSON type as "" (never a valid value).</summary>
    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null => null,
        _ => string.Empty,
    };
}
