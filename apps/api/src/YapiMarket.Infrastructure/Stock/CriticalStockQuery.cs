using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// ADR-051: the ONE definition of "critical" for the dashboard counts AND the <c>belowMinimum</c> balance filter, so the card number and the list it links to cannot disagree.
/// Shelf: active variant, shelf minimum set, shelf on hand (no balance row reads 0) &lt;= minimum. Warehouse: active variant, warehouse minimum set, projected
/// (<see cref="ProcurementNeedSql.WarehouseNeed"/> + <see cref="ProcurementRules.Projected"/>, so incoming stock lifts a variant out) &lt;= minimum.
/// shortcut: returns the id list (the id set of one store is small); switch to a composed IQueryable if the catalogue reaches tens of thousands of critical variants.
/// </summary>
internal static class CriticalStockQuery
{
    private static readonly string ShelfSql =
        "SELECT v.[VariantId] AS [Value] FROM [dbo].[ProductVariants] AS v LEFT JOIN [dbo].[StockBalances] AS b ON b.[VariantId] = v.[VariantId] AND b.[LocationId] = " + StockLocationIds.ShelfArea +
        " WHERE v.[IsActive] = 1 AND v.[ShelfMinimum] IS NOT NULL AND COALESCE(b.[OnHand], 0) <= v.[ShelfMinimum]";

    public static async Task<IReadOnlyList<int>> CriticalVariantIdsAsync(YapiMarketDbContext db, BelowMinimumKind kind, CancellationToken cancellationToken)
    {
        if (kind == BelowMinimumKind.Shelf)
        {
            return await db.Database.SqlQueryRaw<int>(ShelfSql).ToListAsync(cancellationToken);
        }

        var needs = await (
            from n in db.Database.SqlQueryRaw<WarehouseNeedRow>(ProcurementNeedSql.WarehouseNeed)
            join v in db.ProductVariants.AsNoTracking() on n.VariantId equals v.Id
            where v.IsActive && v.WarehouseMinimum != null
            select new { n.VariantId, n.OnHand, n.Reserved, n.Committed, n.Incoming, Minimum = v.WarehouseMinimum!.Value })
            .ToListAsync(cancellationToken);
        return needs
            .Where(n => ProcurementRules.Projected(Quantity.From(n.OnHand), Quantity.From(n.Reserved), Quantity.From(n.Committed), Quantity.From(n.Incoming)) <= n.Minimum)
            .Select(n => n.VariantId)
            .ToList();
    }
}
