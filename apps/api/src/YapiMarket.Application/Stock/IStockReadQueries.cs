using YapiMarket.Application.Catalog;

namespace YapiMarket.Application.Stock;

/// <summary>
/// Read port of the stock slice (permission <c>Stock.Read</c>). Implemented in Infrastructure with AsNoTracking projections under
/// READ_COMMITTED_SNAPSHOT, no locks: a row is consistent within itself, different rows may reflect slightly different instants (ADR-011).
/// Offset paging follows <see cref="PagingRules"/> (int64 offset; empty Items with the real TotalCount when the offset exceeds int32).
/// </summary>
public interface IStockReadQueries
{
    /// <summary>One row per variant (also without stock, inactive included unless filtered), sort then VariantId ascending.</summary>
    Task<PagedResult<StockBalanceItem>> GetBalancesAsync(StockBalanceQuery query, CancellationToken cancellationToken = default);

    /// <summary>
    /// Newest first (MovementId descending), keyset: only ids below <see cref="StockMovementQuery.BeforeMovementId"/>. Fetch PageSize + 1
    /// rows to set <see cref="StockMovementPage.HasMore"/>; return at most PageSize items.
    /// </summary>
    Task<StockMovementPage> GetMovementsAsync(StockMovementQuery query, CancellationToken cancellationToken = default);

    /// <summary>Stock of one variant; null when the variant does not exist. Used by <c>GET /variants/{variantId}</c> (ADR-040 D8).</summary>
    Task<VariantStock?> GetVariantStockAsync(int variantId, CancellationToken cancellationToken = default);

    /// <summary>Document with all lines and its current ETag; null when unknown (404 NOT_FOUND).</summary>
    Task<OpeningBalanceDetail?> GetOpeningBalanceAsync(long openingBalanceId, CancellationToken cancellationToken = default);

    Task<PagedResult<OpeningBalanceListItem>> ListOpeningBalancesAsync(OpeningBalanceListQuery query, CancellationToken cancellationToken = default);
}
