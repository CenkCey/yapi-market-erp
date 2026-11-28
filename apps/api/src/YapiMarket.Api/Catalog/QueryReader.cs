using System.Globalization;

namespace YapiMarket.Api.Catalog;

/// <summary>
/// Manual, explicit parsing of contract parameters (no framework binding, so a bad value can never turn into a binder 400/404
/// with a different shape). Collects errors keyed by the exact contract parameter name.
/// Query integers: standard parsing (leading zeros, surrounding whitespace and a leading '+' tolerated).
/// Booleans: case-insensitive true/false only. Unknown query parameters are ignored.
/// </summary>
public sealed class QueryReader(IQueryCollection query)
{
    private readonly Dictionary<string, List<string>> _errors = new(StringComparer.Ordinal);

    public bool IsValid => _errors.Count == 0;

    public IDictionary<string, string[]> Errors =>
        _errors.ToDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.Ordinal);

    private void Fail(string name, string message)
    {
        if (!_errors.TryGetValue(name, out var list))
        {
            _errors[name] = list = [];
        }

        list.Add(message);
    }

    private bool TryGetSingle(string name, out string? value)
    {
        value = null;
        if (!query.TryGetValue(name, out var values) || values.Count == 0)
        {
            return false;
        }

        if (values.Count > 1)
        {
            Fail(name, $"{name} must be specified at most once.");
            return false;
        }

        value = values[0] ?? string.Empty;
        return true;
    }

    private int? ReadInt(string name, int min, int max, string rangeMessage)
    {
        if (!TryGetSingle(name, out var raw))
        {
            return null;
        }

        const NumberStyles styles = NumberStyles.AllowLeadingWhite | NumberStyles.AllowTrailingWhite | NumberStyles.AllowLeadingSign;
        if (!int.TryParse(raw, styles, CultureInfo.InvariantCulture, out var parsed))
        {
            Fail(name, $"'{raw}' is not a valid integer.");
            return null;
        }

        if (parsed < min || parsed > max)
        {
            Fail(name, rangeMessage);
            return null;
        }

        return parsed;
    }

    public int Page() =>
        ReadInt("page", 1, int.MaxValue, "page must be between 1 and 2147483647.") ?? Application.Catalog.PagingRules.DefaultPage;

    public int PageSize() =>
        ReadInt("pageSize", 1, 100, "pageSize must be between 1 and 100.") ?? Application.Catalog.PagingRules.DefaultPageSize;

    /// <summary>Optional integer within [min, max] (null when absent).</summary>
    public int? OptionalInt(string name, int min, int max) =>
        ReadInt(name, min, max, $"{name} must be between {min} and {max}.");

    public int? OptionalId(string name) =>
        ReadInt(name, 1, int.MaxValue, $"{name} must be between 1 and 2147483647.");

    /// <summary>Raw value of a parameter given at most once (null when absent; a repeated parameter records an error). An empty value is returned as "".</summary>
    public string? OptionalText(string name) => TryGetSingle(name, out var raw) ? raw : null;

    /// <summary>Records an error for a value the caller parsed itself (enum filters, cursor).</summary>
    public void Error(string name, string message) => Fail(name, message);

    public bool? OptionalBool(string name)
    {
        if (!TryGetSingle(name, out var raw))
        {
            return null;
        }

        if (string.Equals(raw, "true", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(raw, "false", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        Fail(name, $"'{raw}' is not a valid boolean (true or false).");
        return null;
    }

    /// <summary>Whitelisted sort: "field" ascending or "-field" descending; exact camelCase names. Returns the default when omitted.</summary>
    public T Sort<T>(IReadOnlyDictionary<string, T> whitelist, T defaultValue)
    {
        if (!TryGetSingle("sort", out var raw))
        {
            return defaultValue;
        }

        if (raw is not null && whitelist.TryGetValue(raw, out var value))
        {
            return value;
        }

        Fail("sort", $"'{raw}' is not a sortable field. Allowed: {string.Join(", ", whitelist.Keys)}.");
        return defaultValue;
    }

    /// <summary>
    /// Path variantId: ASCII digits only (leading zeros accepted), no sign/whitespace/decimal point/exponent, value 1..2147483647.
    /// </summary>
    public static bool TryParseVariantId(string? raw, out int variantId)
    {
        variantId = 0;
        if (string.IsNullOrEmpty(raw))
        {
            return false;
        }

        foreach (var c in raw)
        {
            if (c < '0' || c > '9')
            {
                return false;
            }
        }

        // Digits only here, so TryParse fails only on overflow. Leading zeros of any length are accepted.
        return int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out variantId) && variantId >= 1;
    }
}
