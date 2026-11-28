using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Persistence.Configurations;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// Write-side store of stock counts (ADR-048 D4). <see cref="GetForUpdateAsync"/> is the first step of approve, reject and cancel: it takes <c>UPDLOCK, ROWLOCK</c> on the count
/// row and only THEN reads the count and its lines, so the ETag the caller compares is the one of the locked, current row (the pattern of <see cref="SaleRepository"/>).
/// The EF mapping of StockCount/StockCountLine (tables StockCounts, StockCountLines, filtered unique index on open variant x location lines) is added by the persistence layer;
/// until then these ports cannot run against a database.
/// </summary>
public sealed class StockCountRepository : IStockCountRepository
{
    private readonly YapiMarketDbContext _db;

    public StockCountRepository(YapiMarketDbContext db) => _db = db;

    public async Task<EntityTag> AddAsync(StockCount count, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(count);
        _db.Set<StockCount>().Add(count);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.SqlClient.SqlException { Number: 2601 or 2627 } sql
            && sql.Message.Contains(StockCountConfiguration.OpenLineIndex, StringComparison.Ordinal))
        {
            _db.ChangeTracker.Clear();
            throw new OpenCountLineConflictException(ex);
        }

        return EntityTag.FromRowVersion(count.RowVersion);
    }

    public Task<bool> ExistsAsync(long stockCountId, CancellationToken cancellationToken = default) =>
        _db.Set<StockCount>().AsNoTracking().AnyAsync(c => c.Id == stockCountId, cancellationToken);

    public async Task<VersionedStockCount?> GetForUpdateAsync(long stockCountId, CancellationToken cancellationToken = default)
    {
        if (_db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("GetForUpdateAsync requires an active transaction owned by the caller (the update lock lives until it ends).");
        }

        // 1. Lock the row (UPDLOCK reads the current row under RCSI).
        var locked = await _db.Database
            .SqlQuery<long>($"SELECT [StockCountId] AS [Value] FROM [dbo].[StockCounts] WITH (UPDLOCK, ROWLOCK) WHERE [StockCountId] = {stockCountId}")
            .ToListAsync(cancellationToken);
        if (locked.Count == 0)
        {
            return null;
        }

        // 2. A stale tracked copy must not be returned instead of the locked, current state.
        var tracked = _db.ChangeTracker.Entries<StockCount>().FirstOrDefault(e => e.Entity.Id == stockCountId);
        if (tracked is not null)
        {
            foreach (var line in tracked.Entity.Lines)
            {
                _db.Entry(line).State = EntityState.Detached;
            }

            tracked.State = EntityState.Detached;
        }

        // 3. Load after the lock: nobody else can change the row until our transaction ends (every writer locks it first).
        var count = await _db.Set<StockCount>().AsTracking()
            .Include(c => c.Lines.OrderBy(l => l.Id))
            .SingleOrDefaultAsync(c => c.Id == stockCountId, cancellationToken);
        return count is null ? null : new VersionedStockCount(count, EntityTag.FromRowVersion(count.RowVersion));
    }

    public async Task<EntityTag> SaveAsync(StockCount count, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(count);
        if (_db.Entry(count).State == EntityState.Detached)
        {
            throw new InvalidOperationException("The stock count must be loaded with GetForUpdateAsync (or added) by this repository's context before it is saved.");
        }

        await _db.SaveChangesAsync(cancellationToken);
        return EntityTag.FromRowVersion(count.RowVersion);
    }

    public async Task<(int VariantId, StockLocationCode Location)?> FindOpenLineAsync(
        IReadOnlyList<(int VariantId, StockLocationCode Location)> keys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(keys);
        var variantIds = keys.Select(k => k.VariantId).Distinct().ToArray();
        // Read under the WAREHOUSE and variant locks the caller holds (writers of open lines hold the same locks, ADR-048 D4); the filtered unique index is the backstop.
        var open = await _db.Set<StockCountLine>().AsNoTracking()
            .Where(l => l.IsOpen && variantIds.Contains(l.VariantId))
            .Select(l => new { l.VariantId, l.Location })
            .ToListAsync(cancellationToken);
        var taken = open.Select(o => (o.VariantId, o.Location)).ToHashSet();
        foreach (var key in keys)
        {
            if (taken.Contains(key))
            {
                return key;
            }
        }

        return null;
    }
}

/// <summary>Variant facts for a count under the lock (ADR-048 D4). Reuses the lock of <see cref="VariantQuantityRules"/> (WAREHOUSE rows, then variant rows, ascending).</summary>
public sealed class StockCountVariantReader : IStockCountVariantReader
{
    private readonly YapiMarketDbContext _db;
    private readonly IVariantQuantityRules _rules;

    public StockCountVariantReader(YapiMarketDbContext db, IVariantQuantityRules rules)
    {
        _db = db;
        _rules = rules;
    }

    public async Task<IReadOnlyDictionary<int, StockCountVariantInfo>> LockAndGetAsync(
        IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(variantIds);

        // Locks WAREHOUSE rows then variant rows (ascending) and returns the committed unit rule read after the locks.
        var fractions = await _rules.LockAndGetAllowsFractionalAsync(variantIds, cancellationToken);
        var ids = fractions.Keys.ToArray();
        // Statement snapshots taken after the locks were granted: every balance writer holds the WAREHOUSE lock of its variant first, so these OnHand values are current.
        var active = await _db.ProductVariants.AsNoTracking()
            .Where(v => ids.Contains(v.Id))
            .Select(v => new { v.Id, v.IsActive })
            .ToListAsync(cancellationToken);
        var balances = await _db.StockBalances.AsNoTracking()
            .Where(b => ids.Contains(b.VariantId) && (b.Location == StockLocationCode.ShelfArea || b.Location == StockLocationCode.Warehouse))
            .Select(b => new { b.VariantId, b.Location, b.OnHand })
            .ToListAsync(cancellationToken);
        Quantity OnHand(int variantId, StockLocationCode location) =>
            balances.FirstOrDefault(b => b.VariantId == variantId && b.Location == location)?.OnHand ?? Quantity.Zero;

        return active.ToDictionary(
            r => r.Id,
            r => new StockCountVariantInfo(r.IsActive, fractions[r.Id], OnHand(r.Id, StockLocationCode.ShelfArea), OnHand(r.Id, StockLocationCode.Warehouse)));
    }
}
