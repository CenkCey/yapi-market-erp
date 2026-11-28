namespace YapiMarket.Application.Catalog;

/// <summary>
/// Paging invariants of the catalog read port (ADR-031, contract openapi.yaml 0.3.0).
/// Callers (API) validate raw HTTP input and answer 400 VALIDATION_FAILED; the port only receives already-validated values
/// and guards with ArgumentOutOfRangeException. No clamping anywhere.
/// </summary>
public static class PagingRules
{
    public const int MinPage = 1;
    public const int MaxPage = int.MaxValue;
    public const int DefaultPage = 1;
    public const int MinPageSize = 1;
    public const int MaxPageSize = 100;
    public const int DefaultPageSize = 25;

    public static bool IsValidPage(int page) => page >= MinPage;

    public static bool IsValidPageSize(int pageSize) => pageSize >= MinPageSize && pageSize <= MaxPageSize;

    /// <summary>Throws ArgumentOutOfRangeException when page or pageSize violate the invariants.</summary>
    public static void Validate(int page, int pageSize)
    {
        if (!IsValidPage(page))
        {
            throw new ArgumentOutOfRangeException(nameof(page), page, $"page must be {MinPage}..{MaxPage}.");
        }

        if (!IsValidPageSize(pageSize))
        {
            throw new ArgumentOutOfRangeException(nameof(pageSize), pageSize, $"pageSize must be {MinPageSize}..{MaxPageSize}.");
        }
    }

    /// <summary>
    /// Number of rows to skip: (page - 1) * pageSize computed as int64 so page = 2147483647 cannot overflow (F04).
    /// EF Core Skip takes an int, so implementations must check <see cref="ExceedsInt32Offset"/> first.
    /// </summary>
    public static long GetOffset(int page, int pageSize)
    {
        Validate(page, pageSize);
        return ((long)page - 1) * pageSize;
    }

    /// <summary>
    /// True when the offset does not fit in int32 (EF Core Skip takes int). Such a page is necessarily beyond the last page
    /// (totalCount is an int), so implementations must return empty Items with the real TotalCount without calling Skip.
    /// </summary>
    public static bool ExceedsInt32Offset(int page, int pageSize) => GetOffset(page, pageSize) > int.MaxValue;
}
