using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// Write-side store of opening-balance documents (ADR-041). <see cref="GetForUpdateAsync"/> is the first step of every guarded write:
/// it takes <c>UPDLOCK, ROWLOCK</c> on the document row and only THEN reads the document and its lines, so the ETag the caller compares
/// is the one of the locked, current row (never a snapshot taken before the lock). Global lock order (ADR-042 C1): document row, application
/// lock (idempotency), WAREHOUSE balance rows of all variants in ascending VariantId order (<see cref="StockLedger"/>), other balance rows,
/// planning rows.
/// </summary>
public sealed class OpeningBalanceRepository : IOpeningBalanceRepository
{
    private readonly YapiMarketDbContext _db;

    public OpeningBalanceRepository(YapiMarketDbContext db) => _db = db;

    public async Task<EntityTag> AddAsync(OpeningBalance document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        _db.OpeningBalances.Add(document);
        await _db.SaveChangesAsync(cancellationToken);
        return EntityTag.FromRowVersion(document.RowVersion);
    }

    /// <summary>
    /// Lock-free existence check (ADR-045 M1): no UPDLOCK and no tracking, so a post/cancel/replace without If-Match can answer 404
    /// or 428 without queueing behind a writer. Documents are never deleted, so "true" stays true. NOT yet on
    /// <see cref="IOpeningBalanceRepository"/>; the port needs <c>Task&lt;bool&gt; ExistsAsync(long openingBalanceId, CancellationToken cancellationToken = default)</c>.
    /// </summary>
    public Task<bool> ExistsAsync(long openingBalanceId, CancellationToken cancellationToken = default) =>
        _db.OpeningBalances.AsNoTracking().AnyAsync(d => d.Id == openingBalanceId, cancellationToken);

    public async Task<VersionedOpeningBalance?> GetForUpdateAsync(long openingBalanceId, CancellationToken cancellationToken = default)
    {
        if (_db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("GetForUpdateAsync requires an active transaction owned by the caller (the update lock lives until it ends).");
        }

        // 1. Lock the row (statement sees the latest committed version under RCSI because UPDLOCK reads the current row).
        var locked = await _db.Database
            .SqlQuery<long>($"SELECT [OpeningBalanceId] AS [Value] FROM [dbo].[OpeningBalances] WITH (UPDLOCK, ROWLOCK) WHERE [OpeningBalanceId] = {openingBalanceId}")
            .ToListAsync(cancellationToken);
        if (locked.Count == 0)
        {
            return null;
        }

        // 2. A stale tracked copy must not be returned instead of the locked, current state.
        var tracked = _db.ChangeTracker.Entries<OpeningBalance>().FirstOrDefault(e => e.Entity.Id == openingBalanceId);
        if (tracked is not null)
        {
            foreach (var line in tracked.Entity.Lines)
            {
                _db.Entry(line).State = EntityState.Detached;
            }

            tracked.State = EntityState.Detached;
        }

        // 3. Load after the lock: nobody else can change the row or its lines until our transaction ends (every writer locks it first).
        var document = await _db.OpeningBalances.AsTracking()
            .Include(d => d.Lines.OrderBy(l => l.Id))
            .SingleOrDefaultAsync(d => d.Id == openingBalanceId, cancellationToken);
        return document is null ? null : new VersionedOpeningBalance(document, EntityTag.FromRowVersion(document.RowVersion));
    }

    public async Task<EntityTag> SaveAsync(OpeningBalance document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_db.Entry(document).State == EntityState.Detached)
        {
            throw new InvalidOperationException("The document must be loaded with GetForUpdateAsync (or added) by this repository's context before it is saved.");
        }

        await _db.SaveChangesAsync(cancellationToken);
        return EntityTag.FromRowVersion(document.RowVersion);
    }
}

/// <summary>Variant facts for the opening-balance rules (ADR-039 D1, ADR-041 D10: inactive variants are included).</summary>
public sealed class VariantQuantityRules : IVariantQuantityRules
{
    private const int ChunkSize = 500;
    private const int LockChunkSize = 200;

    private readonly YapiMarketDbContext _db;

    public VariantQuantityRules(YapiMarketDbContext db) => _db = db;

    public async Task<IReadOnlyDictionary<int, bool>> GetAllowsFractionalAsync(
        IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(variantIds);
        var result = new Dictionary<int, bool>();
        foreach (var chunk in variantIds.Where(i => i > 0).Distinct().Chunk(ChunkSize))
        {
            var rows = await _db.ProductVariants.AsNoTracking()
                .Where(v => chunk.Contains(v.Id))
                .Select(v => new { v.Id, v.Unit.AllowsFractionalQuantity })
                .ToListAsync(cancellationToken);
            foreach (var row in rows)
            {
                result[row.Id] = row.AllowsFractionalQuantity;
            }
        }

        return result;
    }

    public async Task<IReadOnlyDictionary<int, bool>> LockAndGetAllowsFractionalAsync(
        IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(variantIds);
        if (_db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Row locks require an active transaction owned by the caller.");
        }

        var ids = variantIds.Where(i => i > 0).Distinct().Order().ToArray();
        // Ids are ints (inlined, no injection). Statements of a batch run strictly in text order: WAREHOUSE rows first, then the variants.
        foreach (var chunk in ids.Chunk(LockChunkSize))
        {
            await _db.Database.ExecuteSqlRawAsync(string.Concat(chunk.Select(id =>
                $"SELECT 1 FROM [dbo].[StockBalances] WITH (UPDLOCK, ROWLOCK) WHERE [VariantId] = {id} AND [LocationId] = {StockLocationIds.Warehouse};")), cancellationToken);
        }

        foreach (var chunk in ids.Chunk(LockChunkSize))
        {
            await _db.Database.ExecuteSqlRawAsync(string.Concat(chunk.Select(id =>
                $"SELECT 1 FROM [dbo].[ProductVariants] WITH (UPDLOCK, ROWLOCK) WHERE [VariantId] = {id};")), cancellationToken);
        }

        // After the locks: the statement snapshot (RCSI) is taken now, so a unit change committed before our lock grant is visible.
        return await GetAllowsFractionalAsync(ids, cancellationToken);
    }
}
