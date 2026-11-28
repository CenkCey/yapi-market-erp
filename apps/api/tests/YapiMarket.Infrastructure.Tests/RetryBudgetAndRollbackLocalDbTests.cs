using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// ADR-045: M2 retry budget of the production registration (bounded Busy), M1 lock-free existence read, L2 rollback tolerance after the
/// server already ended the transaction (applock deadlock victim -3).
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class RetryBudgetAndRollbackLocalDbTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ServiceProvider ProductionProvider(string connectionString)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new AuthLockoutOptions());
        services.AddSingleton<ISecurityEventLog, CapturingSecurityEventLog>();
        services.AddInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:YapiMarket"] = connectionString }).Build());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    [Fact]
    public async Task Production_registration_gives_three_retries_then_Busy_within_a_bounded_time()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var provider = ProductionProvider(db.ConnectionString);
        await using var scope = provider.CreateAsyncScope();
        var runner = scope.ServiceProvider.GetRequiredService<ITransactionRunner>();
        var attempts = 0;

        var sw = Stopwatch.StartNew();
        var busy = await Assert.ThrowsAsync<ServiceBusyException>(() => runner.ExecuteAsync<int>(_ =>
        {
            attempts++;
            throw SqlExceptionFactory.Create(1205);
        }, Ct));
        sw.Stop();

        Assert.Equal(1 + DependencyInjection.MaxRetryCount, attempts);
        Assert.Equal(3, DependencyInjection.MaxRetryCount);
        Assert.Equal(TimeSpan.FromSeconds(2), DependencyInjection.MaxRetryDelay);
        Assert.IsType<Microsoft.EntityFrameworkCore.Storage.RetryLimitExceededException>(busy.InnerException);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"worst-case deadlock exhaustion took {sw.Elapsed}");
    }

    [Fact]
    public async Task Production_registration_under_a_held_document_lock_returns_Busy_within_the_bound()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        Guid userId;
        int[] variants;
        long docId;
        EntityTag etag;
        await using (var seed = db.CreateContext())
        {
            userId = (await AuthTestData.AddUserAsync(seed, ct: Ct)).Id;
            variants = await StockTestData.AddVariantsAsync(seed, 1, ct: Ct);
            var (doc, tag) = await StockTestData.CreateDraftAsync(new StockTestServices(seed), userId, [(variants[0], StockLocationCode.Warehouse, 5m)], Ct);
            docId = doc.Id;
            etag = tag;
        }

        await using var holder = new SqlConnection(db.ConnectionString);
        await holder.OpenAsync(Ct);
        await using var holderTx = (SqlTransaction)await holder.BeginTransactionAsync(Ct);
        await using (var hold = holder.CreateCommand())
        {
            hold.Transaction = holderTx;
            hold.CommandText = $"SELECT OpeningBalanceId FROM dbo.OpeningBalances WITH (UPDLOCK, ROWLOCK) WHERE OpeningBalanceId = {docId}";
            await hold.ExecuteScalarAsync(Ct);
        }

        await using var provider = ProductionProvider(db.ConnectionString);
        await using var scope = provider.CreateAsyncScope();
        var ctx = scope.ServiceProvider.GetRequiredService<YapiMarketDbContext>();
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<ServiceBusyException>(() =>
            StockTestData.PostOpeningAsync(new StockTestServices(ctx), userId, docId, "bounded", etag, ct: Ct));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"contended write took {sw.Elapsed}");
        await holderTx.RollbackAsync(Ct);
    }

    [Fact]
    public async Task ExistsAsync_is_not_blocked_by_a_held_update_lock_and_sees_only_existing_documents()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var seed = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(seed, ct: Ct);
        var variants = await StockTestData.AddVariantsAsync(seed, 1, ct: Ct);
        var (doc, _) = await StockTestData.CreateDraftAsync(new StockTestServices(seed), user.Id, [(variants[0], StockLocationCode.Warehouse, 5m)], Ct);

        await using var holder = new SqlConnection(db.ConnectionString);
        await holder.OpenAsync(Ct);
        await using var holderTx = (SqlTransaction)await holder.BeginTransactionAsync(Ct);
        await using (var hold = holder.CreateCommand())
        {
            hold.Transaction = holderTx;
            hold.CommandText = $"SELECT OpeningBalanceId FROM dbo.OpeningBalances WITH (UPDLOCK, ROWLOCK) WHERE OpeningBalanceId = {doc.Id}";
            await hold.ExecuteScalarAsync(Ct);
        }

        await using var reader = db.CreateContext();
        var repo = new OpeningBalanceRepository(reader);
        var sw = Stopwatch.StartNew();
        Assert.True(await repo.ExistsAsync(doc.Id, Ct).WaitAsync(TimeSpan.FromSeconds(3), Ct)); // must not wait for the 5 s lock timeout
        Assert.False(await repo.ExistsAsync(doc.Id + 1000, Ct));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3));
        Assert.Empty(reader.ChangeTracker.Entries());
        await holderTx.RollbackAsync(Ct);
    }

    [Fact]
    public async Task Rollback_after_the_server_already_ended_the_transaction_does_not_throw_and_the_outcome_is_returned()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext(); // no retrying strategy: the outcome (not a retry) is under test
        var runner = new EfTransactionRunner(ctx);

        var result = await runner.ExecuteAsync(async ct =>
        {
            // The server ends the transaction under the client (observed for a killed session; sp_getapplock -3 itself leaves it open).
            var spid = await ctx.Database.SqlQueryRaw<int>("SELECT CAST(@@SPID AS int) AS [Value]").SingleAsync(ct);
            await using (var killer = new SqlConnection(db.ConnectionString))
            {
                await killer.OpenAsync(ct);
                await using var kill = killer.CreateCommand();
                kill.CommandText = $"KILL {spid}";
                await kill.ExecuteNonQueryAsync(ct);
            }

            return TransactionOutcome<string>.RollbackWith("busy");
        }, Ct);

        Assert.Equal("busy", result);
        Assert.Null(ctx.Database.CurrentTransaction);
        Assert.Empty(ctx.ChangeTracker.Entries());
        await ctx.Database.ExecuteSqlRawAsync("SELECT 1", Ct); // the context is still usable
    }

    private static string IdempotencyResource(IdempotencyScope scope) =>
        "idem:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{scope.UserId:N}\n{scope.Operation}\n{scope.Key}")));

    [Fact]
    public async Task A_real_applock_deadlock_victim_maps_to_Busy_without_an_exception_and_leaves_nothing_behind()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var userId = Guid.NewGuid();
        var scope = new IdempotencyScope(userId, StockOperations.PostOpeningBalance, "deadlock-victim");
        var resource = IdempotencyResource(scope);

        // Peer: holds the idempotency lock, then waits for "other" which our transaction holds -> cycle.
        await using var peer = new SqlConnection(db.ConnectionString);
        await peer.OpenAsync(Ct);
        await using var peerTx = (SqlTransaction)await peer.BeginTransactionAsync(Ct);
        Task<object?> Lock(SqlConnection c, SqlTransaction t, string res, int timeoutMs)
        {
            var cmd = c.CreateCommand();
            cmd.Transaction = t;
            cmd.CommandText = $"DECLARE @r int; EXEC @r = sp_getapplock @Resource = N'{res}', @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = {timeoutMs}; SELECT @r;";
            return cmd.ExecuteScalarAsync(Ct);
        }

        Assert.Equal(0, Convert.ToInt32(await Lock(peer, peerTx, resource, 1000)));
        var peerWaits = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var ctx = db.CreateContext();
        var idempotency = new IdempotencyStore(ctx, TimeSpan.FromSeconds(30));
        var runner = new EfTransactionRunner(ctx);
        var peerTask = Task.CompletedTask;

        var result = await runner.ExecuteAsync(async ct =>
        {
            await ctx.Database.ExecuteSqlRawAsync("SET DEADLOCK_PRIORITY LOW", ct); // we are the victim
            await ctx.Database.ExecuteSqlRawAsync(
                "DECLARE @r int; EXEC @r = sp_getapplock @Resource = N'other', @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = 0;", ct);
            peerTask = Task.Run(async () =>
            {
                peerWaits.SetResult();
                await Lock(peer, peerTx, "other", 30_000);
            }, Ct);
            await peerWaits.Task;
            await Task.Delay(500, ct); // let the peer queue behind us
            var begin = await idempotency.BeginAsync(scope, RequestHash.ForOpeningBalanceAction(StockOperations.PostOpeningBalance, 1), ct);
            return begin is IdempotencyBeginResult.Busy
                ? TransactionOutcome<string>.RollbackWith("busy")
                : TransactionOutcome<string>.RollbackWith("unexpected " + begin.GetType().Name);
        }, Ct);

        Assert.Equal("busy", result);
        Assert.Null(ctx.Database.CurrentTransaction);
        await peerTask.WaitAsync(TimeSpan.FromSeconds(30), Ct); // the peer got "other" once our transaction ended
        await peerTx.RollbackAsync(Ct);
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.IdempotencyRecords", Ct));
    }
}
