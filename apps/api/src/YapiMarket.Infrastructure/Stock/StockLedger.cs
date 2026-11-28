using System.Data;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Persistence.Configurations;

namespace YapiMarket.Infrastructure.Stock;

/// <summary>
/// The only writer of stock balances and movements (ADR-010, ADR-039 I1). Runs inside the CALLER's transaction and never commits.
/// <para>Lock protocol (ADR-039 D4, ADR-041 architect notes), implemented in this order:</para>
/// <list type="number">
/// <item>The caller has already locked its document row (<c>UPDLOCK, ROWLOCK</c>, see <see cref="OpeningBalanceRepository.GetForUpdateAsync"/>).</item>
/// <item>One <c>SELECT ... WITH (UPDLOCK, ROWLOCK)</c> statement per affected variant on its WAREHOUSE balance row, executed in ASCENDING
/// VariantId order (statements are sent in batches but run strictly in text order; never a set-based <c>IN</c> list).</item>
/// <item>Only then: the OPENING pre-check, the balance UPDATEs and the movement INSERTs. Because every writer of any balance row of a
/// variant first holds that variant's WAREHOUSE lock, the pre-check reads (under READ_COMMITTED_SNAPSHOT, statement-level snapshot taken
/// after the lock was granted) everything committed by earlier lock holders.</item>
/// </list>
/// Balance changes are conditional UPDATEs checked by rows-affected (never read-then-write): outgoing
/// <c>WHERE OnHand - Reserved &gt;= @q</c>, incoming <c>WHERE OnHand &lt;= max - @q</c>. The filtered unique index on OPENING movements is the
/// backstop; a violation of it is mapped to <see cref="LedgerPostResult.OpeningAlreadyExists"/>, never an exception.
/// <para>Statements are sent in batches of <see cref="MovementChunkSize"/> movements with a halt flag: the first failing leg stops all
/// further writes of the batch, and the failure is reported. Movements written before the failure stay in the transaction, so every
/// non-<see cref="LedgerPostResult.Posted"/> result still obliges the caller to roll back (<see cref="IStockLedger"/> contract). Tracked
/// <see cref="StockBalance"/> entities of the DbContext become stale after a post and must not be reused.</para>
/// </summary>
public sealed class StockLedger : IStockLedger
{
    private const int LockChunkSize = 200;
    private const int MovementChunkSize = 50;
    private const int ExistsChunkSize = 500;

    private static readonly Regex DuplicateKeyValues = new(@"\((?<variant>\d+), (?<location>\d+)\)", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly YapiMarketDbContext _db;

    public StockLedger(YapiMarketDbContext db) => _db = db;

    /// <summary>Test seam: runs after the OPENING pre-check and before the first write (simulates a concurrent writer that bypassed the lock).</summary>
    internal Func<CancellationToken, Task>? AfterPrecheckForTests { get; set; }

    public async Task<LedgerPostResult> PostAsync(IReadOnlyList<StockMovement> movements, CancellationToken cancellationToken = default)
    {
        var result = await PostCoreAsync(movements, cancellationToken);
        if (result is not LedgerPostResult.Posted)
        {
            _db.LedgerRequiresRollback = true; // the runner refuses to commit this transaction
        }

        return result;
    }

    public Task<bool> ReserveAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default) =>
        ChangeReservationAsync(variantId, quantity, reserve: true, cancellationToken);

    public Task<bool> ReleaseAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default) =>
        ChangeReservationAsync(variantId, quantity, reserve: false, cancellationToken);

    /// <summary>The WAREHOUSE row is locked first (no-op when the caller holds it), then ONE conditional UPDATE; rows affected 0 means the guard refused.</summary>
    private async Task<bool> ChangeReservationAsync(int variantId, Quantity quantity, bool reserve, CancellationToken cancellationToken)
    {
        if (variantId < 1 || !quantity.IsPositive)
        {
            throw new ArgumentException("A reservation change needs a positive variant id and quantity.");
        }

        var transaction = _db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("IStockLedger.ReserveAsync/ReleaseAsync require an active transaction owned by the caller.");
        var connection = (SqlConnection)_db.Database.GetDbConnection();
        var missing = await LockWarehouseRowsAsync(connection, transaction.GetDbTransaction(), [variantId], cancellationToken);
        var rows = 0;
        if (missing is null)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = (SqlTransaction)transaction.GetDbTransaction();
            command.CommandText = reserve
                ? $"UPDATE [dbo].[StockBalances] SET [Reserved] = [Reserved] + @q WHERE [VariantId] = @v AND [LocationId] = {StockLocationIds.Warehouse} AND [OnHand] - [Reserved] >= @q;"
                : $"UPDATE [dbo].[StockBalances] SET [Reserved] = [Reserved] - @q WHERE [VariantId] = @v AND [LocationId] = {StockLocationIds.Warehouse} AND [Reserved] >= @q;";
            command.Parameters.Add(new SqlParameter("@v", SqlDbType.Int) { Value = variantId });
            command.Parameters.Add(Decimal("@q", quantity.Value));
            rows = await command.ExecuteNonQueryAsync(cancellationToken);
        }

        if (rows != 1)
        {
            _db.LedgerRequiresRollback = true; // the runner refuses to commit this transaction
        }

        return rows == 1;
    }

    private async Task<LedgerPostResult> PostCoreAsync(IReadOnlyList<StockMovement> movements, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(movements);
        if (movements.Count == 0)
        {
            throw new ArgumentException("At least one movement is required.", nameof(movements));
        }

        foreach (var movement in movements)
        {
            ArgumentNullException.ThrowIfNull(movement);
            if (movement.Id != 0)
            {
                throw new ArgumentException("Only new (unpersisted) movements can be posted.", nameof(movements));
            }
        }

        var transaction = _db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("IStockLedger.PostAsync requires an active transaction owned by the caller.");
        var dbTransaction = transaction.GetDbTransaction();
        var connection = (SqlConnection)_db.Database.GetDbConnection();

        // Intra-call duplicates of the same OPENING target: nothing can be written twice (I6).
        var openingSeen = new HashSet<(int, StockLocationCode)>();
        foreach (var movement in movements)
        {
            if (movement.Type == MovementType.Opening && !openingSeen.Add((movement.VariantId, movement.To)))
            {
                return new LedgerPostResult.OpeningAlreadyExists(movement.VariantId, movement.To);
            }
        }

        // 1. WAREHOUSE balance rows, ascending VariantId, one statement per variant.
        var variantIds = movements.Select(m => m.VariantId).Distinct().Order().ToArray();
        var missing = await LockWarehouseRowsAsync(connection, dbTransaction, variantIds, cancellationToken);
        if (missing is { } missingVariant)
        {
            return new LedgerPostResult.Invalid(new DomainError(
                StockErrorCodes.BalanceInvariantViolation,
                $"Variant {missingVariant} has no WAREHOUSE balance row (balance rows are created together with the variant)."));
        }

        // 2. OPENING pre-check (reliable now: we hold every affected variant's lock).
        var openingMovements = movements.Where(m => m.Type == MovementType.Opening).ToArray();
        if (openingMovements.Length > 0)
        {
            var existing = await ReadExistingOpeningsAsync(connection, dbTransaction, openingMovements.Select(m => m.VariantId).Distinct().ToArray(), cancellationToken);
            // Collect ALL conflicts (contract 0.5.1 `conflicts`); the first, in movement order, stays the one named by the detail text.
            var conflicts = openingMovements
                .Where(m => existing.Contains((m.VariantId, StockLocationIds.ToId(m.To))))
                .Select(m => new OpeningConflict(m.VariantId, m.To))
                .ToArray();
            if (conflicts.Length > 0)
            {
                return new LedgerPostResult.OpeningAlreadyExists(conflicts[0].VariantId, conflicts[0].Location, conflicts);
            }
        }

        if (AfterPrecheckForTests is { } hook)
        {
            await hook(cancellationToken);
        }

        // 3. Balance updates and movement inserts, in input order.
        var ids = new List<long>(movements.Count);
        try
        {
            for (var start = 0; start < movements.Count; start += MovementChunkSize)
            {
                var chunk = movements.Skip(start).Take(MovementChunkSize).ToArray();
                var failure = await ApplyChunkAsync(connection, dbTransaction, chunk, ids, cancellationToken);
                if (failure is not null)
                {
                    return failure;
                }
            }
        }
        catch (SqlException ex) when (IsOpeningIndexViolation(ex))
        {
            return IdentifyOpeningViolation(ex, openingMovements);
        }

        return new LedgerPostResult.Posted(ids);
    }

    private static bool IsOpeningIndexViolation(SqlException ex) =>
        ex.Number is 2601 or 2627 && ex.Message.Contains(StockMovementConfiguration.OpeningIndex, StringComparison.Ordinal);

    private static LedgerPostResult IdentifyOpeningViolation(SqlException ex, StockMovement[] openingMovements)
    {
        var match = DuplicateKeyValues.Match(ex.Message);
        if (match.Success
            && int.TryParse(match.Groups["variant"].Value, out var variantId)
            && byte.TryParse(match.Groups["location"].Value, out var locationId))
        {
            return new LedgerPostResult.OpeningAlreadyExists(variantId, StockLocationIds.FromId(locationId));
        }

        var first = openingMovements.FirstOrDefault()
            ?? throw new InvalidOperationException("OPENING index violated by a call without OPENING movements.", ex);
        return new LedgerPostResult.OpeningAlreadyExists(first.VariantId, first.To);
    }

    /// <summary>Returns the first variant without a WAREHOUSE row, or null when every row was locked.</summary>
    private static async Task<int?> LockWarehouseRowsAsync(
        SqlConnection connection, System.Data.Common.DbTransaction transaction, int[] ascendingVariantIds, CancellationToken ct)
    {
        int? firstMissing = null;
        for (var start = 0; start < ascendingVariantIds.Length; start += LockChunkSize)
        {
            var chunk = ascendingVariantIds.Skip(start).Take(LockChunkSize).ToArray();
            var sql = new StringBuilder();
            await using var command = connection.CreateCommand();
            command.Transaction = (SqlTransaction)transaction;
            for (var i = 0; i < chunk.Length; i++)
            {
                sql.Append("SELECT [VariantId] FROM [dbo].[StockBalances] WITH (UPDLOCK, ROWLOCK) WHERE [VariantId] = @v")
                    .Append(i).Append(" AND [LocationId] = ").Append(StockLocationIds.Warehouse).Append(";\n");
                command.Parameters.Add(new SqlParameter("@v" + i, SqlDbType.Int) { Value = chunk[i] });
            }

            command.CommandText = sql.ToString();
            await using var reader = await command.ExecuteReaderAsync(ct);
            for (var i = 0; i < chunk.Length; i++)
            {
                if (!await reader.ReadAsync(ct) && firstMissing is null)
                {
                    firstMissing = chunk[i];
                }

                await reader.NextResultAsync(ct);
            }
        }

        return firstMissing;
    }

    private static async Task<HashSet<(int VariantId, byte LocationId)>> ReadExistingOpeningsAsync(
        SqlConnection connection, System.Data.Common.DbTransaction transaction, int[] variantIds, CancellationToken ct)
    {
        var result = new HashSet<(int, byte)>();
        for (var start = 0; start < variantIds.Length; start += ExistsChunkSize)
        {
            var chunk = variantIds.Skip(start).Take(ExistsChunkSize).ToArray();
            await using var command = connection.CreateCommand();
            command.Transaction = (SqlTransaction)transaction;
            var names = new string[chunk.Length];
            for (var i = 0; i < chunk.Length; i++)
            {
                names[i] = "@p" + i;
                command.Parameters.Add(new SqlParameter(names[i], SqlDbType.Int) { Value = chunk[i] });
            }

            command.CommandText =
                "SELECT [VariantId], [ToLocationId] FROM [dbo].[StockMovements] " +
                $"WHERE [MovementType] = '{MovementTypes.ToWire(MovementType.Opening)}' AND [VariantId] IN ({string.Join(", ", names)});";
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                result.Add((reader.GetInt32(0), reader.GetByte(1)));
            }
        }

        return result;
    }

    /// <summary>
    /// One batch for up to <see cref="MovementChunkSize"/> movements. Per movement, guarded by a halt flag: balance legs (conditional
    /// UPDATEs, first failing leg recorded and the movement NOT inserted), then the movement INSERT. After the first failure every later
    /// movement of the batch is skipped, so a failing post stops writing immediately. One result row per movement:
    /// <c>Failed</c> (-2 skipped, -1 written, k = index of the first failing leg) and the new <c>MovementId</c>.
    /// </summary>
    private async Task<LedgerPostResult?> ApplyChunkAsync(
        SqlConnection connection, System.Data.Common.DbTransaction transaction, StockMovement[] chunk, List<long> ids, CancellationToken ct)
    {
        var declare = new StringBuilder("SET NOCOUNT ON;\nDECLARE @halt bit = 0");
        var body = new StringBuilder();
        await using var command = connection.CreateCommand();
        command.Transaction = (SqlTransaction)transaction;
        var legsPerMovement = new IReadOnlyList<MovementLeg>[chunk.Length];

        for (var i = 0; i < chunk.Length; i++)
        {
            var m = chunk[i];
            var legs = legsPerMovement[i] = m.BalanceLegs();
            var qName = "@q" + i;
            var vName = "@v" + i;
            declare.Append($", @f{i} int = -2, @id{i} bigint = NULL");
            command.Parameters.Add(new SqlParameter(vName, SqlDbType.Int) { Value = m.VariantId });
            command.Parameters.Add(Decimal(qName, m.Quantity.Value));
            command.Parameters.Add(new SqlParameter("@mt" + i, SqlDbType.VarChar, 32) { Value = MovementTypes.ToWire(m.Type) });
            command.Parameters.Add(new SqlParameter("@from" + i, SqlDbType.TinyInt) { Value = StockLocationIds.ToId(m.From) });
            command.Parameters.Add(new SqlParameter("@to" + i, SqlDbType.TinyInt) { Value = StockLocationIds.ToId(m.To) });
            command.Parameters.Add(new SqlParameter("@rev" + i, SqlDbType.BigInt) { Value = (object?)m.ReversalOfMovementId ?? DBNull.Value });
            command.Parameters.Add(new SqlParameter("@by" + i, SqlDbType.UniqueIdentifier) { Value = m.CreatedByUserId });
            command.Parameters.Add(new SqlParameter("@at" + i, SqlDbType.DateTimeOffset) { Value = m.OccurredAt });
            command.Parameters.Add(new SqlParameter("@rid" + i, SqlDbType.BigInt) { Value = m.Reference.Id });
            command.Parameters.Add(new SqlParameter("@rline" + i, SqlDbType.BigInt) { Value = (object?)m.Reference.LineId ?? DBNull.Value });
            command.Parameters.Add(new SqlParameter("@rtype" + i, SqlDbType.VarChar, 32) { Value = MovementReferenceTypes.ToWire(m.Reference.Type) });

            body.Append($"IF @halt = 0\nBEGIN\n    SET @f{i} = -1;\n");
            for (var l = 0; l < legs.Count; l++)
            {
                var leg = legs[l];
                var locationId = StockLocationIds.ToId(leg.Location);
                var update = leg.ConsumesReservation
                    ? $"UPDATE [dbo].[StockBalances] SET [OnHand] = [OnHand] - {qName}, [Reserved] = [Reserved] - {qName} WHERE [VariantId] = {vName} AND [LocationId] = {locationId} AND [Reserved] >= {qName};"
                    : leg.Direction == LegDirection.Outgoing
                    ? $"UPDATE [dbo].[StockBalances] SET [OnHand] = [OnHand] - {qName} WHERE [VariantId] = {vName} AND [LocationId] = {locationId} AND [OnHand] - [Reserved] >= {qName};"
                    : $"UPDATE [dbo].[StockBalances] SET [OnHand] = [OnHand] + {qName} WHERE [VariantId] = {vName} AND [LocationId] = {locationId} AND [OnHand] <= @max - {qName};";
                body.Append($"    IF @f{i} = -1\n    BEGIN\n        {update}\n        IF @@ROWCOUNT <> 1 SET @f{i} = {l};\n    END\n");
            }

            body.Append(
                $"    IF @f{i} = -1\n    BEGIN\n" +
                "        INSERT INTO [dbo].[StockMovements] ([MovementType], [VariantId], [FromLocationId], [ToLocationId], [Quantity], [ReversalOfMovementId], [CreatedByUserId], [OccurredAt], [ReferenceId], [ReferenceLineId], [ReferenceType])\n" +
                $"        VALUES (@mt{i}, {vName}, @from{i}, @to{i}, {qName}, @rev{i}, @by{i}, @at{i}, @rid{i}, @rline{i}, @rtype{i});\n" +
                $"        SET @id{i} = SCOPE_IDENTITY();\n    END\n    ELSE SET @halt = 1;\nEND\n" +
                $"SELECT @f{i}, @id{i};\n");
        }

        command.Parameters.Add(Decimal("@max", Quantity.MaxStorageValue));
        command.CommandText = declare.Append(";\n").Append(body).ToString();

        var failedLegs = new int[chunk.Length];
        var chunkIds = new long?[chunk.Length];
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            for (var i = 0; i < chunk.Length; i++)
            {
                await reader.ReadAsync(ct);
                failedLegs[i] = reader.GetInt32(0);
                chunkIds[i] = reader.IsDBNull(1) ? null : reader.GetInt64(1);
                await reader.NextResultAsync(ct);
            }
        }

        for (var i = 0; i < chunk.Length; i++)
        {
            if (failedLegs[i] >= 0)
            {
                return await ClassifyFailureAsync(connection, transaction, legsPerMovement[i][failedLegs[i]], ct);
            }
        }

        ids.AddRange(chunkIds.Select(id => id!.Value));
        return null;
    }

    /// <summary>A conditional UPDATE touched no row: missing balance row, insufficient available quantity, or overflow.</summary>
    private static async Task<LedgerPostResult> ClassifyFailureAsync(
        SqlConnection connection, System.Data.Common.DbTransaction transaction, MovementLeg leg, CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = (SqlTransaction)transaction;
        command.CommandText = "SELECT 1 FROM [dbo].[StockBalances] WHERE [VariantId] = @v AND [LocationId] = @l;";
        command.Parameters.Add(new SqlParameter("@v", SqlDbType.Int) { Value = leg.VariantId });
        command.Parameters.Add(new SqlParameter("@l", SqlDbType.TinyInt) { Value = StockLocationIds.ToId(leg.Location) });
        var exists = await command.ExecuteScalarAsync(ct) is not null;
        if (!exists)
        {
            return new LedgerPostResult.Invalid(new DomainError(
                StockErrorCodes.BalanceInvariantViolation,
                $"Variant {leg.VariantId} has no balance row at {StockLocations.ToWire(leg.Location)}."));
        }

        return leg.Direction == LegDirection.Outgoing
            ? new LedgerPostResult.InsufficientStock(leg.VariantId, leg.Location, leg.Quantity)
            : new LedgerPostResult.Invalid(new DomainError(
                StockErrorCodes.QuantityOverflow,
                $"OnHand of variant {leg.VariantId} at {StockLocations.ToWire(leg.Location)} would exceed decimal(18,3)."));
    }

    private static SqlParameter Decimal(string name, decimal value) =>
        new(name, SqlDbType.Decimal) { Precision = 18, Scale = 3, Value = value };
}
