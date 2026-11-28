using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// Write-side store of sales (ADR-048 D4). <see cref="GetForUpdateAsync"/> is the first step of cancel: it takes <c>UPDLOCK, ROWLOCK</c> on the sale row and only
/// THEN reads the sale and its lines, so the ETag the caller compares is the one of the locked, current row. Global lock order (ADR-042 C1): sale row,
/// application lock (idempotency), WAREHOUSE balance rows ascending (<see cref="StockLedger"/>), other balance rows.
/// </summary>
public sealed class SaleRepository : ISaleRepository
{
    private readonly YapiMarketDbContext _db;

    public SaleRepository(YapiMarketDbContext db) => _db = db;

    public async Task<EntityTag> AddAsync(Sale sale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sale);
        _db.Set<Sale>().Add(sale);
        await _db.SaveChangesAsync(cancellationToken);
        return EntityTag.FromRowVersion(sale.RowVersion);
    }

    public Task<bool> ExistsAsync(long saleId, CancellationToken cancellationToken = default) =>
        _db.Set<Sale>().AsNoTracking().AnyAsync(s => s.Id == saleId, cancellationToken);

    public async Task<VersionedSale?> GetForUpdateAsync(long saleId, CancellationToken cancellationToken = default)
    {
        if (_db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("GetForUpdateAsync requires an active transaction owned by the caller (the update lock lives until it ends).");
        }

        // 1. Lock the row (UPDLOCK reads the current row under RCSI).
        var locked = await _db.Database
            .SqlQuery<long>($"SELECT [SaleId] AS [Value] FROM [dbo].[Sales] WITH (UPDLOCK, ROWLOCK) WHERE [SaleId] = {saleId}")
            .ToListAsync(cancellationToken);
        if (locked.Count == 0)
        {
            return null;
        }

        // 2. A stale tracked copy must not be returned instead of the locked, current state.
        var tracked = _db.ChangeTracker.Entries<Sale>().FirstOrDefault(e => e.Entity.Id == saleId);
        if (tracked is not null)
        {
            foreach (var line in tracked.Entity.Lines)
            {
                _db.Entry(line).State = EntityState.Detached;
            }

            tracked.State = EntityState.Detached;
        }

        // 3. Load after the lock: nobody else can change the row until our transaction ends (every writer locks it first).
        var sale = await _db.Set<Sale>().AsTracking()
            .Include(s => s.Lines.OrderBy(l => l.Id))
            .SingleOrDefaultAsync(s => s.Id == saleId, cancellationToken);
        return sale is null ? null : new VersionedSale(sale, EntityTag.FromRowVersion(sale.RowVersion));
    }

    public async Task<EntityTag> SaveAsync(Sale sale, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sale);
        if (_db.Entry(sale).State == EntityState.Detached)
        {
            throw new InvalidOperationException("The sale must be loaded with GetForUpdateAsync (or added) by this repository's context before it is saved.");
        }

        await _db.SaveChangesAsync(cancellationToken);
        return EntityTag.FromRowVersion(sale.RowVersion);
    }

    public async Task<IReadOnlyDictionary<long, long>> GetSaleMovementIdsAsync(long saleId, CancellationToken cancellationToken = default)
    {
        // Read under the sale row lock the caller holds. A SALE movement per line exists exactly once (written by the same transaction as the sale).
        var rows = await _db.StockMovements.AsNoTracking()
            .Where(m => m.Type == MovementType.Sale && m.Reference.Type == MovementReferenceType.Sale && m.Reference.Id == saleId && m.Reference.LineId != null)
            .Select(m => new { LineId = m.Reference.LineId!.Value, MovementId = m.Id })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.LineId, r => r.MovementId);
    }
}

/// <summary>Variant facts for a sale under the lock (ADR-048 D4). Reuses the lock of <see cref="VariantQuantityRules"/> (WAREHOUSE rows, then variant rows, ascending).</summary>
public sealed class SaleVariantReader : ISaleVariantReader
{
    private readonly YapiMarketDbContext _db;
    private readonly IVariantQuantityRules _rules;

    public SaleVariantReader(YapiMarketDbContext db, IVariantQuantityRules rules)
    {
        _db = db;
        _rules = rules;
    }

    public async Task<IReadOnlyDictionary<int, SaleVariantInfo>> LockAndGetAsync(
        IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(variantIds);

        // Locks WAREHOUSE rows then variant rows (ascending) and returns the committed unit rule read after the locks.
        var fractions = await _rules.LockAndGetAllowsFractionalAsync(variantIds, cancellationToken);
        var ids = fractions.Keys.ToArray();
        // Same transaction, statement snapshot taken after the locks were granted: price and active flag cannot change before we commit.
        var rows = await _db.ProductVariants.AsNoTracking()
            .Where(v => ids.Contains(v.Id))
            .Select(v => new { v.Id, v.IsActive, v.SalesPrice })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.Id, r => new SaleVariantInfo(r.IsActive, fractions[r.Id], r.SalesPrice));
    }
}
