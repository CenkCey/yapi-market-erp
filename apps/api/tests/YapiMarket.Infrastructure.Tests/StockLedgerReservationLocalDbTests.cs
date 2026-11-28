using Microsoft.Data.SqlClient;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// ADR-049 amendment 2 at the ledger on LocalDB: <c>ReserveAsync</c> / <c>ReleaseAsync</c> are conditional UPDATEs (never negative available, never more released than
/// reserved), and the TRANSFER_DISPATCH leg consumes the reservation (<c>OnHand -= q, Reserved -= q WHERE Reserved &gt;= q</c>). Reconciliation holds after each scenario.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class StockLedgerReservationLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Quantity Q(decimal v) => Quantity.From(v);

    private sealed class World : IAsyncDisposable
    {
        private readonly List<YapiMarketDbContext> _contexts = [];

        public required LocalDbTestDatabase Db { get; init; }
        public required Guid UserId { get; init; }
        public required int Variant { get; init; }

        public static async Task<World> CreateAsync(decimal warehouse)
        {
            var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
            await using (var ctx = db.CreateContext())
            {
                var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
                var variant = (await StockTestData.AddVariantsAsync(ctx, 1, false, ct: Ct))[0];
                var world = new World { Db = db, UserId = user.Id, Variant = variant };
                var opening = StockMovement.CreateOpening(variant, StockLocationCode.Warehouse, Q(warehouse),
                    new MovementReference(MovementReferenceType.OpeningBalance, 1, 1), user.Id, DateTimeOffset.UtcNow).Value;
                var result = await world.RunAsync(s => s.Ledger.PostAsync([opening], Ct));
                Assert.IsType<LedgerPostResult.Posted>(result);
                return world;
            }
        }

        public async Task<T> RunAsync<T>(Func<StockTestServices, Task<T>> work, Func<T, bool>? commitWhen = null)
        {
            var ctx = Db.CreateContext();
            lock (_contexts) _contexts.Add(ctx);
            var s = new StockTestServices(ctx, null);
            return await s.Runner.ExecuteAsync(async _ =>
            {
                var result = await work(s);
                var commit = commitWhen is null ? result is LedgerPostResult.Posted || (result is bool ok && ok) : commitWhen(result);
                return commit ? TransactionOutcome<T>.CommitWith(result) : TransactionOutcome<T>.RollbackWith(result);
            }, Ct);
        }

        public Task<bool> ReserveAsync(decimal q) => RunAsync(s => s.Ledger.ReserveAsync(Variant, Q(q), Ct));

        public Task<bool> ReleaseAsync(decimal q) => RunAsync(s => s.Ledger.ReleaseAsync(Variant, Q(q), Ct));

        public Task<LedgerPostResult> DispatchAsync(decimal q, long shipmentId)
        {
            var movement = StockMovement.CreateTransferDispatch(Variant, Q(q), shipmentId, UserId, DateTimeOffset.UtcNow).Value;
            return RunAsync(s => s.Ledger.PostAsync([movement], Ct));
        }

        public Task<decimal> BalanceAsync(StockLocationCode location, string column = "OnHand") =>
            StockDbChecks.ScalarAsync<decimal>(Db.ConnectionString,
                $"SELECT {column} FROM dbo.StockBalances WHERE VariantId = {Variant} AND LocationId = {StockLocationIds.ToId(location)}", Ct);

        public async Task AssertReconciledAsync()
        {
            Assert.Empty(await StockDbChecks.ReconcileAsync(Db.ConnectionString, Ct));
            Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(Db.ConnectionString, "SELECT COUNT(*) FROM dbo.StockBalances WHERE OnHand < 0 OR Reserved < 0 OR Reserved > OnHand", Ct));
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var ctx in _contexts) await ctx.DisposeAsync();
            await Db.DisposeAsync();
        }
    }

    [Fact]
    public async Task Reserve_stays_within_available_and_a_refused_reservation_changes_nothing()
    {
        await using var w = await World.CreateAsync(10m);

        Assert.True(await w.ReserveAsync(6m));
        Assert.False(await w.ReserveAsync(4.001m)); // available is 4.000
        Assert.True(await w.ReserveAsync(4m));
        Assert.False(await w.ReserveAsync(0.001m)); // nothing left

        Assert.Equal((10m, 10m), (await w.BalanceAsync(StockLocationCode.Warehouse), await w.BalanceAsync(StockLocationCode.Warehouse, "Reserved")));
        await w.AssertReconciledAsync();
    }

    [Fact]
    public async Task Release_cannot_exceed_the_reservation_and_writes_no_movement()
    {
        await using var w = await World.CreateAsync(10m);
        Assert.True(await w.ReserveAsync(6m));
        var movements = await StockDbChecks.ScalarAsync<int>(w.Db.ConnectionString, "SELECT COUNT(*) FROM dbo.StockMovements", Ct);

        Assert.False(await w.ReleaseAsync(6.001m));
        Assert.True(await w.ReleaseAsync(2.5m));

        Assert.Equal(3.5m, await w.BalanceAsync(StockLocationCode.Warehouse, "Reserved"));
        Assert.Equal(10m, await w.BalanceAsync(StockLocationCode.Warehouse));
        Assert.Equal(movements, await StockDbChecks.ScalarAsync<int>(w.Db.ConnectionString, "SELECT COUNT(*) FROM dbo.StockMovements", Ct)); // reserve and release are not movements
        await w.AssertReconciledAsync();
    }

    [Fact]
    public async Task A_refused_reserve_marks_the_transaction_so_the_runner_cannot_commit_it()
    {
        await using var w = await World.CreateAsync(5m);

        // a caller that wrongly tries to commit after a refusal: the runner turns it into a rollback (LedgerRequiresRollback)
        var committed = await Record.ExceptionAsync(() => w.RunAsync(s => s.Ledger.ReserveAsync(w.Variant, Q(9m), Ct), commitWhen: _ => true));

        Assert.NotNull(committed);
        Assert.Equal(0m, await w.BalanceAsync(StockLocationCode.Warehouse, "Reserved"));
    }

    [Fact]
    public async Task Dispatch_consumes_the_reservation_moves_stock_to_transit_and_keeps_the_projected_total()
    {
        await using var w = await World.CreateAsync(10m);
        Assert.True(await w.ReserveAsync(6m));

        var posted = await w.DispatchAsync(4m, shipmentId: 101);

        Assert.IsType<LedgerPostResult.Posted>(posted);
        Assert.Equal((6m, 2m, 4m), (await w.BalanceAsync(StockLocationCode.Warehouse), await w.BalanceAsync(StockLocationCode.Warehouse, "Reserved"), await w.BalanceAsync(StockLocationCode.Transit)));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(w.Db.ConnectionString,
            "SELECT COUNT(*) FROM dbo.StockMovements WHERE MovementType = 'TRANSFER_DISPATCH' AND ReferenceType = 'REPLENISHMENT_SHIPMENT' AND ReferenceId = 101 AND ReferenceLineId IS NULL", Ct));
        await w.AssertReconciledAsync();
    }

    [Fact]
    public async Task Dispatch_above_the_reservation_is_refused_even_when_stock_is_free_and_nothing_is_written()
    {
        await using var w = await World.CreateAsync(10m); // 10 on hand, only 6 reserved: 4 are free but not this request's

        Assert.True(await w.ReserveAsync(6m));
        var refused = await w.DispatchAsync(7m, shipmentId: 102);
        var noReservation = await w.ReleaseAsync(6m) ? await w.DispatchAsync(1m, shipmentId: 103) : null;

        Assert.IsType<LedgerPostResult.InsufficientStock>(refused);
        Assert.IsType<LedgerPostResult.InsufficientStock>(noReservation);
        Assert.Equal((10m, 0m, 0m), (await w.BalanceAsync(StockLocationCode.Warehouse), await w.BalanceAsync(StockLocationCode.Warehouse, "Reserved"), await w.BalanceAsync(StockLocationCode.Transit)));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(w.Db.ConnectionString, "SELECT COUNT(*) FROM dbo.StockMovements WHERE MovementType = 'TRANSFER_DISPATCH'", Ct));
        await w.AssertReconciledAsync();
    }

    [Fact]
    public async Task One_shipment_has_at_most_one_dispatch_the_unique_index_is_the_backstop()
    {
        await using var w = await World.CreateAsync(10m);
        Assert.True(await w.ReserveAsync(6m));
        Assert.IsType<LedgerPostResult.Posted>(await w.DispatchAsync(2m, shipmentId: 200));

        var second = await Record.ExceptionAsync(() => w.DispatchAsync(2m, shipmentId: 200));

        Assert.IsType<SqlException>(second is Microsoft.EntityFrameworkCore.DbUpdateException ? second.InnerException : second);
        Assert.Equal((8m, 4m, 2m), (await w.BalanceAsync(StockLocationCode.Warehouse), await w.BalanceAsync(StockLocationCode.Warehouse, "Reserved"), await w.BalanceAsync(StockLocationCode.Transit)));
        await w.AssertReconciledAsync();
    }

    [Fact]
    public async Task Parallel_reserves_never_exceed_available()
    {
        await using var w = await World.CreateAsync(10m);

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => w.ReserveAsync(3m), Ct)));

        Assert.Equal(3, results.Count(r => r)); // 3 x 3 = 9 <= 10, a fourth would be 12
        Assert.Equal(9m, await w.BalanceAsync(StockLocationCode.Warehouse, "Reserved"));
        await w.AssertReconciledAsync();
    }
}
