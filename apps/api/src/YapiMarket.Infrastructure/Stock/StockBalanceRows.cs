using Microsoft.EntityFrameworkCore;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// Creates the zero balance rows (SHELF_AREA, WAREHOUSE, TRANSIT) that every variant must have (ADR-039 D4). Every code path that
/// creates a <c>ProductVariant</c> (demo seeder, future catalog write slice) calls this in the same unit of work; the ledger refuses
/// to post for a variant without its WAREHOUSE row. Idempotent: existing rows are left untouched. The caller saves.
/// </summary>
public static class StockBalanceRows
{
    /// <summary>Adds the missing rows to the context (no SaveChanges). Returns the number of rows added.</summary>
    public static async Task<int> EnsureAsync(YapiMarketDbContext db, IReadOnlyCollection<int> variantIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(variantIds);
        var added = 0;
        foreach (var chunk in variantIds.Distinct().Chunk(500))
        {
            var existing = (await db.StockBalances.AsNoTracking()
                    .Where(b => chunk.Contains(b.VariantId))
                    .Select(b => new { b.VariantId, b.Location })
                    .ToListAsync(ct))
                .Select(b => (b.VariantId, b.Location))
                .ToHashSet();
            foreach (var variantId in chunk)
            {
                foreach (var location in StockLocationIds.BalanceLocations)
                {
                    if (!existing.Contains((variantId, location)))
                    {
                        db.StockBalances.Add(StockBalance.Open(variantId, location));
                        added++;
                    }
                }
            }
        }

        return added;
    }
}
