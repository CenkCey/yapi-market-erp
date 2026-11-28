using System.Text;
using System.Text.Json;
using YapiMarket.Api.Auth;

namespace YapiMarket.Api.Stock;

/// <summary>
/// Result of reading a closed single-member body (<c>{"quantity"}</c> or <c>{"reason"}</c>, contract 0.5.9). <see cref="Readable"/> false = malformed JSON, not an object,
/// duplicate member or over the size limit: 400 without <c>errors</c>. Otherwise <see cref="Errors"/> holds the unknown members.
/// </summary>
internal sealed record ReplenishmentBody(bool Readable, string? Value, Dictionary<string, string[]> Errors);

/// <summary>Same as <see cref="ReplenishmentBody"/> for a closed body with several string members (<c>resolveReplenishmentShipment</c>): a missing member is absent from <see cref="Values"/>.</summary>
internal sealed record ReplenishmentMultiBody(bool Readable, Dictionary<string, string?> Values, Dictionary<string, string[]> Errors);

/// <summary>
/// Strict raw reader of the closed bodies of <c>changeReplenishmentQuantity</c> and <c>cancelReplenishmentRequest</c>: at most 262144 bytes, duplicate members rejected,
/// unknown members reported under their sanitised name. A JSON string is returned as is, JSON null as null (= missing), any other JSON type as "" (never valid), so the
/// handler reports it under the contract key. Content-Type (415) is checked by the caller before this runs.
/// </summary>
internal static class ReplenishmentBodyReader
{
    public static async Task<ReplenishmentBody> ReadAsync(HttpRequest request, string member)
    {
        var multi = await ReadMembersAsync(request, member);
        return new ReplenishmentBody(multi.Readable, multi.Values.GetValueOrDefault(member), multi.Errors);
    }

    public static async Task<ReplenishmentMultiBody> ReadMembersAsync(HttpRequest request, params string[] members)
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
            var values = new Dictionary<string, string?>(StringComparer.Ordinal);
            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!members.Contains(property.Name))
                {
                    errors[AuthRequestBody.SafeName(property.Name)] = ["Unknown member."];
                }
                else
                {
                    values[property.Name] = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => property.Value.GetString(),
                        JsonValueKind.Null => null,
                        _ => string.Empty,
                    };
                }
            }

            return new ReplenishmentMultiBody(true, values, errors);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return Unreadable();
        }
    }

    private static ReplenishmentMultiBody Unreadable() => new(false, new Dictionary<string, string?>(StringComparer.Ordinal), new Dictionary<string, string[]>(StringComparer.Ordinal));
}
