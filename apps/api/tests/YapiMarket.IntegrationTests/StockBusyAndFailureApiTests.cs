using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Api.Stock;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.IntegrationTests.Support;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// S3-D (h), (i), (l): REAL locks held by a second connection (document row, idempotency applock) and REAL failures injected after the
/// real ledger has written. No fake throws before a check: the lock waits, the 1222 / applock timeout, the rollback and the 503 are the
/// production code paths. Own throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public class StockBusyAndFailureApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    /// <summary>A contended request must answer well inside any client timeout: 5 s lock wait or 10 s applock wait plus transaction overhead.</summary>
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(15);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static string NewKey() => "busy-" + Guid.NewGuid();

    private static void AssertBusy(Reply reply)
    {
        Assert.Equal("503 SERVICE_BUSY", reply.Summary);
        Assert.Equal("1", reply.RetryAfter);
        Assert.True(reply.Elapsed < Bound, $"{reply.Summary} took {reply.Elapsed}");
    }

    // ---------- (h) held document lock ----------

    [Fact]
    public async Task A_held_document_lock_gives_503_with_retry_after_for_post_cancel_and_replace_and_writes_nothing()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(1);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]));
        var key = NewKey();
        Reply[] replies;

        await using (await HeldLock.DocumentRowAsync(fx, draft.Id, Ct))
        {
            // all three wait for the same row at the same time; each gives up after the 5 s lock timeout
            replies = await Task.WhenAll(
                Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key)),
                Send(manager, Request(HttpMethod.Post, Path(draft.Id, "cancel"), ifMatch: draft.ETag)),
                Send(manager, Request(HttpMethod.Put, Path(draft.Id, "lines"), Lines(Line(v[0], "SHELF_AREA", "9.000")), ifMatch: draft.ETag)));
        }

        Assert.All(replies, AssertBusy);
        Assert.Equal(draft.Body, (await Send(manager, Request(HttpMethod.Get, Path(draft.Id)))).Body); // not cancelled, not replaced
        Assert.Equal(0, await StockScenario.MovementCountAsync(fx, v));
        Assert.Equal(0, await StockScenario.IdempotencyCountAsync(fx, key));

        // the lock is gone: the SAME request with the SAME key now succeeds
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key))).Summary);
        Assert.Equal(1, await StockScenario.MovementCountAsync(fx, v));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    // ---------- (h) held applock ----------

    [Fact]
    public async Task A_held_idempotency_applock_gives_503_after_the_bounded_wait_and_writes_nothing()
    {
        var manager = fx.Manager();
        var userId = (await fx.SharedMobileAsync(AuthRoles.Manager)).User.Id;
        var v = await fx.NewVariantsAsync(2);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]), Line(v[1], "SHELF_AREA", "2.000"));
        var key = NewKey();
        Reply busy;

        await using (await HeldLock.ApplockAsync(fx, userId, key, Ct))
        {
            busy = await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key));
        }

        AssertBusy(busy);
        Assert.True(busy.Elapsed > TimeSpan.FromSeconds(5), $"the request did not really wait for the applock ({busy.Elapsed})");
        Assert.Equal(draft.Body, (await Send(manager, Request(HttpMethod.Get, Path(draft.Id)))).Body);
        Assert.Equal(0, await StockScenario.MovementCountAsync(fx, v));
        Assert.Equal(0, await StockScenario.IdempotencyCountAsync(fx, key));

        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key))).Summary);
        Assert.Equal(2, await StockScenario.MovementCountAsync(fx, v));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    // ---------- (l) bounded worst case ----------

    [Fact]
    public async Task Worst_case_request_duration_under_simultaneous_row_and_applock_contention_stays_below_the_bound()
    {
        var manager = fx.Manager();
        var userId = (await fx.SharedMobileAsync(AuthRoles.Manager)).User.Id;
        var v = await fx.NewVariantsAsync(3);
        var rowHeld = await fx.CreateDraftAsync(manager, Line(v[0]));
        var applockHeld = await fx.CreateDraftAsync(manager, Line(v[1]));
        var applockKey = NewKey();
        Reply[] replies;

        await using (await HeldLock.DocumentRowAsync(fx, rowHeld.Id, Ct))
        await using (await HeldLock.ApplockAsync(fx, userId, applockKey, Ct))
        {
            replies = await Task.WhenAll(
                Send(manager, Request(HttpMethod.Post, Path(rowHeld.Id, "post"), ifMatch: rowHeld.ETag, key: NewKey())),
                Send(manager, Request(HttpMethod.Post, Path(rowHeld.Id, "post"), ifMatch: rowHeld.ETag, key: NewKey())),
                Send(manager, Request(HttpMethod.Post, Path(applockHeld.Id, "post"), ifMatch: applockHeld.ETag, key: applockKey)),
                Send(manager, Request(HttpMethod.Post, Path(rowHeld.Id, "cancel"), ifMatch: rowHeld.ETag)));
        }

        Assert.All(replies, AssertBusy);
        Assert.Equal(0, await StockScenario.MovementCountAsync(fx, v));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    // ---------- (i) failure after the real ledger has written ----------

    public enum Injection
    {
        IdempotencyComplete,
        StoredResponseFactory,
    }

    [Theory]
    [InlineData(Injection.IdempotencyComplete)]
    [InlineData(Injection.StoredResponseFactory)]
    public async Task A_failure_after_the_real_ledger_wrote_is_500_leaves_no_residue_and_the_same_key_succeeds_later(Injection injection)
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(2);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]), Line(v[0], "SHELF_AREA", "3.000"), Line(v[1]));
        var key = NewKey();
        var ledgerResults = new List<LedgerPostResult>();

        await using var failing = new ApiFactory(fx, "Production")
        {
            ExtraServices = s =>
            {
                // The real ledger runs (and its result is recorded); the failure is injected after it.
                s.AddScoped<IStockLedger>(sp => new RecordingLedger(new StockLedger(sp.GetRequiredService<YapiMarketDbContext>()), ledgerResults));
                if (injection == Injection.IdempotencyComplete)
                {
                    s.AddScoped<IIdempotencyStore>(sp => new CompleteFailsStore(new IdempotencyStore(sp.GetRequiredService<YapiMarketDbContext>())));
                }
                else
                {
                    s.AddSingleton<IStoredResponseFactory>(sp => new FactoryFails(sp.GetRequiredService<StoredResponseFactory>()));
                }
            },
        };
        var broken = AuthHttp.BearerClient(failing, fx.Token(AuthRoles.Manager));

        var reply = await Send(broken, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key));

        Assert.Equal("500 INTERNAL_ERROR", reply.Summary);
        Assert.DoesNotContain("injected", reply.Body); // no exception text to the client
        var posted = Assert.Single(ledgerResults);
        Assert.IsType<LedgerPostResult.Posted>(posted); // the ledger really wrote before the failure
        Assert.Equal(0, await StockScenario.MovementCountAsync(fx, v));
        Assert.Equal(0m, await StockScenario.OnHandSumAsync(fx, v));
        Assert.Equal(0, await StockScenario.IdempotencyCountAsync(fx, key));
        var after = await Send(manager, Request(HttpMethod.Get, Path(draft.Id)));
        Assert.Equal(draft.Body, after.Body);
        Assert.Equal(draft.ETag, after.ETag);
        await StockScenario.AssertIntegrityAsync(fx);

        // the same key and the same If-Match work on a healthy host: nothing stayed behind
        var retry = await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key));
        Assert.Equal("200", retry.Summary);
        Assert.Equal(3, await StockScenario.MovementCountAsync(fx, v));
        Assert.Equal(1, await StockScenario.IdempotencyCountAsync(fx, key));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    private sealed class RecordingLedger(IStockLedger inner, List<LedgerPostResult> results) : IStockLedger
    {
        public async Task<LedgerPostResult> PostAsync(IReadOnlyList<StockMovement> movements, CancellationToken cancellationToken = default)
        {
            var result = await inner.PostAsync(movements, cancellationToken);
            lock (results)
            {
                results.Add(result);
            }

            return result;
        }

        public Task<bool> ReserveAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default) => inner.ReserveAsync(variantId, quantity, cancellationToken);

        public Task<bool> ReleaseAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default) => inner.ReleaseAsync(variantId, quantity, cancellationToken);
    }

    private sealed class CompleteFailsStore(IIdempotencyStore inner) : IIdempotencyStore
    {
        public Task<IdempotencyBeginResult> BeginAsync(IdempotencyScope scope, string requestHash, CancellationToken cancellationToken = default) =>
            inner.BeginAsync(scope, requestHash, cancellationToken);

        public Task CompleteAsync(IdempotencyScope scope, string requestHash, StoredResponse response, DateTimeOffset createdAt, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("injected failure in IIdempotencyStore.CompleteAsync");
    }

    private sealed class FactoryFails(IStoredResponseFactory inner) : IStoredResponseFactory
    {
        public StoredResponse ForPostedOpeningBalance(OpeningBalanceDetail document)
        {
            _ = inner; // the real factory is not reached: the failure is the point
            throw new InvalidOperationException("injected failure in IStoredResponseFactory");
        }

        public StoredResponse ForSale(SaleDetail sale, int statusCode) => inner.ForSale(sale, statusCode);

        public StoredResponse ForStockCount(StockCountDetail count, int statusCode) => inner.ForStockCount(count, statusCode);

        public StoredResponse ForReplenishment(ReplenishmentRequestDetail request, int statusCode) => inner.ForReplenishment(request, statusCode);

        public StoredResponse ForReplenishmentShipment(ReplenishmentShipmentDetail shipment, int statusCode) => inner.ForReplenishmentShipment(shipment, statusCode);

        public StoredResponse ForPurchaseOrder(PurchaseOrderDetail order, int statusCode) => inner.ForPurchaseOrder(order, statusCode);
    }

    // ---------- L3: deadlock victim through the production retry registration ----------

    /// <summary>Host whose EF commands matching <paramref name="fragment"/> fail with a (synthetic) 1205 <paramref name="failures"/> times.</summary>
    private ApiFactory DeadlockHost(DeadlockInjector injector) => new(fx, "Production")
    {
        ExtraServices = s => s.ConfigureDbContext<YapiMarketDbContext>(o => o.AddInterceptors(injector)),
    };

    // Fails AFTER the real ledger wrote its movements and balances in the transaction, so the rollback has something to undo.
    private const string LateStatement = "INSERT INTO [IdempotencyRecords]";

    [Fact]
    public async Task A_deadlock_victim_on_every_attempt_is_503_service_busy_with_retry_after_and_nothing_stays_written()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(2);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]), Line(v[1], "SHELF_AREA", "2.000"));
        var key = NewKey();
        var injector = new DeadlockInjector(LateStatement, failures: int.MaxValue);
        await using var host = DeadlockHost(injector);

        var reply = await Send(AuthHttp.BearerClient(host, fx.Token(AuthRoles.Manager)),
            Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key));

        AssertBusy(reply);
        Assert.Equal(1 + YapiMarket.Infrastructure.DependencyInjection.MaxRetryCount, injector.Hits); // the whole retry budget was used
        Assert.Equal(0, await StockScenario.MovementCountAsync(fx, v));
        Assert.Equal(0m, await StockScenario.OnHandSumAsync(fx, v));
        Assert.Equal(0, await StockScenario.IdempotencyCountAsync(fx, key));
        Assert.Equal(draft.Body, (await Send(manager, Request(HttpMethod.Get, Path(draft.Id)))).Body);

        // the same request on a healthy host succeeds
        Assert.Equal("200", (await Send(manager, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key))).Summary);
        await StockScenario.AssertIntegrityAsync(fx);
    }

    [Fact]
    public async Task One_deadlock_victim_then_success_gives_200_and_exactly_one_movement_set()
    {
        var manager = fx.Manager();
        var v = await fx.NewVariantsAsync(2);
        var draft = await fx.CreateDraftAsync(manager, Line(v[0]), Line(v[1], "SHELF_AREA", "2.000"));
        var key = NewKey();
        var injector = new DeadlockInjector(LateStatement, failures: 1);
        await using var host = DeadlockHost(injector);
        var client = AuthHttp.BearerClient(host, fx.Token(AuthRoles.Manager));

        var reply = await Send(client, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key));

        Assert.Equal("200", reply.Summary);
        Assert.Equal(2, injector.Hits); // failed once, succeeded on the retry
        Assert.Equal(2, await StockScenario.MovementCountAsync(fx, v)); // not four: the first attempt was rolled back completely
        Assert.Equal(7m, await StockScenario.OnHandSumAsync(fx, v));
        Assert.Equal(1, await StockScenario.IdempotencyCountAsync(fx, key));
        Assert.Equal(reply.Body, (await Send(client, Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: key))).Body);
        Assert.Equal(2, await StockScenario.MovementCountAsync(fx, v));
        await StockScenario.AssertIntegrityAsync(fx);
    }
}
