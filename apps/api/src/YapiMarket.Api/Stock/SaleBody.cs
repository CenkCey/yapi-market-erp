using System.Globalization;
using System.Text;
using System.Text.Json;
using YapiMarket.Api.Auth;
using YapiMarket.Application.Stock;

namespace YapiMarket.Api.Stock;

/// <summary>
/// Result of reading the body of <c>createSale</c> (<see cref="Lines"/>) or <c>cancelSale</c> (<see cref="Reason"/>). <see cref="Readable"/> false = malformed JSON,
/// not an object, duplicate member or over the size limit: 400 without <c>errors</c>. Otherwise <see cref="Errors"/> holds the structural problems (unknown members).
/// </summary>
internal sealed record SaleBody(bool Readable, IReadOnlyList<SaleLineRequest>? Lines, string? Reason, Dictionary<string, string[]> Errors);

/// <summary>
/// Strict raw reader of the closed bodies <c>{"lines":[{"variantId","quantity"}]}</c> and <c>{"reason"}</c> (contract 0.5.6): at most 262144 bytes, duplicate members
/// rejected, unknown members reported under their sanitised name. Values of the wrong JSON type become an invalid raw value (0 or an empty string), so the
/// validators report them under the contract key. Content-Type (415) is checked by the caller before this runs.
/// </summary>
internal static class SaleBodyReader
{
    public static Task<SaleBody> ReadCreateAsync(HttpRequest request) => ReadAsync(request, create: true);

    public static Task<SaleBody> ReadCancelAsync(HttpRequest request) => ReadAsync(request, create: false);

    private static async Task<SaleBody> ReadAsync(HttpRequest request, bool create)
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
            List<SaleLineRequest>? lines = null;
            string? reason = null;
            var known = create ? "lines" : "reason";
            foreach (var member in doc.RootElement.EnumerateObject())
            {
                if (member.Name != known)
                {
                    errors[AuthRequestBody.SafeName(member.Name)] = ["Unknown member."];
                }
                else if (!create)
                {
                    reason = Text(member.Value);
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

            return new SaleBody(true, lines, reason, errors);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return Unreadable();
        }
    }

    private static SaleBody Unreadable() => new(false, null, null, new Dictionary<string, string[]>(StringComparer.Ordinal));

    private static List<SaleLineRequest> ReadLines(JsonElement array, Dictionary<string, string[]> errors)
    {
        var lines = new List<SaleLineRequest>(array.GetArrayLength());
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
            string? quantity = null;
            foreach (var member in element.EnumerateObject())
            {
                switch (member.Name)
                {
                    case "variantId":
                        variantId = member.Value.ValueKind == JsonValueKind.Number && member.Value.TryGetInt32(out var id) ? id : 0;
                        break;
                    case "quantity":
                        quantity = Text(member.Value);
                        break;
                    default:
                        errors[string.Create(CultureInfo.InvariantCulture, $"lines[{index}].{AuthRequestBody.SafeName(member.Name)}")] = ["Unknown member."];
                        break;
                }
            }

            lines.Add(new SaleLineRequest(variantId, quantity));
            index++;
        }

        return lines;
    }

    /// <summary>JSON string as is, JSON null as null (= missing), any other JSON type as "" (never a valid quantity or reason).</summary>
    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null => null,
        _ => string.Empty,
    };
}
