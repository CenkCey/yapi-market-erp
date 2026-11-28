using System.Data;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Persistence.Configurations;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// Store of the threshold evaluator (ADR-049, amendment 1). The ONLY writer of <c>ReplenishmentRequests</c> inserts (a source-scan test pins it). Lock order:
/// the caller already holds W(v) of every variant (rule G); this store then takes the variant rows V(v) ascending, one <c>UPDLOCK, ROWLOCK</c> statement per
/// row (batched, run in text order, never a set-based lock), and only AFTER the locks reads the facts in sets (statement-level snapshot after the lock grant,
/// so the committed policy, active flag and balances are the final ones for this transaction).
/// </summary>
public sealed class ReplenishmentEvaluatorStore : IReplenishmentEvaluatorStore
{
    private const int LockChunkSize = 200;
    private const int ReadChunkSize = 500;

    private readonly YapiMarketDbContext _db;

    public ReplenishmentEvaluatorStore(YapiMarketDbContext db) => _db = db;

    public async Task<IReadOnlyList<ThresholdFacts>> LockAndReadAsync(IReadOnlyList<int> ascendingVariantIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ascendingVariantIds);
        var transaction = _db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("The threshold evaluator requires an active transaction owned by the caller.");
        await LockVariantRowsAsync((SqlConnection)_db.Database.GetDbConnection(), (SqlTransaction)transaction.GetDbTransaction(), ascendingVariantIds, cancellationToken);

        var result = new List<ThresholdFacts>(ascendingVariantIds.Count);
        foreach (var chunk in ascendingVariantIds.Chunk(ReadChunkSize))
        {
            var variants = await _db.ProductVariants.AsNoTracking()
                .Where(v => chunk.Contains(v.Id))
                .Select(v => new { v.Id, v.IsActive, v.ShelfMinimum, v.ShelfRequestQuantity })
                .ToListAsync(cancellationToken);
            var balances = await _db.StockBalances.AsNoTracking()
                .Where(b => chunk.Contains(b.VariantId) && (b.Location == StockLocationCode.ShelfArea || b.Location == StockLocationCode.Transit))
                .Select(b => new { b.VariantId, b.Location, b.OnHand })
                .ToListAsync(cancellationToken);
            var open = (await _db.ReplenishmentRequests.AsNoTracking()
                .Where(r => r.IsOpen && chunk.Contains(r.VariantId))
                .Select(r => r.VariantId)
                .ToListAsync(cancellationToken)).ToHashSet();

            foreach (var v in variants)
            {
                Quantity OnHand(StockLocationCode location) =>
                    balances.Where(b => b.VariantId == v.Id && b.Location == location).Select(b => b.OnHand).FirstOrDefault();
                result.Add(new ThresholdFacts(
                    v.Id, v.IsActive, ToQuantity(v.ShelfMinimum), ToQuantity(v.ShelfRequestQuantity),
                    OnHand(StockLocationCode.ShelfArea), OnHand(StockLocationCode.Transit), open.Contains(v.Id)));
            }
        }

        return result;
    }

    public async Task AddAsync(IReadOnlyList<ReplenishmentRequest> requests, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        try
        {
            _db.ReplenishmentRequests.AddRange(requests);
            await _db.SaveChangesAsync(cancellationToken); // assigns the ids the events need
            _db.ReplenishmentEvents.AddRange(requests.Select(ReplenishmentEvent.ForCreated));
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 } sql
            && sql.Message.Contains(ReplenishmentRequestConfiguration.OpenVariantIndex, StringComparison.Ordinal))
        {
            // Unreachable while every caller holds W(v) and the evaluator saw no open request: a protocol defect, never swallowed (the transaction rolls back, 500).
            throw new ReplenishmentDefectException("A second open replenishment request was inserted for a variant (the one-open-request index fired).", ex);
        }
    }

    private static Quantity? ToQuantity(decimal? value) => value is { } v ? Quantity.From(v) : null;

    internal static async Task LockVariantRowsAsync(SqlConnection connection, SqlTransaction transaction, IReadOnlyList<int> ascendingVariantIds, CancellationToken ct)
    {
        foreach (var chunk in ascendingVariantIds.Chunk(LockChunkSize))
        {
            var sql = new StringBuilder();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            for (var i = 0; i < chunk.Length; i++)
            {
                sql.Append("SELECT [VariantId] FROM [dbo].[ProductVariants] WITH (UPDLOCK, ROWLOCK) WHERE [VariantId] = @v").Append(i).Append(";\n");
                command.Parameters.Add(new SqlParameter("@v" + i, SqlDbType.Int) { Value = chunk[i] });
            }

            command.CommandText = sql.ToString();
            await using var reader = await command.ExecuteReaderAsync(ct);
            do
            {
                while (await reader.ReadAsync(ct))
                {
                }
            }
            while (await reader.NextResultAsync(ct));
        }
    }
}
