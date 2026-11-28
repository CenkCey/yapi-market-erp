namespace YapiMarket.Domain.Catalog;

/// <summary>Minimal invariant checks shared by catalog entities.</summary>
internal static class Guard
{
    public static string RequiredText(string? value, int maxLength, string paramName)
    {
        if (value is null)
        {
            throw new ArgumentNullException(paramName);
        }

        var trimmed = value.Trim();
        if (trimmed.Length == 0)
        {
            throw new ArgumentException("Value must not be empty or whitespace.", paramName);
        }

        if (trimmed.Length > maxLength)
        {
            throw new ArgumentException($"Value must be at most {maxLength} characters.", paramName);
        }

        return trimmed;
    }

    /// <summary>Trimmed text; null or blank becomes null.</summary>
    public static string? OptionalText(string? value, int maxLength, string paramName)
    {
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (trimmed.Length > maxLength) throw new ArgumentException($"Value must be at most {maxLength} characters.", paramName);
        return trimmed;
    }

    public static int PositiveId(int value, string paramName)
    {
        if (value <= 0)
        {
            throw new ArgumentOutOfRangeException(paramName, value, "Id must be positive.");
        }

        return value;
    }
}
