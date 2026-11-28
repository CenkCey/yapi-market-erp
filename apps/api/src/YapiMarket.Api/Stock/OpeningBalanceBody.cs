using System.Globalization;
using System.Text;
using System.Text.Json;
using YapiMarket.Api.Auth;
using YapiMarket.Application.Stock;

namespace YapiMarket.Api.Stock;

/// <summary>
/// Result of reading the body of <c>createOpeningBalance</c> / <c>replaceOpeningBalanceLines</c>. <see cref="Readable"/> false = malformed JSON,
/// not an object, duplicate member or over the size limit: 400 without <c>errors</c>. Otherwise <see cref="Errors"/> holds the structural problems
/// (unknown members) and <see cref="Lines"/> the raw lines for <see cref="OpeningLinesValidator"/> (null = member missing or JSON null).
/// </summary>
internal sealed record OpeningBalanceBody(bool Readable, IReadOnlyList<OpeningLineRequest>? Lines, Dictionary<string, string[]> Errors);

/// <summary>
/// Strict raw reader of the closed bodies <c>{"lines":[{"variantId","location","quantity"}]}</c> (contract 0.5.0): at most 262144 bytes, duplicate
/// members rejected, unknown members reported under their sanitised name (<c>lines[i].name</c> inside a line). Values that have the wrong JSON type
/// are mapped to an invalid raw value (0 or an empty string), so <see cref="OpeningLinesValidator"/> reports them under the contract key.
/// Content-Type (415) is checked by the caller before this runs.
/// </summary>
internal static class OpeningBalanceBodyReader
{
    public const int MaxBodyBytes = 262_144;

    public static async Task<OpeningBalanceBody> ReadAsync(HttpRequest request)
    {
        var bytes = await ReadLimitedAsync(request);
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
            List<OpeningLineRequest>? lines = null;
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

            return new OpeningBalanceBody(true, lines, errors);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or DecoderFallbackException)
        {
            return Unreadable();
        }
    }

    private static OpeningBalanceBody Unreadable() => new(false, null, new Dictionary<string, string[]>(StringComparer.Ordinal));

    private static List<OpeningLineRequest> ReadLines(JsonElement array, Dictionary<string, string[]> errors)
    {
        var lines = new List<OpeningLineRequest>(array.GetArrayLength());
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
            string? location = null;
            string? quantity = null;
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
                    case "quantity":
                        quantity = Text(member.Value);
                        break;
                    default:
                        errors[string.Create(CultureInfo.InvariantCulture, $"lines[{index}].{AuthRequestBody.SafeName(member.Name)}")] = ["Unknown member."];
                        break;
                }
            }

            lines.Add(new OpeningLineRequest(variantId, location, quantity));
            index++;
        }

        return lines;
    }

    /// <summary>JSON string as is, JSON null as null (= missing), any other JSON type as "" (never a valid code or quantity).</summary>
    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Null => null,
        _ => string.Empty,
    };

    internal static async Task<byte[]?> ReadLimitedAsync(HttpRequest request, int maxBodyBytes = MaxBodyBytes)
    {
        if (request.ContentLength > maxBodyBytes)
        {
            return null; // refused without reading (400, there is no 413)
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, request.HttpContext.RequestAborted)) > 0)
        {
            if (buffer.Length + read > maxBodyBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}
