namespace YapiMarket.Application;

/// <summary>Result of reading an <c>If-Match</c> header (ADR-040 D7).</summary>
public enum IfMatchState
{
    /// <summary>Header absent: 428 PRECONDITION_REQUIRED (evaluated after the 404 check).</summary>
    Missing = 0,

    /// <summary>Header present but not exactly one strong quoted tag (weak, list, <c>*</c>, unquoted, empty, bad characters): 400 VALIDATION_FAILED, error key <c>If-Match</c>.</summary>
    Malformed = 1,

    Valid = 2,
}

public readonly record struct IfMatchParseResult(IfMatchState State, EntityTag Tag);

/// <summary>
/// Strong entity tag (RFC 9110) of a document, derived from its rowversion (ADR-011). On the wire it is quoted
/// (<c>"AAAAAAAAB9E="</c>); <see cref="Value"/> is the opaque text without quotes: 1..128 characters from <c>[!#-~]</c> (printable ASCII
/// without space and without the double quote), the contract's pattern <c>^"[!#-~]{1,128}"$</c>. Comparison is strong, ordinal, case-sensitive.
/// </summary>
public readonly record struct EntityTag
{
    public const int MaxValueLength = 128;

    private EntityTag(string value) => Value = value;

    /// <summary>Opaque tag text without quotes; null only for <c>default(EntityTag)</c>.</summary>
    public string Value { get; }

    /// <summary>The header form, with quotes.</summary>
    public string ToHeaderValue() => string.Concat("\"", Value ?? throw new InvalidOperationException("Default entity tag."), "\"");

    public override string ToString() => ToHeaderValue();

    /// <summary>Base64 of the rowversion bytes (for example 8 bytes give <c>AAAAAAAAB9E=</c>). An empty rowversion (unpersisted) is rejected.</summary>
    public static EntityTag FromRowVersion(ReadOnlySpan<byte> rowVersion)
    {
        if (rowVersion.IsEmpty)
        {
            throw new ArgumentException("A persisted rowversion is required to build an entity tag.", nameof(rowVersion));
        }

        var value = Convert.ToBase64String(rowVersion);
        return IsValidValue(value) ? new EntityTag(value) : throw new ArgumentException("Rowversion is too long for an entity tag.", nameof(rowVersion));
    }

    /// <summary>Parses the quoted header form. Exactly one strong tag; surrounding whitespace is rejected (the host trims header values).</summary>
    public static bool TryParse(string? headerValue, out EntityTag tag)
    {
        tag = default;
        if (headerValue is null || headerValue.Length < 3 || headerValue[0] != '"' || headerValue[^1] != '"')
        {
            return false;
        }

        var inner = headerValue.Substring(1, headerValue.Length - 2);
        if (!IsValidValue(inner))
        {
            return false;
        }

        tag = new EntityTag(inner);
        return true;
    }

    /// <summary>null = header absent (Missing); anything else is parsed with <see cref="TryParse"/>.</summary>
    public static IfMatchParseResult ParseIfMatch(string? headerValue)
    {
        if (headerValue is null)
        {
            return new IfMatchParseResult(IfMatchState.Missing, default);
        }

        return TryParse(headerValue, out var tag)
            ? new IfMatchParseResult(IfMatchState.Valid, tag)
            : new IfMatchParseResult(IfMatchState.Malformed, default);
    }

    /// <summary>Strong comparison with the current tag of a document.</summary>
    public bool Matches(EntityTag current) => Value is not null && string.Equals(Value, current.Value, StringComparison.Ordinal);

    private static bool IsValidValue(string value)
    {
        if (value.Length is < 1 or > MaxValueLength)
        {
            return false;
        }

        foreach (var c in value)
        {
            if (c is < '!' or > '~' or '"')
            {
                return false;
            }
        }

        return true;
    }
}
