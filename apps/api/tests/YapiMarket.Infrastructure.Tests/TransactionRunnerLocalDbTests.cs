using System.Data.Common;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// EfTransactionRunner semantics on LocalDB (ADR-042, S3-B): nesting refused, tracker cleared after rollback/failure, commit refused after a
/// non-Posted ledger result, busy mapping (lock timeout 1222, exhausted deadlock retries 1205), ambiguous commit followed by replay,
/// a real deadlock retried to exactly one movement set per document, and the idempotency applock timeout returning Busy.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class TransactionRunnerLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class Fixture : IAsyncDisposable
    {
        public required LocalDbTestDatabase Db { get; init; }
        public required Guid UserId { get; init; }
        public required int[] Variants { get; init; }

        public static async Task<Fixture> CreateAsync(int variants)
        {
            var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
            try
            {
                await using var ctx = db.CreateContext();
                var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
                return new Fixture { Db = db, UserId = user.Id, Variants = await StockTestData.AddVariantsAsync(ctx, variants, ct: Ct) };
            }
            catch
            {
                await db.DisposeAsync();
                throw;
            }
        }

        public async Task<(long Id, EntityTag ETag)> DraftAsync(params (int Variant, StockLocationCode Location, decimal Quantity)[] lines)
        {
            await using var ctx = Db.CreateContext();
            var (doc, etag) = await StockTestData.CreateDraftAsync(new StockTestServices(ctx), UserId, lines, Ct);
            return (doc.Id, etag);
        }

        public Task<int> CountAsync(string table, string where = "1 = 1") =>
            StockDbChecks.ScalarAsync<int>(Db.ConnectionString, $"SELECT COUNT(*) FROM dbo.{table} WHERE {where}", Ct);

        public async Task AssertReconciledAsync()
        {
            Assert.Empty(await StockDbChecks.ReconcileAsync(Db.ConnectionString, Ct));
            await using var ctx = Db.CreateContext();
            Assert.Empty(await StockIntegrityChecks.ReconcileAsync(ctx, Ct));
            Assert.Equal(0, await StockIntegrityChecks.CountVariantsMissingBalanceRowsAsync(ctx, Ct));
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private static TransactionOutcome<int> Commit(int v = 1) => TransactionOutcome<int>.CommitWith(v);

    [Fact]
    public async Task Every_attempt_sets_the_lock_timeout_on_its_connection()
    {
        await using var fx = await Fixture.CreateAsync(1);
        await using var ctx = fx.Db.CreateContext();
        var seen = new List<int>();

        await new EfTransactionRunner(ctx).ExecuteAsync(async ct =>
        {
            seen.Add(await ctx.Database.SqlQueryRaw<int>("SELECT @@LOCK_TIMEOUT AS [Value]").SingleAsync(ct));
            return Commit();
        }, Ct);

        Assert.Equal([EfTransactionRunner.LockTimeoutMilliseconds], seen);
    }

    [Fact]
    public async Task Nesting_is_refused_both_from_inside_the_work_and_over_a_caller_owned_transaction()
    {
        await using var fx = await Fixture.CreateAsync(1);
        await using var ctx = fx.Db.CreateContext();
        var runner = new EfTransactionRunner(ctx);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.ExecuteAsync(async ct => TransactionOutcome<int>.CommitWith(await runner.ExecuteAsync(_ => Task.FromResult(Commit()), ct)), Ct));
        Assert.Null(ctx.Database.CurrentTransaction);

        await using var own = await ctx.Database.BeginTransactionAsync(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.ExecuteAsync(_ => Task.FromResult(Commit()), Ct));
    }

    [Fact]
    public async Task Tracker_is_cleared_after_a_rollback_so_a_later_SaveChanges_cannot_persist_the_rolled_back_document()
    {
        await using var fx = await Fixture.CreateAsync(1);
        var (id, _) = await fx.DraftAsync((fx.Variants[0], StockLocationCode.Warehouse, 5m));
        await using var ctx = fx.Db.CreateContext();
        var s = new StockTestServices(ctx);

        var outcome = await s.Runner.ExecuteAsync(async ct =>
        {
            var versioned = (await s.Repository.GetForUpdateAsync(id, ct))!;
            Assert.True(versioned.Document.Post(fx.UserId, DateTimeOffset.UtcNow).IsSuccess); // tracked entity is POSTED in memory now
            Assert.NotEmpty(ctx.ChangeTracker.Entries());
            return TransactionOutcome<string>.RollbackWith("rolled back");
        }, Ct);

        Assert.Equal("rolled back", outcome);
        Assert.Empty(ctx.ChangeTracker.Entries());
        await ctx.SaveChangesAsync(Ct); // nothing left to save
        Assert.Equal(1, await fx.CountAsync("OpeningBalances", "Status = 'DRAFT'"));
        Assert.Equal(0, await fx.CountAsync("StockMovements"));
    }

    [Fact]
    public async Task Tracker_is_cleared_after_a_failure_and_the_exception_reaches_the_caller()
    {
        await using var fx = await Fixture.CreateAsync(1);
        var (id, _) = await fx.DraftAsync((fx.Variants[0], StockLocationCode.Warehouse, 5m));
        await using var ctx = fx.Db.CreateContext();
        var s = new StockTestServices(ctx);

        await Assert.ThrowsAsync<ArgumentException>(() => s.Runner.ExecuteAsync<int>(async ct =>
        {
            var versioned = (await s.Repository.GetForUpdateAsync(id, ct))!;
            versioned.Document.Post(fx.UserId, DateTimeOffset.UtcNow);
            throw new ArgumentException("boom");
        }, Ct));

        Assert.Empty(ctx.ChangeTracker.Entries());
        Assert.Null(ctx.Database.CurrentTransaction);
        Assert.Equal(1, await fx.CountAsync("OpeningBalances", "Status = 'DRAFT'"));
    }

    [Fact]
    public async Task Commit_is_refused_and_rolled_back_when_the_ledger_result_was_not_Posted()
    {
        await using var fx = await Fixture.CreateAsync(1);
        var (first, _) = await fx.DraftAsync((fx.Variants[0], StockLocationCode.Warehouse, 5m));
        var (second, _) = await fx.DraftAsync((fx.Variants[0], StockLocationCode.Warehouse, 7m));
        await using var ctx = fx.Db.CreateContext();
        var s = new StockTestServices(ctx);
        Assert.IsType<PostFlowResult.Posted>(await StockTestData.PostOpeningAsync(s, fx.UserId, first, "k1", ct: Ct));

        // The second draft opens the same variant x location: the ledger answers OpeningAlreadyExists. A buggy handler commits anyway.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => s.Runner.ExecuteAsync(async ct =>
        {
            var versioned = (await s.Repository.GetForUpdateAsync(second, ct))!;
            var movements = versioned.Document.Post(fx.UserId, DateTimeOffset.UtcNow).Value;
            Assert.IsType<LedgerPostResult.OpeningAlreadyExists>(await s.Ledger.PostAsync(movements, ct));
            return Commit();
        }, Ct));

        Assert.Contains("Commit refused", ex.Message, StringComparison.Ordinal);
        Assert.Empty(ctx.ChangeTracker.Entries());
        Assert.Equal(1, await fx.CountAsync("StockMovements"));
        Assert.Equal(5m, await StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT OnHand FROM dbo.StockBalances WHERE VariantId = {fx.Variants[0]} AND LocationId = 2", Ct));
        Assert.Equal(1, await fx.CountAsync("OpeningBalances", "Status = 'DRAFT'"));
        await fx.AssertReconciledAsync();
    }

    [Fact]
    public async Task A_held_document_lock_becomes_ServiceBusyException_after_the_lock_timeout_and_writes_nothing()
    {
        await using var fx = await Fixture.CreateAsync(1);
        var (id, etag) = await fx.DraftAsync((fx.Variants[0], StockLocationCode.Warehouse, 5m));

        await using var holderConnection = new SqlConnection(fx.Db.ConnectionString);
        await holderConnection.OpenAsync(Ct);
        await using var holderTx = (SqlTransaction)await holderConnection.BeginTransactionAsync(Ct);
        await using (var hold = holderConnection.CreateCommand())
        {
            hold.Transaction = holderTx;
            hold.CommandText = $"SELECT OpeningBalanceId FROM dbo.OpeningBalances WITH (UPDLOCK, ROWLOCK) WHERE OpeningBalanceId = {id}";
            await hold.ExecuteScalarAsync(Ct);
        }

        // Retrying strategy on purpose: error 1222 must NOT be retried by it.
        await using var ctx = fx.Db.CreateContextWithRetry([]);
        var s = new StockTestServices(ctx);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var busy = await Assert.ThrowsAsync<ServiceBusyException>(() => StockTestData.PostOpeningAsync(s, fx.UserId, id, "busy-key", etag, ct: Ct));
        sw.Stop();

        Assert.Equal(1222, Assert.IsType<SqlException>(busy.InnerException).Number);
        Assert.InRange(sw.Elapsed, TimeSpan.FromSeconds(3.5), TimeSpan.FromSeconds(14)); // one ~5 s lock timeout (plus LocalDB load slack), not several (>= 10 s of waits plus the first)
        Assert.Empty(ctx.ChangeTracker.Entries());
        Assert.Null(ctx.Database.CurrentTransaction);

        await holderTx.RollbackAsync(Ct);
        Assert.Equal(0, await fx.CountAsync("StockMovements"));
        Assert.Equal(0, await fx.CountAsync("IdempotencyRecords"));
        Assert.IsType<PostFlowResult.Posted>(await StockTestData.PostOpeningAsync(s, fx.UserId, id, "busy-key", etag, ct: Ct)); // same key works afterwards
        await fx.AssertReconciledAsync();
    }

    [Fact]
    public async Task Exhausted_deadlock_retries_become_ServiceBusyException_and_leave_nothing_behind()
    {
        await using var fx = await Fixture.CreateAsync(1);
        var options = new DbContextOptionsBuilder<YapiMarketDbContext>()
            .UseSqlServer(fx.Db.ConnectionString, sql => sql.EnableRetryOnFailure(2, TimeSpan.FromMilliseconds(20), null))
            .Options;
        await using var ctx = new YapiMarketDbContext(options);
        var runner = new EfTransactionRunner(ctx);
        var attempts = 0;

        var busy = await Assert.ThrowsAsync<ServiceBusyException>(() => runner.ExecuteAsync<int>(_ =>
        {
            attempts++;
            throw SqlExceptionFactory.Create(1205);
        }, Ct));

        Assert.Equal(3, attempts); // first run + 2 retries
        Assert.IsType<RetryLimitExceededException>(busy.InnerException);
        Assert.Empty(ctx.ChangeTracker.Entries());
        Assert.Null(ctx.Database.CurrentTransaction);
    }

    [Fact]
    public async Task A_real_deadlock_victim_is_retried_and_both_documents_end_with_exactly_one_movement_set()
    {
        await using var fx = await Fixture.CreateAsync(2);
        var (docA, tagA) = await fx.DraftAsync((fx.Variants[0], StockLocationCode.Warehouse, 5m));
        var (docB, tagB) = await fx.DraftAsync((fx.Variants[1], StockLocationCode.ShelfArea, 6m));

        await using var ctx1 = fx.Db.CreateContextWithRetry([]);
        await using var ctx2 = fx.Db.CreateContextWithRetry([]);
        var s1 = new StockTestServices(ctx1);
        var s2 = new StockTestServices(ctx2);
        using var bothHoldFirst = new CountdownEvent(2);
        var attempts = 0;

        // Opposite lock order on two DOCUMENT rows (the pattern the S3 lock rules forbid) forces a genuine 1205 on the first attempt.
        async Task<TransactionOutcome<int>> Work(StockTestServices s, long first, long second, int who, CancellationToken ct)
        {
            await s.Repository.GetForUpdateAsync(first, ct);
            if (Interlocked.Increment(ref attempts) <= 2)
            {
                bothHoldFirst.Signal();
                bothHoldFirst.Wait(TimeSpan.FromSeconds(20), ct);
            }

            await s.Repository.GetForUpdateAsync(second, ct);
            return Commit(who);
        }

        var t1 = Task.Run(() => s1.Runner.ExecuteAsync(ct => Work(s1, docA, docB, 1, ct), Ct), Ct);
        var t2 = Task.Run(() => s2.Runner.ExecuteAsync(ct => Work(s2, docB, docA, 2, ct), Ct), Ct);
        await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(60), Ct);
        Assert.True(attempts >= 3, "one side must have been the deadlock victim and must have retried");

        // The posts themselves on retrying runners: one effect each.
        await using var ctx3 = fx.Db.CreateContextWithRetry([]);
        await using var ctx4 = fx.Db.CreateContextWithRetry([]);
        var p3 = Task.Run(() => StockTestData.PostOpeningAsync(new StockTestServices(ctx3), fx.UserId, docA, "ka", tagA, ct: Ct), Ct);
        var p4 = Task.Run(() => StockTestData.PostOpeningAsync(new StockTestServices(ctx4), fx.UserId, docB, "kb", tagB, ct: Ct), Ct);
        Assert.All(await Task.WhenAll(p3, p4), r => Assert.IsType<PostFlowResult.Posted>(r));
        Assert.Equal(2, await fx.CountAsync("StockMovements"));
        await fx.AssertReconciledAsync();
    }

    /// <summary>Throws a transient TimeoutException once AFTER the real COMMIT succeeded: the client cannot know the outcome.</summary>
    private sealed class FailAfterCommitOnce : DbTransactionInterceptor
    {
        private int _remaining = 1;

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Exchange(ref _remaining, 0) == 1)
            {
                throw new TimeoutException("simulated connection loss after COMMIT");
            }

            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Ambiguous_commit_outcome_is_retried_and_the_second_run_replays_the_stored_response()
    {
        await using var fx = await Fixture.CreateAsync(2);
        var (id, etag) = await fx.DraftAsync((fx.Variants[0], StockLocationCode.Warehouse, 5m), (fx.Variants[1], StockLocationCode.ShelfArea, 6m));
        var options = new DbContextOptionsBuilder<YapiMarketDbContext>()
            .UseSqlServer(fx.Db.ConnectionString, sql => sql.EnableRetryOnFailure(3, TimeSpan.FromMilliseconds(20), null))
            .AddInterceptors(new FailAfterCommitOnce())
            .Options;
        await using var ctx = new YapiMarketDbContext(options);

        var result = await StockTestData.PostOpeningAsync(new StockTestServices(ctx), fx.UserId, id, "ambiguous", etag, ct: Ct);

        Assert.IsType<PostFlowResult.Replayed>(result); // attempt 1 committed (but looked failed); attempt 2 found the idempotency record
        Assert.Equal(2, await fx.CountAsync("StockMovements"));
        Assert.Equal(1, await fx.CountAsync("IdempotencyRecords"));
        Assert.Equal(1, await fx.CountAsync("OpeningBalances", "Status = 'POSTED'"));
        await fx.AssertReconciledAsync();
    }

    [Fact]
    public async Task A_same_key_request_that_waits_longer_than_the_bound_gets_Busy_and_the_holder_still_commits_once()
    {
        await using var fx = await Fixture.CreateAsync(1);
        var (id, etag) = await fx.DraftAsync((fx.Variants[0], StockLocationCode.Warehouse, 5m));
        await using var holderCtx = fx.Db.CreateContext();
        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Task.Run(() => StockTestData.PostOpeningAsync(new StockTestServices(holderCtx), fx.UserId, id, "same", etag, afterLedger: async _ =>
        {
            holding.SetResult();
            await release.Task;
        }, ct: Ct), Ct);
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        // Only the idempotency scope (not the document row) is contended here, so the applock timeout path is exercised.
        await using var waiterCtx = fx.Db.CreateContext();
        var waiter = new StockTestServices(waiterCtx, idempotencyWait: TimeSpan.FromMilliseconds(500));
        var begin = await waiter.Runner.ExecuteAsync(async ct => TransactionOutcome<IdempotencyBeginResult>.RollbackWith(
            await waiter.Idempotency.BeginAsync(
                new IdempotencyScope(fx.UserId, StockOperations.PostOpeningBalance, "same"),
                RequestHash.ForOpeningBalanceAction(StockOperations.PostOpeningBalance, id), ct)), Ct);
        Assert.IsType<IdempotencyBeginResult.Busy>(begin);

        release.SetResult();
        Assert.IsType<PostFlowResult.Posted>(await first.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(1, await fx.CountAsync("StockMovements"));
        await fx.AssertReconciledAsync();
    }
}

/// <summary>Builds a SqlException with a given error number (the type has no public constructor): reflection over private members of Microsoft.Data.SqlClient.</summary>
internal static class SqlExceptionFactory
{
    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

    public static SqlException Create(int number)
    {
        var error = (SqlError)RuntimeHelpers.GetUninitializedObject(typeof(SqlError));
        Set(error, "number", number);
        Set(error, "message", "simulated error " + number);
        Set(error, "server", "test");
        Set(error, "procedure", "");

        var errors = (SqlErrorCollection)RuntimeHelpers.GetUninitializedObject(typeof(SqlErrorCollection));
        typeof(SqlErrorCollection).GetFields(All).First(f => f.FieldType == typeof(List<object>)).SetValue(errors, new List<object> { error });

        var create = typeof(SqlException).GetMethods(All)
            .Where(m => m.Name == "CreateException" && m.GetParameters().Length >= 2 && m.GetParameters()[0].ParameterType == typeof(SqlErrorCollection))
            .OrderBy(m => m.GetParameters().Length).First();
        var args = create.GetParameters().Select(p =>
            p.ParameterType == typeof(SqlErrorCollection) ? errors
            : p.ParameterType == typeof(string) ? "16.0"
            : p.ParameterType == typeof(Guid) ? Guid.Empty
            : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null).ToArray();
        return (SqlException)create.Invoke(null, args)!;
    }

    private static void Set(object target, string name, object value)
    {
        var field = target.GetType().GetFields(All).FirstOrDefault(f => string.Equals(f.Name.TrimStart('_'), name, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("SqlError field not found: " + name);
        field.SetValue(target, value);
    }
}
