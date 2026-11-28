using System.Diagnostics;
using System.Reflection;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// Ledger-level behaviour and concurrency on LocalDB (ADR-039, ADR-016): atomicity, the lock protocol (no deadlock), OPENING
/// uniqueness, idempotent post, transient retry, RCSI reads, large documents. Invariant I5 (reconciliation) is asserted after every scenario.
/// Contexts do NOT use a retrying strategy unless stated, so a deadlock or any other fault surfaces as an exception.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class StockLedgerLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly List<YapiMarketDbContext> _contexts = [];

        public required LocalDbTestDatabase Db { get; init; }
        public required Guid UserId { get; init; }
        public required int[] Variants { get; init; }

        public static async Task<Fixture> CreateAsync(int variantCount, bool fractional = false)
        {
            var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
            try
            {
                await using var ctx = db.CreateContext();
                var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
                var variants = await StockTestData.AddVariantsAsync(ctx, variantCount, fractional, ct: Ct);
                return new Fixture { Db = db, UserId = user.Id, Variants = variants };
            }
            catch
            {
                await db.DisposeAsync();
                throw;
            }
        }

        public StockTestServices Services(TimeSpan? idempotencyWait = null)
        {
            var ctx = Db.CreateContext();
            lock (_contexts)
            {
                _contexts.Add(ctx);
            }

            return new StockTestServices(ctx, idempotencyWait);
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var ctx in _contexts)
            {
                await ctx.DisposeAsync();
            }

            await Db.DisposeAsync();
        }

        public async Task AssertReconciledAsync()
        {
            Assert.Empty(await StockDbChecks.ReconcileAsync(Db.ConnectionString, Ct));
            Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(Db.ConnectionString,
                "SELECT COUNT(*) FROM dbo.StockBalances WHERE OnHand < 0 OR Reserved < 0 OR Reserved > OnHand", Ct));
        }

        public Task<int> CountAsync(string table, string where = "1 = 1") =>
            StockDbChecks.ScalarAsync<int>(Db.ConnectionString, $"SELECT COUNT(*) FROM dbo.{table} WHERE {where}", Ct);

        public Task<decimal> OnHandAsync(int variant, StockLocationCode location) =>
            StockDbChecks.ScalarAsync<decimal>(Db.ConnectionString,
                $"SELECT OnHand FROM dbo.StockBalances WHERE VariantId = {variant} AND LocationId = {StockLocationIds.ToId(location)}", Ct);
    }

    private static StockMovement Opening(Fixture fx, int variant, StockLocationCode to, decimal qty, long lineId = 1, long documentId = 1) =>
        StockMovement.CreateOpening(variant, to, Quantity.From(qty), new MovementReference(MovementReferenceType.OpeningBalance, documentId, lineId), fx.UserId, DateTimeOffset.UtcNow).Value;

    /// <summary>Builds a movement the domain factory refuses (outgoing legs do not exist in this slice) to exercise the ledger's SQL paths.</summary>
    private static StockMovement Raw(Fixture fx, int variant, StockLocationCode from, StockLocationCode to, decimal qty)
    {
        var ctor = typeof(StockMovement).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single(c => c.GetParameters().Length == 9);
        return (StockMovement)ctor.Invoke([
            MovementType.Opening, variant, from, to, Quantity.From(qty), new MovementReference(MovementReferenceType.OpeningBalance, 1, 1),
            (long?)null, fx.UserId, DateTimeOffset.UtcNow]);
    }

    /// <summary>One unit of work around the ledger, committing only on Posted (what every caller must do).</summary>
    private static Task<LedgerPostResult> RunLedger(StockTestServices s, IReadOnlyList<StockMovement> movements) =>
        s.Runner.ExecuteAsync(async ct =>
        {
            var result = await s.Ledger.PostAsync(movements, ct);
            return result is LedgerPostResult.Posted ? TransactionOutcome<LedgerPostResult>.CommitWith(result) : TransactionOutcome<LedgerPostResult>.RollbackWith(result);
        }, Ct);

    private static async Task<T[]> InParallel<T>(int count, Func<int, Task<T>> work)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, count).Select(i => Task.Run(async () =>
        {
            await gate.Task;
            return await work(i);
        }, Ct)).ToArray();
        await Task.Delay(150, Ct);
        gate.SetResult();
        return await Task.WhenAll(tasks);
    }

    // ---------- atomic happy path ----------

    [Fact]
    public async Task Posting_a_document_writes_movements_balances_document_state_and_idempotency_record_together()
    {
        await using var fx = await Fixture.CreateAsync(3);
        var s = fx.Services();
        var (doc, etag) = await StockTestData.CreateDraftAsync(s, fx.UserId,
            [(fx.Variants[2], StockLocationCode.Warehouse, 4m), (fx.Variants[0], StockLocationCode.ShelfArea, 2m), (fx.Variants[0], StockLocationCode.Warehouse, 10m)], Ct);

        var result = Assert.IsType<PostFlowResult.Posted>(await StockTestData.PostOpeningAsync(s, fx.UserId, doc.Id, "key-1", etag, ct: Ct));
        Assert.NotEqual(etag.Value, result.ETag.Value);

        Assert.Equal(10m, await fx.OnHandAsync(fx.Variants[0], StockLocationCode.Warehouse));
        Assert.Equal(2m, await fx.OnHandAsync(fx.Variants[0], StockLocationCode.ShelfArea));
        Assert.Equal(4m, await fx.OnHandAsync(fx.Variants[2], StockLocationCode.Warehouse));
        Assert.Equal(0m, await fx.OnHandAsync(fx.Variants[1], StockLocationCode.Warehouse));
        Assert.Equal(0m, await fx.OnHandAsync(fx.Variants[0], StockLocationCode.Transit));

        await using var verify = fx.Db.CreateContext();
        var movements = await verify.StockMovements.AsNoTracking().OrderBy(m => m.Id).ToListAsync(Ct);
        Assert.Equal(3, movements.Count);
        // Domain order: variant ascending, then location (SHELF_AREA before WAREHOUSE); identity ids follow that order.
        Assert.Equal([(fx.Variants[0], StockLocationCode.ShelfArea), (fx.Variants[0], StockLocationCode.Warehouse), (fx.Variants[2], StockLocationCode.Warehouse)],
            movements.Select(m => (m.VariantId, m.To)).ToArray());
        Assert.All(movements, m =>
        {
            Assert.Equal(MovementType.Opening, m.Type);
            Assert.Equal(StockLocationCode.ExternalOpening, m.From);
            Assert.Equal(fx.UserId, m.CreatedByUserId);
            Assert.Equal(TimeSpan.Zero, m.OccurredAt.Offset);
            Assert.Equal(MovementReferenceType.OpeningBalance, m.Reference.Type);
            Assert.Equal(doc.Id, m.Reference.Id);
            Assert.NotNull(m.Reference.LineId);
        });
        Assert.Equal(movements.Select(m => m.Reference.LineId).Order().ToArray(), doc.Lines.Select(l => (long?)l.Id).Order().ToArray());

        var stored = await verify.OpeningBalances.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(OpeningBalanceStatus.Posted, stored.Status);
        Assert.Equal(fx.UserId, stored.PostedByUserId);
        Assert.Equal(1, await fx.CountAsync("IdempotencyRecords"));
        await fx.AssertReconciledAsync();
    }

    [Fact]
    public async Task A_second_post_is_replayed_with_the_same_key_and_refused_with_another_key()
    {
        await using var fx = await Fixture.CreateAsync(1);
        var s = fx.Services();
        var (doc, etag) = await StockTestData.CreateDraftAsync(s, fx.UserId, [(fx.Variants[0], StockLocationCode.Warehouse, 5m)], Ct);
        var first = Assert.IsType<PostFlowResult.Posted>(await StockTestData.PostOpeningAsync(s, fx.UserId, doc.Id, "k", etag, ct: Ct));

        // Retry of a committed post carries the now outdated If-Match: the stored response wins (idempotency check precedes STALE_VERSION).
        var replay = Assert.IsType<PostFlowResult.Replayed>(await StockTestData.PostOpeningAsync(fx.Services(), fx.UserId, doc.Id, "k", etag, ct: Ct));
        Assert.Equal(200, replay.Response.StatusCode);
        Assert.Equal(first.ETag.ToHeaderValue(), replay.Response.ETag);

        Assert.IsType<PostFlowResult.InvalidState>(await StockTestData.PostOpeningAsync(fx.Services(), fx.UserId, doc.Id, "other-key", first.ETag, ct: Ct));
        Assert.IsType<PostFlowResult.Stale>(await StockTestData.PostOpeningAsync(fx.Services(), fx.UserId, doc.Id, "third-key", etag, ct: Ct));
        Assert.Equal(1, await fx.CountAsync("StockMovements"));
        Assert.Equal(5m, await fx.OnHandAsync(fx.Variants[0], StockLocationCode.Warehouse));
        await fx.AssertReconciledAsync();
    }

    // ---------- concurrency ----------

    [Fact]
    public async Task Overlapping_drafts_posted_in_parallel_yield_exactly_one_success_and_one_OpeningAlreadyExists()
    {
        const int rounds = 10;
        await using var fx = await Fixture.CreateAsync(rounds * 3);
        for (var round = 0; round < rounds; round++)
        {
            var v = fx.Variants.Skip(round * 3).Take(3).ToArray();
            var setup = fx.Services();
            var (docA, etagA) = await StockTestData.CreateDraftAsync(setup, fx.UserId, [(v[0], StockLocationCode.Warehouse, 5m), (v[1], StockLocationCode.Warehouse, 6m)], Ct);
            var (docB, etagB) = await StockTestData.CreateDraftAsync(setup, fx.UserId, [(v[0], StockLocationCode.Warehouse, 7m), (v[2], StockLocationCode.ShelfArea, 8m)], Ct);

            var results = await InParallel(2, i => i == 0
                ? StockTestData.PostOpeningAsync(fx.Services(), fx.UserId, docA.Id, "key-a-" + round, etagA, ct: Ct)
                : StockTestData.PostOpeningAsync(fx.Services(), fx.UserId, docB.Id, "key-b-" + round, etagB, ct: Ct));

            var posted = results.OfType<PostFlowResult.Posted>().ToArray();
            var conflicts = results.OfType<PostFlowResult.OpeningExists>().ToArray();
            Assert.Single(posted);
            var conflict = Assert.Single(conflicts);
            Assert.Equal(v[0], conflict.VariantId);
            Assert.Equal(StockLocationCode.Warehouse, conflict.Location);

            var winnerIsA = results[0] is PostFlowResult.Posted;
            Assert.Equal(winnerIsA ? 5m : 7m, await fx.OnHandAsync(v[0], StockLocationCode.Warehouse));
            Assert.Equal(winnerIsA ? 6m : 0m, await fx.OnHandAsync(v[1], StockLocationCode.Warehouse));
            Assert.Equal(winnerIsA ? 0m : 8m, await fx.OnHandAsync(v[2], StockLocationCode.ShelfArea));
            Assert.Equal(2, await fx.CountAsync("StockMovements", $"VariantId IN ({string.Join(",", v)})"));
        }

        Assert.Equal(rounds, await fx.CountAsync("OpeningBalances", "Status = 'POSTED'"));
        Assert.Equal(rounds, await fx.CountAsync("OpeningBalances", "Status = 'DRAFT'"));
        await fx.AssertReconciledAsync();
    }

    [Fact]
    public async Task Ten_parallel_posts_with_the_same_key_have_exactly_one_effect()
    {
        await using var fx = await Fixture.CreateAsync(3);
        var setup = fx.Services();
        var (doc, etag) = await StockTestData.CreateDraftAsync(setup, fx.UserId,
            [(fx.Variants[0], StockLocationCode.Warehouse, 5m), (fx.Variants[1], StockLocationCode.ShelfArea, 6m), (fx.Variants[2], StockLocationCode.Warehouse, 7m)], Ct);

        var results = await InParallel(10, _ => StockTestData.PostOpeningAsync(fx.Services(), fx.UserId, doc.Id, "same-key", etag, ct: Ct));

        Assert.Single(results.OfType<PostFlowResult.Posted>());
        Assert.Equal(9, results.OfType<PostFlowResult.Replayed>().Count());
        Assert.Equal(3, await fx.CountAsync("StockMovements"));
        Assert.Equal(1, await fx.CountAsync("IdempotencyRecords"));
        Assert.Equal(5m, await fx.OnHandAsync(fx.Variants[0], StockLocationCode.Warehouse));
        await fx.AssertReconciledAsync();
    }

    [Fact]
    public async Task Parallel_posts_with_the_same_key_for_different_documents_give_one_success_and_KeyReused()
    {
        await using var fx = await Fixture.CreateAsync(2);
        var setup = fx.Services();
        var (docA, etagA) = await StockTestData.CreateDraftAsync(setup, fx.UserId, [(fx.Variants[0], StockLocationCode.Warehouse, 5m)], Ct);
        var (docB, etagB) = await StockTestData.CreateDraftAsync(setup, fx.UserId, [(fx.Variants[1], StockLocationCode.Warehouse, 6m)], Ct);

        var results = await InParallel(2, i => StockTestData.PostOpeningAsync(
            fx.Services(), fx.UserId, i == 0 ? docA.Id : docB.Id, "shared", i == 0 ? etagA : etagB, ct: Ct));

        Assert.Single(results.OfType<PostFlowResult.Posted>());
        Assert.Single(results.OfType<PostFlowResult.KeyReused>());
        Assert.Equal(1, await fx.CountAsync("StockMovements"));
        await fx.AssertReconciledAsync();
    }

    [Fact]
    public async Task Concurrent_posts_of_one_document_with_different_keys_and_the_same_If_Match_give_one_success_and_stale_versions()
    {
        await using var fx = await Fixture.CreateAsync(1);
        var setup = fx.Services();
        var (doc, etag) = await StockTestData.CreateDraftAsync(setup, fx.UserId, [(fx.Variants[0], StockLocationCode.Warehouse, 5m)], Ct);

        var results = await InParallel(6, i => StockTestData.PostOpeningAsync(fx.Services(), fx.UserId, doc.Id, "key-" + i, etag, ct: Ct));

        Assert.Single(results.OfType<PostFlowResult.Posted>());
        Assert.Equal(5, results.OfType<PostFlowResult.Stale>().Count()); // comparison happens under the document lock, against the current row
        Assert.Equal(1, await fx.CountAsync("StockMovements"));
        await fx.AssertReconciledAsync();
    }

    [Fact]
    public async Task Reverse_ordered_multi_variant_posts_in_parallel_never_deadlock()
    {
        const int rounds = 15;
        const int width = 20;
        await using var fx = await Fixture.CreateAsync(rounds * width);
        var deadlocks = 0;
        for (var round = 0; round < rounds; round++)
        {
            var v = fx.Variants.Skip(round * width).Take(width).ToArray();
            var ascending = v.Select((id, i) => Opening(fx, id, StockLocationCode.Warehouse, 1m + i, lineId: i + 1)).ToArray();
            var descending = v.Reverse().Select((id, i) => Opening(fx, id, StockLocationCode.ShelfArea, 2m + i, lineId: i + 1)).ToArray();

            var outcomes = await InParallel(2, async i =>
            {
                try
                {
                    return await RunLedger(fx.Services(), i == 0 ? ascending : descending);
                }
                catch (Exception ex) when (ex is SqlException { Number: 1205 } || ex.InnerException is SqlException { Number: 1205 })
                {
                    Interlocked.Increment(ref deadlocks);
                    throw;
                }
            });

            Assert.All(outcomes, o => Assert.IsType<LedgerPostResult.Posted>(o));
        }

        Assert.Equal(0, deadlocks);
        Assert.Equal(rounds * width * 2, await fx.CountAsync("StockMovements"));
        await fx.AssertReconciledAsync();
    }

    [Fact]
    public async Task Reverse_ordered_documents_posted_through_the_full_flow_never_deadlock()
    {
        await using var fx = await Fixture.CreateAsync(12);
        var setup = fx.Services();
        // Same variants, different locations, listed in opposite orders in the two documents.
        var (docA, etagA) = await StockTestData.CreateDraftAsync(setup, fx.UserId, fx.Variants.Select(v => (v, StockLocationCode.Warehouse, 3m)).ToArray(), Ct);
        var (docB, etagB) = await StockTestData.CreateDraftAsync(setup, fx.UserId, fx.Variants.Reverse().Select(v => (v, StockLocationCode.ShelfArea, 4m)).ToArray(), Ct);

        var results = await InParallel(2, i => StockTestData.PostOpeningAsync(
            fx.Services(), fx.UserId, i == 0 ? docA.Id : docB.Id, "k" + i, i == 0 ? etagA : etagB, ct: Ct));

        Assert.All(results, r => Assert.IsType<PostFlowResult.Posted>(r));
        Assert.Equal(24, await fx.CountAsync("StockMovements"));
        await fx.AssertReconciledAsync();
    }

    // ---------- failure and rollback ----------

    [Fact]
    public async Task A_failure_after_the_ledger_posted_rolls_back_everything_and_the_same_key_can_be_retried()
    {
        await using var fx = await Fixture.CreateAsync(2);
        var s = fx.Services();
        var (doc, etag) = await StockTestData.CreateDraftAsync(s, fx.UserId, [(fx.Variants[0], StockLocationCode.Warehouse, 5m), (fx.Variants[1], StockLocationCode.ShelfArea, 6m)], Ct);

        await Assert.ThrowsAsync<InvalidOperationException>(() => StockTestData.PostOpeningAsync(
            s, fx.UserId, doc.Id, "k", etag, afterLedger: _ => throw new InvalidOperationException("boom"), ct: Ct));

        Assert.Equal(0, await fx.CountAsync("StockMovements"));
        Assert.Equal(0, await fx.CountAsync("IdempotencyRecords"));
        Assert.Equal(0m, await fx.OnHandAsync(fx.Variants[0], StockLocationCode.Warehouse));
        Assert.Equal(1, await fx.CountAsync("OpeningBalances", "Status = 'DRAFT'"));
        await fx.AssertReconciledAsync();

        Assert.IsType<PostFlowResult.Posted>(await StockTestData.PostOpeningAsync(fx.Services(), fx.UserId, doc.Id, "k", etag, ct: Ct));
        Assert.Equal(2, await fx.CountAsync("StockMovements"));
        await fx.AssertReconciledAsync();
    }

    [Fact]
    public async Task A_failure_in_the_middle_of_a_large_post_leaves_nothing_behind_after_the_caller_rolls_back()
    {
        await using var fx = await Fixture.CreateAsync(130);
        var s = fx.Services();

        // 120 valid openings (three batches of 50) followed by an outgoing leg that cannot be covered: the failure comes AFTER earlier
        // batches were written inside the transaction, so this proves the rollback undoes them.
        var movements = fx.Variants.Take(120).Select((v, i) => Opening(fx, v, StockLocationCode.Warehouse, 1m, lineId: i + 1)).ToList();
        movements.Add(Raw(fx, fx.Variants[125], StockLocationCode.Warehouse, StockLocationCode.ShelfArea, 1m));

        var result = await RunLedger(s, movements);

        var insufficient = Assert.IsType<LedgerPostResult.InsufficientStock>(result);
        Assert.Equal(fx.Variants[125], insufficient.VariantId);
        Assert.Equal(StockLocationCode.Warehouse, insufficient.Location);
        Assert.Equal(0, await fx.CountAsync("StockMovements"));
        Assert.Equal(0, await fx.CountAsync("StockBalances", "OnHand <> 0"));
        await fx.AssertReconciledAsync();
    }

    [Fact]
    public async Task Outgoing_legs_are_conditional_on_available_quantity_not_on_OnHand()
    {
        await using var fx = await Fixture.CreateAsync(1);
        var v = fx.Variants[0];
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE dbo.StockBalances SET OnHand = 10, Reserved = 8 WHERE VariantId = {v} AND LocationId = 2", Ct);

        // Available = 2: moving 3 is refused although OnHand is 10.
        var result = await RunLedger(fx.Services(), [Raw(fx, v, StockLocationCode.Warehouse, StockLocationCode.ShelfArea, 3m)]);
        Assert.IsType<LedgerPostResult.InsufficientStock>(result);
        Assert.Equal(10m, await fx.OnHandAsync(v, StockLocationCode.Warehouse));
        Assert.Equal(0, await fx.CountAsync("StockMovements"));
    }

    [Fact]
    public async Task Incoming_overflow_and_missing_balance_rows_are_reported_not_thrown_as_sql_errors()
    {
        await using var fx = await Fixture.CreateAsync(2);
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString,
            $"UPDATE dbo.StockBalances SET OnHand = 999999999999999.000 WHERE VariantId = {fx.Variants[0]} AND LocationId = 2", Ct);

        var overflow = await RunLedger(fx.Services(), [Opening(fx, fx.Variants[0], StockLocationCode.Warehouse, 5m)]);
        var invalid = Assert.IsType<LedgerPostResult.Invalid>(overflow);
        Assert.Equal(StockErrorCodes.QuantityOverflow, invalid.Error.Code);

        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"DELETE FROM dbo.StockBalances WHERE VariantId = {fx.Variants[1]} AND LocationId = 1", Ct);
        var noRow = await RunLedger(fx.Services(), [Opening(fx, fx.Variants[1], StockLocationCode.ShelfArea, 5m)]);
        Assert.Equal(StockErrorCodes.BalanceInvariantViolation, Assert.IsType<LedgerPostResult.Invalid>(noRow).Error.Code);

        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"DELETE FROM dbo.StockBalances WHERE VariantId = {fx.Variants[1]} AND LocationId = 2", Ct);
        var noLockRow = await RunLedger(fx.Services(), [Opening(fx, fx.Variants[1], StockLocationCode.Warehouse, 5m)]);
        Assert.Equal(StockErrorCodes.BalanceInvariantViolation, Assert.IsType<LedgerPostResult.Invalid>(noLockRow).Error.Code);
        Assert.Equal(0, await fx.CountAsync("StockMovements"));
    }

    [Fact]
    public async Task OPENING_uniqueness_is_reported_for_committed_and_in_call_duplicates_without_writing_anything()
    {
        await using var fx = await Fixture.CreateAsync(2);
        var v = fx.Variants;
        Assert.IsType<LedgerPostResult.Posted>(await RunLedger(fx.Services(), [Opening(fx, v[0], StockLocationCode.Warehouse, 5m)]));

        var committed = Assert.IsType<LedgerPostResult.OpeningAlreadyExists>(await RunLedger(fx.Services(),
            [Opening(fx, v[1], StockLocationCode.Warehouse, 1m, 1), Opening(fx, v[0], StockLocationCode.Warehouse, 9m, 2)]));
        Assert.Equal(v[0], committed.VariantId);
        Assert.Equal(StockLocationCode.Warehouse, committed.Location);

        var inCall = Assert.IsType<LedgerPostResult.OpeningAlreadyExists>(await RunLedger(fx.Services(),
            [Opening(fx, v[1], StockLocationCode.ShelfArea, 1m, 1), Opening(fx, v[1], StockLocationCode.ShelfArea, 2m, 2)]));
        Assert.Equal(v[1], inCall.VariantId);
        Assert.Equal(StockLocationCode.ShelfArea, inCall.Location);

        // Same variant at the OTHER location is allowed.
        Assert.IsType<LedgerPostResult.Posted>(await RunLedger(fx.Services(), [Opening(fx, v[0], StockLocationCode.ShelfArea, 2m)]));
        Assert.Equal(2, await fx.CountAsync("StockMovements"));
        await fx.AssertReconciledAsync();
    }

    [Fact]
    public async Task OPENING_precheck_reports_every_conflicting_target_in_movement_order_and_the_first_one_as_before()
    {
        await using var fx = await Fixture.CreateAsync(4);
        var v = fx.Variants;
        Assert.IsType<LedgerPostResult.Posted>(await RunLedger(fx.Services(),
            [Opening(fx, v[0], StockLocationCode.Warehouse, 5m, 1), Opening(fx, v[2], StockLocationCode.ShelfArea, 5m, 2), Opening(fx, v[3], StockLocationCode.Warehouse, 5m, 3)]));

        var result = Assert.IsType<LedgerPostResult.OpeningAlreadyExists>(await RunLedger(fx.Services(),
        [
            Opening(fx, v[0], StockLocationCode.Warehouse, 1m, 1),   // conflict
            Opening(fx, v[1], StockLocationCode.Warehouse, 1m, 2),   // free
            Opening(fx, v[2], StockLocationCode.ShelfArea, 1m, 3),   // conflict
            Opening(fx, v[2], StockLocationCode.Warehouse, 1m, 4),   // free: same variant, other location
            Opening(fx, v[3], StockLocationCode.Warehouse, 1m, 5),   // conflict
        ]));

        Assert.Equal((v[0], StockLocationCode.Warehouse), (result.VariantId, result.Location));
        Assert.Equal(
            [new OpeningConflict(v[0], StockLocationCode.Warehouse), new OpeningConflict(v[2], StockLocationCode.ShelfArea), new OpeningConflict(v[3], StockLocationCode.Warehouse)],
            result.Conflicts);
        Assert.Equal(3, await fx.CountAsync("StockMovements")); // nothing of the refused call was written
    }

    [Fact]
    public async Task A_unique_index_violation_raised_by_a_writer_that_bypassed_the_lock_is_mapped_to_OpeningAlreadyExists()
    {
        await using var fx = await Fixture.CreateAsync(2);
        var s = fx.Services();
        var v = fx.Variants[1];
        s.Ledger.AfterPrecheckForTests = async ct =>
        {
            // Simulates a rogue writer committing the same OPENING after our pre-check (the lock protocol makes this impossible for
            // ledger callers; the filtered unique index is the backstop).
            await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString,
                "INSERT INTO dbo.StockMovements (MovementType, VariantId, FromLocationId, ToLocationId, Quantity, CreatedByUserId, OccurredAt, ReferenceId, ReferenceLineId, ReferenceType) " +
                $"VALUES ('OPENING', {v}, 4, 2, 1, '{fx.UserId}', SYSDATETIMEOFFSET() AT TIME ZONE 'UTC', 99, 99, 'OPENING_BALANCE')", ct);
        };

        var result = await RunLedger(s, [Opening(fx, fx.Variants[0], StockLocationCode.Warehouse, 5m, 1), Opening(fx, v, StockLocationCode.Warehouse, 7m, 2)]);

        var exists = Assert.IsType<LedgerPostResult.OpeningAlreadyExists>(result);
        Assert.Equal(v, exists.VariantId);
        Assert.Equal(StockLocationCode.Warehouse, exists.Location);
        Assert.Equal([new OpeningConflict(v, StockLocationCode.Warehouse)], exists.Conflicts); // the backstop reports the one violation
        Assert.Equal(1, await fx.CountAsync("StockMovements")); // only the rogue row survived; ours rolled back
        Assert.Equal(0m, await fx.OnHandAsync(fx.Variants[0], StockLocationCode.Warehouse));
    }

    [Fact]
    public async Task Ledger_guards_its_contract_arguments()
    {
        await using var fx = await Fixture.CreateAsync(1);
        var s = fx.Services();
        var movement = Opening(fx, fx.Variants[0], StockLocationCode.Warehouse, 1m);

        await Assert.ThrowsAsync<ArgumentException>(() => s.Ledger.PostAsync([], Ct));
        await Assert.ThrowsAsync<ArgumentNullException>(() => s.Ledger.PostAsync(null!, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Ledger.PostAsync([movement], Ct)); // no caller transaction
        Assert.Equal(0, await fx.CountAsync("StockMovements"));
    }

    // ---------- transient fault ----------

    [Fact]
    public async Task A_transient_fault_after_the_ledger_posted_is_retried_without_duplicating_any_effect()
    {
        await using var fx = await Fixture.CreateAsync(2);
        await using var ctx = fx.Db.CreateContextWithRetry([50000]);
        var s = new StockTestServices(ctx);
        var (doc, etag) = await StockTestData.CreateDraftAsync(s, fx.UserId, [(fx.Variants[0], StockLocationCode.Warehouse, 5m), (fx.Variants[1], StockLocationCode.ShelfArea, 6m)], Ct);

        var attempts = 0;
        var result = await StockTestData.PostOpeningAsync(s, fx.UserId, doc.Id, "retry-key", etag, afterLedger: async ct =>
        {
            attempts++;
            if (attempts == 1)
            {
                await ctx.Database.ExecuteSqlRawAsync("THROW 50000, 'injected transient fault', 1;", ct);
            }
        }, ct: Ct);

        Assert.IsType<PostFlowResult.Posted>(result);
        Assert.Equal(2, attempts);
        Assert.Equal(2, await fx.CountAsync("StockMovements"));
        Assert.Equal(1, await fx.CountAsync("IdempotencyRecords"));
        Assert.Equal(5m, await fx.OnHandAsync(fx.Variants[0], StockLocationCode.Warehouse));
        Assert.Equal(6m, await fx.OnHandAsync(fx.Variants[1], StockLocationCode.ShelfArea));
        await fx.AssertReconciledAsync();
    }

    // ---------- RCSI ----------

    [Fact]
    public async Task Reads_are_not_blocked_by_an_open_post_that_holds_write_locks_and_see_only_committed_data()
    {
        await using var fx = await Fixture.CreateAsync(2);
        var s = fx.Services();
        var (doc, etag) = await StockTestData.CreateDraftAsync(s, fx.UserId, [(fx.Variants[0], StockLocationCode.Warehouse, 5m), (fx.Variants[1], StockLocationCode.ShelfArea, 6m)], Ct);

        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var writer = fx.Services();
        var post = Task.Run(() => StockTestData.PostOpeningAsync(writer, fx.UserId, doc.Id, "k", etag, afterLedger: async _ =>
        {
            reached.SetResult();
            await release.Task;
        }, ct: Ct), Ct);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // Proof that the write locks really are held: an UPDLOCK read from another session cannot get them.
        var blocked = await Assert.ThrowsAsync<SqlException>(() => StockDbChecks.ExecuteAsync(fx.Db.ConnectionString,
            $"SET LOCK_TIMEOUT 300; SELECT OnHand FROM dbo.StockBalances WITH (UPDLOCK) WHERE VariantId = {fx.Variants[0]} AND LocationId = 2", Ct));
        Assert.Equal(1222, blocked.Number);

        // The snapshot reads complete immediately and show the committed (pre-post) state.
        var reader = fx.Services();
        var sw = Stopwatch.StartNew();
        var stock = await reader.Reads.GetVariantStockAsync(fx.Variants[0], Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var page = await reader.Reads.GetBalancesAsync(new StockBalanceQuery(), Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var movements = await reader.Reads.GetMovementsAsync(new StockMovementQuery(), Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var detail = await reader.Reads.GetOpeningBalanceAsync(doc.Id, Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        var list = await reader.Reads.ListOpeningBalancesAsync(new OpeningBalanceListQuery(), Ct).WaitAsync(TimeSpan.FromSeconds(5), Ct);
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(20), $"reads took {sw.Elapsed}"); // each read is already bounded by 5 s above; this only catches lock waiting

        Assert.Equal(Quantity.Zero, stock!.Warehouse.OnHand);
        Assert.All(page.Items, i => Assert.Equal(Quantity.Zero, i.Stock.Total));
        Assert.Empty(movements.Items);
        Assert.Equal(OpeningBalanceStatus.Draft, detail!.Status);
        Assert.Equal(etag.Value, detail.ETag.Value);
        Assert.Equal(OpeningBalanceStatus.Draft, Assert.Single(list.Items).Status);

        release.SetResult();
        Assert.IsType<PostFlowResult.Posted>(await post.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(5m, (await fx.Services().Reads.GetVariantStockAsync(fx.Variants[0], Ct))!.Warehouse.OnHand.Value);
        await fx.AssertReconciledAsync();
    }

    // ---------- large documents ----------

    [Fact]
    public async Task A_1000_line_post_completes_without_lock_escalation_and_reconciles()
    {
        await using var fx = await Fixture.CreateAsync(1000);
        var s = fx.Services();
        var (doc, etag) = await StockTestData.CreateDraftAsync(s, fx.UserId, fx.Variants.Select(v => (v, StockLocationCode.Warehouse, 3m)).ToArray(), Ct);
        Assert.Equal(1000, doc.Lines.Count);

        string? lockSummary = null;
        var sw = Stopwatch.StartNew();
        var result = await StockTestData.PostOpeningAsync(s, fx.UserId, doc.Id, "big", etag, afterLedger: async ct =>
        {
            lockSummary = await LockSummaryAsync(s.Db, ct);
        }, ct: Ct);
        sw.Stop();

        Assert.IsType<PostFlowResult.Posted>(result);
        Assert.Equal(1000, await fx.CountAsync("StockMovements"));
        Assert.Equal(1000, await fx.CountAsync("StockBalances", "LocationId = 2 AND OnHand = 3"));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), $"1000-line post took {sw.Elapsed}");

        // Row/key locks only: no table-level S/X/U lock on the stock tables (that would mean escalation).
        Assert.NotNull(lockSummary);
        TestContext.Current.SendDiagnosticMessage($"1000-line post: {sw.ElapsedMilliseconds} ms; locks held at commit time: {lockSummary}");
        Assert.DoesNotContain("OBJECT|X|", lockSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("OBJECT|S|", lockSummary, StringComparison.Ordinal);
        Assert.DoesNotContain("OBJECT|U|", lockSummary, StringComparison.Ordinal);
        await fx.AssertReconciledAsync();
    }

    private static async Task<string> LockSummaryAsync(YapiMarketDbContext db, CancellationToken ct)
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        await using var command = connection.CreateCommand();
        command.Transaction = (SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        command.CommandText =
            "SELECT resource_type, request_mode, COUNT(*) FROM sys.dm_tran_locks WHERE request_session_id = @@SPID AND resource_database_id = DB_ID() " +
            "GROUP BY resource_type, request_mode ORDER BY resource_type, request_mode";
        var parts = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            parts.Add($"{reader.GetString(0)}|{reader.GetString(1)}|{reader.GetInt32(2)}");
        }

        return string.Join("; ", parts) + "; ";
    }
}
