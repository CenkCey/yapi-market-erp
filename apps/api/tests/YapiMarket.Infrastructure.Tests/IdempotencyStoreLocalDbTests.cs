using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using YapiMarket.Application.Stock;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>Idempotency store protocol on LocalDB: replay, key reuse, bounded wait for a concurrent same-key request (ADR-040 D6).</summary>
[Trait("Category", "LocalDb")]
public sealed class IdempotencyStoreLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string HashA = RequestHash.ForOpeningBalanceAction(StockOperations.PostOpeningBalance, 1);
    private static readonly string HashB = RequestHash.ForOpeningBalanceAction(StockOperations.PostOpeningBalance, 2);
    private static readonly StoredResponse Response = new(200, "application/json", "{\"openingBalanceId\":1}", "\"AAAAAAAAB9E=\"");

    private static async Task<(LocalDbTestDatabase Db, Guid UserId)> Arrange()
    {
        var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
        return (db, user.Id);
    }

    private static Task<T> InTransaction<T>(StockTestServices s, Func<CancellationToken, Task<TransactionOutcome<T>>> work) =>
        s.Runner.ExecuteAsync(work, Ct);

    /// <summary>Claims the scope, optionally completes it, and commits or rolls back.</summary>
    private static Task<IdempotencyBeginResult> Use(
        StockTestServices s, IdempotencyScope scope, string hash, bool complete, bool commit, Func<Task>? whileHolding = null) =>
        InTransaction<IdempotencyBeginResult>(s, async ct =>
        {
            var begin = await s.Idempotency.BeginAsync(scope, hash, ct);
            if (begin is IdempotencyBeginResult.Proceed)
            {
                if (whileHolding is not null)
                {
                    await whileHolding();
                }

                if (complete)
                {
                    await s.Idempotency.CompleteAsync(scope, hash, Response, DateTimeOffset.UtcNow, ct);
                }
            }

            return commit ? TransactionOutcome<IdempotencyBeginResult>.CommitWith(begin) : TransactionOutcome<IdempotencyBeginResult>.RollbackWith(begin);
        });

    [Fact]
    public async Task First_request_proceeds_then_the_same_request_replays_the_stored_response_and_another_request_is_KeyReused()
    {
        var (db, user) = await Arrange();
        await using var _ = db;
        var scope = new IdempotencyScope(user, StockOperations.PostOpeningBalance, "key-1");
        await using var ctx1 = db.CreateContext();
        await using var ctx2 = db.CreateContext();
        await using var ctx3 = db.CreateContext();

        Assert.IsType<IdempotencyBeginResult.Proceed>(await Use(new StockTestServices(ctx1), scope, HashA, complete: true, commit: true));

        var replay = Assert.IsType<IdempotencyBeginResult.Replay>(await Use(new StockTestServices(ctx2), scope, HashA, complete: false, commit: false));
        Assert.Equal(Response, replay.Response);
        Assert.IsType<IdempotencyBeginResult.KeyReused>(await Use(new StockTestServices(ctx3), scope, HashB, complete: false, commit: false));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.IdempotencyRecords", Ct));
    }

    [Fact]
    public async Task A_rolled_back_command_leaves_no_record_so_the_key_can_be_used_again()
    {
        var (db, user) = await Arrange();
        await using var _ = db;
        var scope = new IdempotencyScope(user, StockOperations.PostOpeningBalance, "key-1");
        await using var ctx1 = db.CreateContext();
        await using var ctx2 = db.CreateContext();

        Assert.IsType<IdempotencyBeginResult.Proceed>(await Use(new StockTestServices(ctx1), scope, HashA, complete: true, commit: false));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.IdempotencyRecords", Ct));
        Assert.IsType<IdempotencyBeginResult.Proceed>(await Use(new StockTestServices(ctx2), scope, HashB, complete: true, commit: true));
    }

    [Fact]
    public async Task Scope_is_per_user_operation_and_case_sensitive_key()
    {
        var (db, user) = await Arrange();
        await using var _ = db;
        await using var setup = db.CreateContext();
        var other = await AuthTestData.AddUserAsync(setup, "other.user", ct: Ct);

        async Task<IdempotencyBeginResult> Begin(IdempotencyScope scope)
        {
            await using var ctx = db.CreateContext();
            return await Use(new StockTestServices(ctx), scope, HashA, complete: true, commit: true);
        }

        Assert.IsType<IdempotencyBeginResult.Proceed>(await Begin(new(user, StockOperations.PostOpeningBalance, "Abc")));
        Assert.IsType<IdempotencyBeginResult.Proceed>(await Begin(new(user, StockOperations.PostOpeningBalance, "abc")));
        Assert.IsType<IdempotencyBeginResult.Proceed>(await Begin(new(user, "otherOperation", "Abc")));
        Assert.IsType<IdempotencyBeginResult.Proceed>(await Begin(new(other.Id, StockOperations.PostOpeningBalance, "Abc")));
        Assert.IsType<IdempotencyBeginResult.Replay>(await Begin(new(user, StockOperations.PostOpeningBalance, "Abc")));
        Assert.Equal(4, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.IdempotencyRecords", Ct));
    }

    [Theory]
    [InlineData(true, true)]   // first commits, same request: replay
    [InlineData(true, false)]  // first commits, other request: key reused
    [InlineData(false, true)]  // first rolls back: second proceeds normally
    public async Task A_concurrent_same_key_request_waits_for_the_first_and_is_evaluated_afterwards(bool firstCommits, bool sameHash)
    {
        var (db, user) = await Arrange();
        await using var _ = db;
        var scope = new IdempotencyScope(user, StockOperations.PostOpeningBalance, "contended");
        await using var ctx1 = db.CreateContext();
        await using var ctx2 = db.CreateContext();

        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Task.Run(() => Use(new StockTestServices(ctx1), scope, HashA, complete: firstCommits, commit: firstCommits, whileHolding: async () =>
        {
            holding.SetResult();
            await release.Task;
        }), Ct);
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var second = Task.Run(() => Use(new StockTestServices(ctx2), scope, sameHash ? HashA : HashB, complete: false, commit: false), Ct);
        await Task.Delay(700, Ct);
        Assert.False(second.IsCompleted, "the second request must wait while the first holds the scope");

        release.SetResult();
        Assert.IsType<IdempotencyBeginResult.Proceed>(await first.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        var result = await second.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        if (!firstCommits)
        {
            Assert.IsType<IdempotencyBeginResult.Proceed>(result);
        }
        else if (sameHash)
        {
            Assert.Equal(Response, Assert.IsType<IdempotencyBeginResult.Replay>(result).Response);
        }
        else
        {
            Assert.IsType<IdempotencyBeginResult.KeyReused>(result);
        }
    }

    [Fact]
    public async Task The_wait_is_bounded_and_a_timeout_does_not_disturb_the_holder()
    {
        var (db, user) = await Arrange();
        await using var _ = db;
        Assert.Equal(TimeSpan.FromSeconds(10), IdempotencyStore.DefaultWaitTimeout);
        var scope = new IdempotencyScope(user, StockOperations.PostOpeningBalance, "slow");
        await using var ctx1 = db.CreateContext();
        await using var ctx2 = db.CreateContext();

        var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Task.Run(() => Use(new StockTestServices(ctx1), scope, HashA, complete: true, commit: true, whileHolding: async () =>
        {
            holding.SetResult();
            await release.Task;
        }), Ct);
        await holding.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        var sw = Stopwatch.StartNew();
        Assert.IsType<IdempotencyBeginResult.Busy>(
            await Use(new StockTestServices(ctx2, idempotencyWait: TimeSpan.FromMilliseconds(600)), scope, HashA, complete: false, commit: false));
        sw.Stop();
        Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(10));

        release.SetResult();
        Assert.IsType<IdempotencyBeginResult.Proceed>(await first.WaitAsync(TimeSpan.FromSeconds(30), Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.IdempotencyRecords", Ct));
    }

    [Fact]
    public async Task Store_guards_its_contract_arguments()
    {
        var (db, user) = await Arrange();
        await using var _ = db;
        await using var ctx = db.CreateContext();
        var s = new StockTestServices(ctx);
        var scope = new IdempotencyScope(user, StockOperations.PostOpeningBalance, "k");

        await Assert.ThrowsAsync<InvalidOperationException>(() => s.Idempotency.BeginAsync(scope, HashA, Ct)); // no transaction
        await InTransaction<int>(s, async ct =>
        {
            await Assert.ThrowsAsync<ArgumentException>(() => s.Idempotency.BeginAsync(scope with { Key = "has space" }, HashA, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => s.Idempotency.BeginAsync(scope with { Key = new string('x', 129) }, HashA, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => s.Idempotency.BeginAsync(scope with { UserId = Guid.Empty }, HashA, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => s.Idempotency.BeginAsync(scope with { Operation = "bad op" }, HashA, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => s.Idempotency.BeginAsync(scope, "not-a-hash", ct));
            // Complete without Begin in this transaction.
            await Assert.ThrowsAsync<InvalidOperationException>(() => s.Idempotency.CompleteAsync(scope, HashA, Response, DateTimeOffset.UtcNow, ct));
            // Begin first, then a non-UTC instant is refused.
            Assert.IsType<IdempotencyBeginResult.Proceed>(await s.Idempotency.BeginAsync(scope, HashA, ct));
            await Assert.ThrowsAsync<ArgumentException>(() => s.Idempotency.CompleteAsync(scope, HashA, Response, DateTimeOffset.Now.ToOffset(TimeSpan.FromHours(3)), ct));
            return TransactionOutcome<int>.RollbackWith(0);
        });
        Assert.Throws<ArgumentOutOfRangeException>(() => new IdempotencyStore(ctx, TimeSpan.Zero));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.IdempotencyRecords", Ct));
    }
}
