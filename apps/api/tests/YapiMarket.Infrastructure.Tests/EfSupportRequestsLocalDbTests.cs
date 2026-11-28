using Microsoft.EntityFrameworkCore;
using YapiMarket.Application;
using YapiMarket.Application.Support;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.Infrastructure.Support;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// ADR-057 P2: <see cref="EfSupportRequests"/> against LocalDB. The main test runs the whole store as the restricted runtime principal (grants v14 via
/// EXECUTE AS USER) to prove it only writes the columns the runtime may change and never needs more than the granted rights.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class EfSupportRequestsLocalDbTests
{
    private const string RuntimeUser = "yapi_support_store_runtime";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static NewSupportRequest New(string title = "Sayfa açılmıyor") =>
        new("ERROR", "NORMAL", title, "İlk mesaj", "web", "0.5.23", "/stok/:id", "trace-1");

    private static SupportCaller Caller(Guid id, bool viewAll = false) => new(id, "Ali Veli", ["Shelf"], viewAll);

    private static string UpdateSql(string set, Guid id) => "UPDATE support.SupportRequests SET " + set + " WHERE Id = '" + id + "'";

    private static string GrantsScript()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "ops", "db", "001_runtime_grants.sql");
            if (File.Exists(path))
            {
                return File.ReadAllText(path).Replace("$(RuntimeUser)", RuntimeUser, StringComparison.Ordinal);
            }
        }

        throw new FileNotFoundException("ops/db/001_runtime_grants.sql not found");
    }

    [Fact]
    public async Task The_store_works_under_the_runtime_grants_and_changes_only_the_granted_columns()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        Guid owner;
        Guid manager;
        await using (var seed = db.CreateContext())
        {
            owner = (await AuthTestData.AddUserAsync(seed, "owner.user", ct: Ct)).Id;
            manager = (await AuthTestData.AddUserAsync(seed, "manager.user", ct: Ct)).Id;
        }

        await StockDbChecks.ExecuteAsync(db.ConnectionString, $"CREATE USER [{RuntimeUser}] WITHOUT LOGIN", Ct);
        await StockDbChecks.ExecuteAsync(db.ConnectionString, GrantsScript(), Ct);

        await using var ctx = db.CreateContext();
        await ctx.Database.OpenConnectionAsync(Ct);
        await ctx.Database.ExecuteSqlRawAsync($"EXECUTE AS USER = '{RuntimeUser}'", Ct);
        try
        {
            var store = new EfSupportRequests(ctx, new EfTransactionRunner(ctx), TimeProvider.System);

            var created = await store.CreateAsync(Caller(owner), New(), Ct);
            Assert.True(created.Succeeded);
            var id = created.Detail!.Summary.Id;
            Assert.Equal("OPEN", created.Detail.Summary.Status);
            Assert.True(created.Detail.Summary.Number >= 1);
            var tag0 = created.Detail.Summary.ETag;

            var replied = await store.AddMessageAsync(Caller(owner), id, "İkinci", "trace-2", Ct);
            Assert.True(replied.Succeeded);
            Assert.Equal(2, replied.Detail!.Messages.Count);
            Assert.Equal("trace-2", replied.Detail.LastTraceId);
            Assert.NotEqual(tag0.Value, replied.Detail.Summary.ETag.Value);

            Assert.Equal(SupportFailure.NotFound, (await store.AddMessageAsync(Caller(Guid.NewGuid()), id, "x", null, Ct)).Failure);
            Assert.Equal(SupportFailure.Forbidden, (await store.AddMessageAsync(Caller(manager, viewAll: true), id, "x", null, Ct)).Failure);
            Assert.Equal(SupportFailure.PreconditionRequired, (await store.CloseAsync(Caller(owner), id, null, Ct)).Failure);
            Assert.Equal(SupportFailure.Stale, (await store.CloseAsync(Caller(owner), id, tag0, Ct)).Failure);

            var closed = await store.CloseAsync(Caller(manager, viewAll: true), id, replied.Detail.Summary.ETag, Ct);
            Assert.True(closed.Succeeded);
            Assert.Equal("CLOSED", closed.Detail!.Summary.Status);
            Assert.False(closed.Detail.Summary.IsOwn);
            Assert.Equal(SupportFailure.InvalidState, (await store.AddMessageAsync(Caller(owner), id, "x", null, Ct)).Failure);
            Assert.Equal(SupportFailure.InvalidState, (await store.CloseAsync(Caller(owner), id, closed.Detail.Summary.ETag, Ct)).Failure);

            Assert.Null(await store.GetAsync(Caller(Guid.NewGuid()), id, Ct));
            Assert.NotNull(await store.GetAsync(Caller(manager, viewAll: true), id, Ct));
            var own = await store.ListAsync(Caller(owner), new SupportListQuery(1, 25, null, false), Ct);
            Assert.Equal(1, own.TotalCount);
            Assert.Equal(0, (await store.ListAsync(Caller(manager, viewAll: true), new SupportListQuery(1, 25, null, false), Ct)).TotalCount);
            Assert.Equal(1, (await store.ListAsync(Caller(manager, viewAll: true), new SupportListQuery(1, 25, "CLOSED", true), Ct)).TotalCount);
            var actions = await store.ListActionsAsync(10, null, Ct);
            Assert.Equal(["CLOSED", "CREATED"], actions.Items.Select(a => a.Event.EventType).ToArray());
            Assert.False(actions.HasMore);

            foreach (var column in new[] { "Title = N'x'", "RequesterUserId = NEWID()" })
            {
                var denied = await Assert.ThrowsAnyAsync<Exception>(() => ctx.Database.ExecuteSqlRawAsync(UpdateSql(column, id), Ct));
                Assert.Equal(230, Assert.IsType<Microsoft.Data.SqlClient.SqlException>(denied is Microsoft.Data.SqlClient.SqlException ? denied : denied.InnerException).Number);
            }
        }
        finally
        {
            await ctx.Database.ExecuteSqlRawAsync("REVERT", Ct);
            await ctx.Database.CloseConnectionAsync();
        }

        // Immutable columns were never touched.
        await using var check = db.CreateContext();
        var row = await check.SupportRequests.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(owner, row.RequesterUserId);
        Assert.Equal("Sayfa açılmıyor", row.Title);
        Assert.Equal("Ali Veli", row.RequesterDisplayName);
        Assert.Equal(3, row.Version); // reply, close
        Assert.Equal(2, await check.SupportMessages.CountAsync(Ct));
    }

    [Fact]
    public async Task A_refused_write_rolls_back_everything_including_the_rate_limit_probe()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = (await AuthTestData.AddUserAsync(ctx, ct: Ct)).Id;
        var store = new EfSupportRequests(ctx, new EfTransactionRunner(ctx), TimeProvider.System);

        for (var i = 0; i < 10; i++) Assert.True((await store.CreateAsync(Caller(user), New(), Ct)).Succeeded);
        var refused = await store.CreateAsync(Caller(user), New(), Ct);
        Assert.Equal(SupportFailure.RateLimited, refused.Failure);
        Assert.InRange(refused.RetryAfterSeconds, 1, 3600);
        Assert.Equal(10, await ctx.SupportRequests.CountAsync(Ct));
        Assert.Equal(10, await ctx.SupportEvents.CountAsync(Ct));
    }

    [Fact]
    public async Task The_rate_limit_window_is_rolling_and_uses_the_injected_clock()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        await using var ctx = db.CreateContext();
        var user = (await AuthTestData.AddUserAsync(ctx, ct: Ct)).Id;
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var store = new EfSupportRequests(ctx, new EfTransactionRunner(ctx), clock);

        for (var i = 0; i < 10; i++)
        {
            Assert.True((await store.CreateAsync(Caller(user), New(), Ct)).Succeeded);
            clock.Advance(TimeSpan.FromMinutes(1)); // created at t0 .. t0+9 min
        }

        var refused = await store.CreateAsync(Caller(user), New(), Ct); // now t0+10 min
        Assert.Equal(SupportFailure.RateLimited, refused.Failure);
        Assert.Equal(50 * 60, refused.RetryAfterSeconds); // the oldest leaves the window 50 minutes from now

        clock.Advance(TimeSpan.FromMinutes(50) + TimeSpan.FromSeconds(1)); // only t0 has left the window
        Assert.True((await store.CreateAsync(Caller(user), New(), Ct)).Succeeded);
        Assert.Equal(SupportFailure.RateLimited, (await store.CreateAsync(Caller(user), New(), Ct)).Failure);
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;

        public void Advance(TimeSpan by) => _now += by;

        public override DateTimeOffset GetUtcNow() => _now;
    }
}
