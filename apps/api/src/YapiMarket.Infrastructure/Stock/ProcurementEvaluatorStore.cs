using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Persistence.Configurations;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>One row of <see cref="ProcurementNeedSql.WarehouseNeed"/>: the warehouse figures of a variant (a variant without rows reads as zero).</summary>
public sealed class WarehouseNeedRow
{
    public int VariantId { get; set; }
    public decimal OnHand { get; set; }
    public decimal Reserved { get; set; }
    public decimal Committed { get; set; }
    public decimal Incoming { get; set; }
}

/// <summary>
/// The ONE statement that derives the warehouse figures of ADR-050 (projected = OnHand - Reserved - Committed + Incoming). The evaluator (under W(v)) and the GET read
/// the same text, so they cannot disagree. Incoming is <see cref="ProcurementSql.IncomingByVariant"/> verbatim; Committed is ADR-049 D5 summed over the open
/// replenishment requests (<c>Quantity - Shipped - Cancelled - Reserved</c>, one open request per variant). Compose with <c>.Where(VariantId ...)</c>.
/// </summary>
public static class ProcurementNeedSql
{
    public static readonly string WarehouseNeed =
        "SELECT v.[VariantId] AS [VariantId], COALESCE(w.[OnHand], 0) AS [OnHand], COALESCE(w.[Reserved], 0) AS [Reserved], " +
        "COALESCE(c.[Committed], 0) AS [Committed], COALESCE(i.[Incoming], 0) AS [Incoming] " +
        "FROM [dbo].[ProductVariants] AS v " +
        $"LEFT JOIN [dbo].[StockBalances] AS w ON w.[VariantId] = v.[VariantId] AND w.[LocationId] = {StockLocationIds.Warehouse} " +
        "LEFT JOIN (SELECT [VariantId], SUM([Quantity] - [ShippedQuantity] - [CancelledQuantity] - [ReservedQuantity]) AS [Committed] " +
        "FROM [dbo].[ReplenishmentRequests] WHERE [IsOpen] = 1 GROUP BY [VariantId]) AS c ON c.[VariantId] = v.[VariantId] " +
        $"LEFT JOIN ({ProcurementSql.IncomingByVariant}) AS i ON i.[VariantId] = v.[VariantId]";
}

/// <summary>
/// Store of the warehouse rule (ADR-050 S2). The ONLY writer of <c>ProcurementRequests</c> inserts (a source-scan test pins it). The caller already holds W(v) of every
/// variant (rule G); this store takes the variant rows V(v) ascending (re-entrant after the shelf rule), and only AFTER the locks reads the facts in sets.
/// </summary>
public sealed class ProcurementEvaluatorStore : IProcurementEvaluatorStore
{
    private const int ReadChunkSize = 500;

    private readonly YapiMarketDbContext _db;

    public ProcurementEvaluatorStore(YapiMarketDbContext db) => _db = db;

    public async Task<IReadOnlyList<ProcurementFacts>> LockAndReadAsync(IReadOnlyList<int> ascendingVariantIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ascendingVariantIds);
        var transaction = _db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("The threshold evaluator requires an active transaction owned by the caller.");
        await ReplenishmentEvaluatorStore.LockVariantRowsAsync(
            (SqlConnection)_db.Database.GetDbConnection(), (SqlTransaction)transaction.GetDbTransaction(), ascendingVariantIds, cancellationToken);

        var result = new List<ProcurementFacts>(ascendingVariantIds.Count);
        foreach (var chunk in ascendingVariantIds.Chunk(ReadChunkSize))
        {
            var variants = await _db.ProductVariants.AsNoTracking()
                .Where(v => chunk.Contains(v.Id))
                .Select(v => new { v.Id, v.IsActive, v.WarehouseMinimum, v.TargetStock })
                .ToListAsync(cancellationToken);
            var needs = (await _db.Database.SqlQueryRaw<WarehouseNeedRow>(ProcurementNeedSql.WarehouseNeed)
                .Where(n => chunk.Contains(n.VariantId))
                .ToListAsync(cancellationToken)).ToDictionary(n => n.VariantId);
            var pending = (await _db.ProcurementRequests.AsNoTracking()
                .Where(r => r.Status == ProcurementRequestRow.StatusPending && chunk.Contains(r.VariantId))
                .Select(r => r.VariantId)
                .ToListAsync(cancellationToken)).ToHashSet();
            var defaults = (await (
                from m in _db.Set<VariantSupplier>().AsNoTracking()
                join s in _db.Set<Supplier>().AsNoTracking() on m.SupplierId equals s.Id
                where m.IsDefault && s.IsActive && chunk.Contains(m.VariantId)
                select new { m.VariantId, m.SupplierId }).ToListAsync(cancellationToken)).ToDictionary(d => d.VariantId, d => d.SupplierId);

            foreach (var v in variants)
            {
                var need = needs.GetValueOrDefault(v.Id) ?? new WarehouseNeedRow { VariantId = v.Id };
                result.Add(new ProcurementFacts(
                    v.Id, v.IsActive, ToQuantity(v.WarehouseMinimum), ToQuantity(v.TargetStock),
                    Quantity.From(need.OnHand), Quantity.From(need.Reserved), Quantity.From(need.Committed), Quantity.From(need.Incoming),
                    pending.Contains(v.Id), defaults.TryGetValue(v.Id, out var supplierId) ? supplierId : null));
            }
        }

        return result;
    }

    public async Task AddAsync(IReadOnlyList<NewProcurementRequest> requests, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        try
        {
            var rows = requests.Select(r => new ProcurementRequestRow
            {
                VariantId = r.VariantId,
                Status = ProcurementRequestRow.StatusPending,
                Quantity = r.Quantity,
                SupplierId = r.SupplierId,
                TriggerType = ReplenishmentTriggerTypes.ToWire(r.Trigger),
                TriggerReferenceId = r.TriggerReferenceId,
                ProjectedAtTrigger = r.ProjectedAtTrigger,
                MinimumAtTrigger = r.MinimumAtTrigger,
                CreatedAt = r.CreatedAt,
            }).ToList();
            _db.ProcurementRequests.AddRange(rows);
            await _db.SaveChangesAsync(cancellationToken); // assigns the ids the events need
            _db.ProcurementEvents.AddRange(rows.Select(r => new ProcurementEventRow
            {
                ProcurementRequestId = r.Id,
                Type = ProcurementEventTypes.ToWire(ProcurementEventType.Created),
                NewQuantity = r.Quantity,
                OccurredAt = r.CreatedAt,
            }));
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 } sql
            && sql.Message.Contains(ProcurementRequestConfiguration.PendingVariantIndex, StringComparison.Ordinal))
        {
            // Unreachable while every caller holds W(v) and the evaluator saw no pending request: a protocol defect, never swallowed (the transaction rolls back, 500).
            throw new ReplenishmentDefectException("A second pending procurement request was inserted for a variant (the one-pending-request index fired).", ex);
        }
    }

    private static Quantity? ToQuantity(decimal? value) => value is { } v ? Quantity.From(v) : null;
}
