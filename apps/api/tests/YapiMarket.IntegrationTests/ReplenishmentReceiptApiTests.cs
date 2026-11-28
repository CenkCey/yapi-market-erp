using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using YapiMarket.Application.Auth;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.IntegrationTests.Support;
using YapiMarket.TestSupport;
using static YapiMarket.IntegrationTests.Support.StockHttp;

namespace YapiMarket.IntegrationTests;

/// <summary>
/// ADR-049 amendment 3 (ERP-007 slice S3): receive, resolve and cancel-remainder through the real pipeline, handlers, EfTransactionRunner, ledger and LocalDB (RCSI), with the
/// parallel, idempotency, tamper and fault scenarios of the ADR. After every scenario the reserved-sum, in-transit (TRANSIT.OnHand = in-transit + open discrepancy quantity),
/// shipped-sum and movement-reconciliation invariants hold. Own throwaway database.
/// </summary>
[Trait("Category", "LocalDb")]
public class ReplenishmentReceiptApiTests(ApiFixture fx) : IClassFixture<ApiFixture>
{
    private const string Requests = "/api/v1/replenishment-requests";
    private const string Shipments = "/api/v1/replenishment-shipments";
    private const string Counts = "/api/v1/stock-counts";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Task<Reply> Send(HttpClient client, HttpRequestMessage request) => Reply.SendAsync(client, request, Ct);

    private static string NewKey() => "receipt-" + Guid.NewGuid();

    private HttpClient Warehouse() => fx.ClientWithBearer(AuthRoles.Warehouse);

    private HttpClient Shelf() => fx.ClientWithBearer(AuthRoles.Shelf);

    private HttpClient Manager() => fx.Manager();

    private static JsonElement Json(Reply reply) => JsonDocument.Parse(reply.Body).RootElement.Clone();

    private static async Task<Reply[]> RunTogether(IEnumerable<Func<Task<Reply>>> calls)
    {
        using var gate = new ManualResetEventSlim(false);
        var tasks = calls.Select(call => Task.Run(() =>
        {
            gate.Wait(Ct);
            return call();
        }, Ct)).ToArray();
        gate.Set();
        return await Task.WhenAll(tasks);
    }

    // ---------- requests ----------

    private static HttpRequestMessage Prepare(long id, string? ifMatch, string? key = null) =>
        Request(HttpMethod.Post, $"{Requests}/{id}/prepare", ifMatch: ifMatch, key: key ?? NewKey());

    private static HttpRequestMessage Hold(long id, string? ifMatch, string reason = "Warehouse recount", string? key = null) =>
        Request(HttpMethod.Post, $"{Requests}/{id}/hold", new { reason }, ifMatch: ifMatch, key: key ?? NewKey());

    private static HttpRequestMessage Ship(long id, string? ifMatch, string quantity, string? key = null) =>
        Request(HttpMethod.Post, $"{Requests}/{id}/shipments", new { quantity }, ifMatch: ifMatch, key: key ?? NewKey());

    private static HttpRequestMessage Receive(long shipmentId, string? ifMatch, string? receivedQuantity, string? key = null) =>
        Request(HttpMethod.Post, $"{Shipments}/{shipmentId}/receive", new { receivedQuantity }, ifMatch: ifMatch, key: key ?? NewKey());

    private static HttpRequestMessage Resolve(long shipmentId, string? ifMatch, string resolution = "WRITE_OFF", string reason = "Pallet damaged", string? key = null) =>
        Request(HttpMethod.Post, $"{Shipments}/{shipmentId}/resolve", new { resolution, reason }, ifMatch: ifMatch, key: key ?? NewKey());

    private static HttpRequestMessage CancelRemainder(long requestId, string? ifMatch, string reason = "Supplier stop", string? key = null) =>
        Request(HttpMethod.Post, $"{Requests}/{requestId}/cancel-remainder", new { reason }, ifMatch: ifMatch, key: key ?? NewKey());

    private async Task<Reply> GetRequestAsync(long id) => await Send(Shelf(), Request(HttpMethod.Get, $"{Requests}/{id}"));

    private async Task<Reply> GetShipmentAsync(long id) => await Send(Shelf(), Request(HttpMethod.Get, $"{Shipments}/{id}"));

    private static string StatusOf(Reply reply) => Json(reply).GetProperty("status").GetString()!;

    private static string Text(Reply reply, string member) => Json(reply).GetProperty(member).GetString()!;

    private static string[] EventTypes(Reply reply) => Json(reply).GetProperty("events").EnumerateArray().Select(e => e.GetProperty("type").GetString()!).ToArray();

    // ---------- fixtures ----------

    private async Task StockAsync(int variantId, string shelf, string warehouse)
    {
        var lines = new List<object>();
        if (shelf != "0.000") lines.Add(Line(variantId, "SHELF_AREA", shelf));
        if (warehouse != "0.000") lines.Add(Line(variantId, "WAREHOUSE", warehouse));
        var draft = await fx.CreateDraftAsync(Manager(), lines.ToArray());
        Assert.Equal(HttpStatusCode.OK, (await Manager().SendAsync(Request(HttpMethod.Post, Path(draft.Id, "post"), ifMatch: draft.ETag, key: NewKey()), Ct)).StatusCode);
    }

    private Task PolicyAsync(int variantId, decimal? minimum, decimal? quantity) =>
        StockDbChecks.ExecuteAsync(fx.Db.ConnectionString,
            $"UPDATE ProductVariants SET ShelfMinimum = {Sql(minimum)}, ShelfRequestQuantity = {Sql(quantity)} WHERE VariantId = {variantId}");

    private static string Sql(decimal? value) => value is { } v ? v.ToString(CultureInfo.InvariantCulture) : "NULL";

    private static HttpRequestMessage SaleOf(int variantId, string quantity) =>
        Request(HttpMethod.Post, "/api/v1/sales", new { lines = new[] { new { variantId, quantity } } }, key: NewKey());

    /// <summary>shelf 10, warehouse as given, minimum 3, request quantity 20; one sale of 7 makes a CREATED request of 20 (shelf 3).</summary>
    private async Task<(int Variant, long Id, string ETag)> OpenAsync(string warehouse = "30.000", bool fractional = false)
    {
        var v = (await fx.NewVariantsAsync(1, fractional))[0];
        await StockAsync(v, "10.000", warehouse);
        await PolicyAsync(v, 3m, 20m);
        Assert.Equal("201", (await Send(Manager(), SaleOf(v, "7.000"))).Summary);
        var id = await StockDbChecks.ScalarAsync<long>(fx.Db.ConnectionString, $"SELECT ReplenishmentRequestId FROM ReplenishmentRequests WHERE VariantId = {v} AND IsOpen = 1");
        return (v, id, (await GetRequestAsync(id)).ETag!);
    }

    private async Task<(int Variant, long Id, string ETag)> PreparedAsync(string warehouse = "30.000", bool fractional = false)
    {
        var r = await OpenAsync(warehouse, fractional);
        var prepared = await Send(Warehouse(), Prepare(r.Id, r.ETag));
        Assert.Equal("200", prepared.Summary);
        return (r.Variant, r.Id, prepared.ETag!);
    }

    private sealed record Flight(int Variant, long RequestId, string RequestETag, long ShipmentId, string ShipmentETag);

    /// <summary>Ships <paramref name="quantity"/> of a prepared request and reads the new shipment.</summary>
    private async Task<Flight> ShipMoreAsync(int variant, long requestId, string requestETag, string quantity)
    {
        var shipped = await Send(Warehouse(), Ship(requestId, requestETag, quantity));
        Assert.Equal("201", shipped.Summary);
        var shipmentId = Json(shipped).GetProperty("shipments").EnumerateArray().Last().GetProperty("shipmentId").GetInt64();
        return new Flight(variant, requestId, shipped.ETag!, shipmentId, (await GetShipmentAsync(shipmentId)).ETag!);
    }

    /// <summary>A prepared request (warehouse 30, quantity 20) with one shipment in transit: 20 shipped means SHIPPED, less means PARTIALLY_SHIPPED.</summary>
    private async Task<Flight> ShippedAsync(string quantity = "20.000", bool fractional = false)
    {
        var r = await PreparedAsync("30.000", fractional);
        return await ShipMoreAsync(r.Variant, r.Id, r.ETag, quantity);
    }

    private Task<decimal> BalanceAsync(int variantId, int locationId, string column = "OnHand") =>
        StockDbChecks.ScalarAsync<decimal>(fx.Db.ConnectionString, $"SELECT {column} FROM StockBalances WHERE VariantId = {variantId} AND LocationId = {locationId}");

    private Task<int> CountAsync(string table, string where) =>
        StockDbChecks.ScalarAsync<int>(fx.Db.ConnectionString, $"SELECT COUNT(*) FROM {table} WHERE {where}");

    private Task<int> MovementsAsync(int variantId, string type) => CountAsync("StockMovements", $"VariantId = {variantId} AND MovementType = '{type}'");

    private Task<int> OpenRequestsAsync(int variantId) => CountAsync("ReplenishmentRequests", $"VariantId = {variantId} AND IsOpen = 1");

    private Task<int> EventCountAsync(long requestId) => CountAsync("ReplenishmentEvents", $"ReplenishmentRequestId = {requestId}");

    private async Task<(decimal Shelf, decimal Warehouse, decimal Reserved, decimal Transit)> BalancesAsync(int variantId) =>
        (await BalanceAsync(variantId, 1), await BalanceAsync(variantId, 2), await BalanceAsync(variantId, 2, "Reserved"), await BalanceAsync(variantId, 3));

    private async Task AssertSumsAsync()
    {
        await using (var db = fx.Db.CreateContext())
        {
            Assert.Empty(await StockIntegrityChecks.FindReservationMismatchesAsync(db)); // sum of open request.Reserved = WAREHOUSE.Reserved
            Assert.Empty(await StockIntegrityChecks.FindTransitMismatchesAsync(db)); // TRANSIT.OnHand = in-transit shipments + open discrepancy quantities
            Assert.Empty(await StockIntegrityChecks.FindShippedMismatchesAsync(db)); // request.Shipped = sum of its shipments
        }

        Assert.Equal(0, await CountAsync("StockBalances", "Reserved < 0 OR Reserved > OnHand"));
        await StockScenario.AssertIntegrityAsync(fx);
    }

    private static async Task AssertMatchesContractAsync(string schema, Reply reply)
    {
        var errors = await SchemaCheck.ValidateAsync(schema, reply.Body);
        Assert.True(errors.Count == 0, schema + ": " + string.Join("; ", errors));
    }

    // ---------- receive ----------

    [Fact]
    public async Task A_full_receipt_moves_TRANSIT_to_the_shelf_completes_the_request_and_the_projected_stock_is_unchanged()
    {
        var f = await ShippedAsync();
        var projected = await StockScenario.OnHandSumAsync(fx, [f.Variant]);
        Assert.Equal((3m, 10m, 0m, 20m), await BalancesAsync(f.Variant));

        var received = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "20.000"));

        Assert.Equal("200", received.Summary);
        Assert.Equal(("RECEIVED", "20.000", "0.000"), (StatusOf(received), Text(received, "receivedQuantity"), Text(received, "discrepancyQuantity")));
        Assert.NotEqual(f.ShipmentETag, received.ETag);
        Assert.Equal(received.ETag, Text(received, "etag")); // the body carries the same value as the header
        Assert.NotEqual(JsonValueKind.Null, Json(received).GetProperty("receivedBy").ValueKind);
        Assert.Equal(JsonValueKind.Null, Json(received).GetProperty("resolution").ValueKind);
        Assert.Equal((23m, 10m, 0m, 0m), await BalancesAsync(f.Variant));
        Assert.Equal(projected, await StockScenario.OnHandSumAsync(fx, [f.Variant])); // nothing counted twice
        Assert.Equal(1, await MovementsAsync(f.Variant, "TRANSFER_RECEIPT"));

        var request = await GetRequestAsync(f.RequestId);
        Assert.Equal(("COMPLETED", "0.000", "0.000"), (StatusOf(request), Text(request, "remaining"), Text(request, "cancelled")));
        var completed = Json(request).GetProperty("events").EnumerateArray().Last();
        Assert.Equal(("COMPLETED", f.ShipmentId), (completed.GetProperty("type").GetString(), completed.GetProperty("shipmentId").GetInt64()));
        var shipment = Json(request).GetProperty("shipments").EnumerateArray().Single();
        Assert.Equal(("RECEIVED", "20.000", "0.000"), (shipment.GetProperty("status").GetString(), shipment.GetProperty("receivedQuantity").GetString(), shipment.GetProperty("discrepancyQuantity").GetString()));
        Assert.Equal(0, await OpenRequestsAsync(f.Variant)); // shelf 23 is above the minimum: nothing new

        var movement = Json(await Send(Manager(), Request(HttpMethod.Get, $"/api/v1/stock/movements?variantId={f.Variant}&movementType=TRANSFER_RECEIPT"))).GetProperty("items").EnumerateArray().Single();
        Assert.Equal(("TRANSIT", "SHELF_AREA", "20.000", "REPLENISHMENT_SHIPMENT", f.ShipmentId), (movement.GetProperty("from").GetString(), movement.GetProperty("to").GetString(),
            movement.GetProperty("quantity").GetString(), movement.GetProperty("reference").GetProperty("type").GetString(), movement.GetProperty("reference").GetProperty("id").GetInt64()));
        await AssertMatchesContractAsync("ReplenishmentShipmentDetail", received);
        await AssertMatchesContractAsync("ReplenishmentRequest", request);
        var read = await GetShipmentAsync(f.ShipmentId);
        Assert.Equal((received.Body, received.ETag), (read.Body, read.ETag));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task A_short_receipt_is_a_DISCREPANCY_the_request_is_closed_and_the_unresolved_difference_still_counts_for_the_trigger()
    {
        var f = await ShippedAsync();

        var received = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "12.000"));

        Assert.Equal("200", received.Summary);
        Assert.Equal(("DISCREPANCY", "12.000", "8.000"), (StatusOf(received), Text(received, "receivedQuantity"), Text(received, "discrepancyQuantity")));
        Assert.Equal((15m, 10m, 0m, 8m), await BalancesAsync(f.Variant)); // 8 stay in TRANSIT
        Assert.Equal("COMPLETED", StatusOf(await GetRequestAsync(f.RequestId))); // closed at receipt (Q6)
        Assert.Equal(0, await OpenRequestsAsync(f.Variant)); // shelf 15 + in transit 8 is above the minimum 3 (ADR-012), and the policy is untouched
        Assert.Equal(1, await MovementsAsync(f.Variant, "TRANSFER_RECEIPT"));
        await AssertMatchesContractAsync("ReplenishmentShipmentDetail", received);
        await AssertSumsAsync(); // TRANSIT.OnHand = open discrepancy quantity
    }

    [Fact]
    public async Task A_receipt_of_zero_writes_no_movement_and_the_whole_quantity_is_the_discrepancy()
    {
        var f = await ShippedAsync();

        var received = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "0.000"));

        Assert.Equal("200", received.Summary);
        Assert.Equal(("DISCREPANCY", "0.000", "20.000"), (StatusOf(received), Text(received, "receivedQuantity"), Text(received, "discrepancyQuantity")));
        Assert.Equal(0, await MovementsAsync(f.Variant, "TRANSFER_RECEIPT"));
        Assert.Equal((3m, 10m, 0m, 20m), await BalancesAsync(f.Variant));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task A_receipt_above_the_shipped_quantity_or_with_fractions_on_an_integral_unit_changes_nothing()
    {
        var f = await ShippedAsync();
        var before = await BalancesAsync(f.Variant);
        var shipmentBody = (await GetShipmentAsync(f.ShipmentId)).Body;
        var events = await EventCountAsync(f.RequestId);

        Assert.Equal("409 QUANTITY_EXCEEDS_SHIPPED", (await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "21.000"))).Summary);
        Assert.Equal("409 FRACTION_NOT_ALLOWED", (await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "5.500"))).Summary); // checked before the shipped quantity

        Assert.Equal(before, await BalancesAsync(f.Variant));
        Assert.Equal(shipmentBody, (await GetShipmentAsync(f.ShipmentId)).Body);
        Assert.Equal((0, events), (await MovementsAsync(f.Variant, "TRANSFER_RECEIPT"), await EventCountAsync(f.RequestId)));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task A_fractional_receipt_is_allowed_on_a_fractional_unit()
    {
        var f = await ShippedAsync("20.000", fractional: true);
        Assert.Equal("409 QUANTITY_EXCEEDS_SHIPPED", (await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "20.001"))).Summary);

        var received = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "12.250"));

        Assert.Equal(("200", "DISCREPANCY", "7.750"), (received.Summary, StatusOf(received), Text(received, "discrepancyQuantity")));

        Assert.Equal(15.25m, await BalanceAsync(f.Variant, 1));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task A_second_receipt_of_a_received_shipment_is_an_invalid_transition_and_a_stale_ETag_is_checked_first()
    {
        var f = await ShippedAsync();
        var received = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "20.000"));
        Assert.Equal("200", received.Summary);

        Assert.Equal("409 STALE_VERSION", (await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "20.000"))).Summary); // old ETag
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Shelf(), Receive(f.ShipmentId, received.ETag, "20.000"))).Summary); // current ETag, already received

        Assert.Equal(1, await MovementsAsync(f.Variant, "TRANSFER_RECEIPT"));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task A_receipt_that_completes_the_request_creates_exactly_one_new_request_when_the_shelf_is_at_the_minimum()
    {
        var f = await ShippedAsync(); // the SHIPPED request blocks a new one
        await PolicyAsync(f.Variant, 30m, 20m); // the minimum rises while the request is open: the next stock event evaluates
        Assert.Equal(1, await OpenRequestsAsync(f.Variant));

        var key = NewKey();
        var received = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "20.000", key));
        var replay = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "20.000", key));

        Assert.Equal(("200", "200", received.Body), (received.Summary, replay.Summary, replay.Body));
        Assert.Equal("COMPLETED", StatusOf(await GetRequestAsync(f.RequestId)));
        Assert.Equal(1, await OpenRequestsAsync(f.Variant)); // shelf 23 <= 30 and the old request is closed: exactly one new request
        var created = await StockDbChecks.ScalarAsync<string>(fx.Db.ConnectionString, $"SELECT TOP 1 CAST(TriggerType AS varchar(30)) + ':' + CAST(TriggerReferenceId AS varchar(20)) FROM ReplenishmentRequests WHERE VariantId = {f.Variant} AND IsOpen = 1");
        Assert.Equal($"RECEIPT:{f.ShipmentId}", created);
        await AssertSumsAsync();
    }

    // ---------- resolve ----------

    private async Task<Flight> ShortAsync(string received = "12.000", string shipped = "20.000")
    {
        var f = await ShippedAsync(shipped);
        var short1 = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, received));
        Assert.Equal("200", short1.Summary);
        return f with { ShipmentETag = short1.ETag! };
    }

    [Fact]
    public async Task Return_to_warehouse_moves_the_difference_back_and_a_write_off_removes_it_from_the_stock()
    {
        var back = await ShortAsync();
        var lost = await ShortAsync();
        var projectedBefore = (await StockScenario.OnHandSumAsync(fx, [back.Variant]), await StockScenario.OnHandSumAsync(fx, [lost.Variant]));

        var returned = await Send(Manager(), Resolve(back.ShipmentId, back.ShipmentETag, "RETURN_TO_WAREHOUSE", "  Found in the corridor  "));
        var written = await Send(Manager(), Resolve(lost.ShipmentId, lost.ShipmentETag, "WRITE_OFF", "Damaged"));

        Assert.Equal(("200", "RESOLVED", "RETURN_TO_WAREHOUSE", "Found in the corridor"), (returned.Summary, StatusOf(returned), Text(returned, "resolution"), Text(returned, "resolutionReason")));
        Assert.Equal(("200", "RESOLVED", "WRITE_OFF"), (written.Summary, StatusOf(written), Text(written, "resolution")));
        Assert.NotEqual(JsonValueKind.Null, Json(returned).GetProperty("resolvedBy").ValueKind);
        Assert.Equal((15m, 18m, 0m, 0m), await BalancesAsync(back.Variant)); // 10 + 8 back
        Assert.Equal((15m, 10m, 0m, 0m), await BalancesAsync(lost.Variant)); // the 8 are gone
        Assert.Equal((1, 0), (await MovementsAsync(back.Variant, "TRANSFER_RETURN"), await MovementsAsync(back.Variant, "TRANSFER_LOSS")));
        Assert.Equal((0, 1), (await MovementsAsync(lost.Variant, "TRANSFER_RETURN"), await MovementsAsync(lost.Variant, "TRANSFER_LOSS")));
        Assert.Equal(projectedBefore.Item1, await StockScenario.OnHandSumAsync(fx, [back.Variant])); // a return keeps the projected stock
        Assert.Equal(projectedBefore.Item2 - 8m, await StockScenario.OnHandSumAsync(fx, [lost.Variant])); // a write-off lowers it by the difference

        var loss = Json(await Send(Manager(), Request(HttpMethod.Get, $"/api/v1/stock/movements?variantId={lost.Variant}&movementType=TRANSFER_LOSS"))).GetProperty("items").EnumerateArray().Single();
        Assert.Equal(("TRANSIT", "LOSS", "8.000", lost.ShipmentId), (loss.GetProperty("from").GetString(), loss.GetProperty("to").GetString(), loss.GetProperty("quantity").GetString(), loss.GetProperty("reference").GetProperty("id").GetInt64()));
        await AssertMatchesContractAsync("ReplenishmentShipmentDetail", returned);
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Resolving_a_shipment_that_is_not_in_DISCREPANCY_is_an_invalid_transition_and_a_second_resolution_too()
    {
        var f = await ShippedAsync();
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Manager(), Resolve(f.ShipmentId, f.ShipmentETag))).Summary); // IN_TRANSIT

        var full = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "20.000"));
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Manager(), Resolve(f.ShipmentId, full.ETag))).Summary); // RECEIVED, nothing to resolve

        var s = await ShortAsync();
        var resolved = await Send(Manager(), Resolve(s.ShipmentId, s.ShipmentETag));
        Assert.Equal("200", resolved.Summary);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Manager(), Resolve(s.ShipmentId, resolved.ETag))).Summary);
        Assert.Equal(1, await MovementsAsync(s.Variant, "TRANSFER_LOSS"));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Resolving_a_discrepancy_evaluates_the_shelf_and_creates_exactly_one_new_request()
    {
        var f = await ShortAsync(); // shelf 15, in transit 8, request COMPLETED
        await PolicyAsync(f.Variant, 15m, 20m); // 15 + 8 is above 15: nothing yet
        Assert.Equal(0, await OpenRequestsAsync(f.Variant));

        var resolved = await Send(Manager(), Resolve(f.ShipmentId, f.ShipmentETag, "WRITE_OFF", "Lost"));

        Assert.Equal("200", resolved.Summary);
        Assert.Equal(1, await OpenRequestsAsync(f.Variant)); // the in-transit quantity fell: 15 <= 15
        var created = await StockDbChecks.ScalarAsync<string>(fx.Db.ConnectionString, $"SELECT TOP 1 CAST(TriggerType AS varchar(30)) + ':' + CAST(TriggerReferenceId AS varchar(20)) FROM ReplenishmentRequests WHERE VariantId = {f.Variant} AND IsOpen = 1");
        Assert.Equal($"DISCREPANCY_RESOLUTION:{f.ShipmentId}", created);
        await AssertSumsAsync();
    }

    // ---------- cancel remainder ----------

    [Fact]
    public async Task Cancel_remainder_of_a_prepared_request_cancels_it_releases_the_reservation_and_re_triggers_the_evaluator()
    {
        var r = await PreparedAsync();
        Assert.Equal(20m, await BalanceAsync(r.Variant, 2, "Reserved"));

        var cancelled = await Send(Manager(), CancelRemainder(r.Id, r.ETag, "  Not needed any more  "));

        Assert.Equal("200", cancelled.Summary);
        Assert.Equal(("CANCELLED", "20.000", "0.000", "0.000", "Not needed any more"), (StatusOf(cancelled), Text(cancelled, "cancelled"), Text(cancelled, "remaining"), Text(cancelled, "reserved"), Text(cancelled, "cancelReason")));
        Assert.NotEqual(JsonValueKind.Null, Json(cancelled).GetProperty("cancelledBy").ValueKind);
        Assert.Equal(["CREATED", "PREPARATION_STARTED", "RESERVATION_CHANGED", "REMAINDER_CANCELLED"], EventTypes(cancelled));
        var last = Json(cancelled).GetProperty("events").EnumerateArray().Last();
        Assert.Equal(("20.000", "Not needed any more"), (last.GetProperty("newQuantity").GetString(), last.GetProperty("reason").GetString()));
        Assert.Equal((30m, 0m), (await BalanceAsync(r.Variant, 2), await BalanceAsync(r.Variant, 2, "Reserved")));
        Assert.Equal(1, await OpenRequestsAsync(r.Variant)); // shelf 3 <= 3 and the old request is closed: a new CREATED request
        var created = await StockDbChecks.ScalarAsync<string>(fx.Db.ConnectionString, $"SELECT TOP 1 CAST(TriggerType AS varchar(30)) + ':' + CAST(TriggerReferenceId AS varchar(20)) FROM ReplenishmentRequests WHERE VariantId = {r.Variant} AND IsOpen = 1");
        Assert.Equal($"REMAINDER_CANCEL:{r.Id}", created);
        await AssertMatchesContractAsync("ReplenishmentRequest", cancelled);
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Cancel_remainder_after_a_partial_shipment_gives_SHIPPED_until_the_shipment_is_received_then_COMPLETED()
    {
        var f = await ShippedAsync("5.000"); // PARTIALLY_SHIPPED, reserved 15, shipment of 5 in transit
        var request = await GetRequestAsync(f.RequestId);
        Assert.Equal(("PARTIALLY_SHIPPED", "15.000"), (StatusOf(request), Text(request, "reserved")));
        Assert.Equal("0.000", Json(await Send(Manager(), Request(HttpMethod.Get, $"/api/v1/variants/{f.Variant}"))).GetProperty("stock").GetProperty("committed").GetString()); // everything is reserved or shipped

        var cancelled = await Send(Manager(), CancelRemainder(f.RequestId, f.RequestETag));

        Assert.Equal("200", cancelled.Summary);
        Assert.Equal(("SHIPPED", "15.000", "0.000", "0.000", "5.000"), (StatusOf(cancelled), Text(cancelled, "cancelled"), Text(cancelled, "remaining"), Text(cancelled, "reserved"), Text(cancelled, "shipped")));
        Assert.Equal(JsonValueKind.Null, Json(cancelled).GetProperty("cancelReason").ValueKind); // only CANCELLED carries cancel data
        Assert.Equal((0m, 25m), (await BalanceAsync(f.Variant, 2, "Reserved"), await BalanceAsync(f.Variant, 2)));
        Assert.Equal(1, await OpenRequestsAsync(f.Variant)); // still open: SHIPPED
        Assert.Equal("0.000", Json(await Send(Manager(), Request(HttpMethod.Get, $"/api/v1/variants/{f.Variant}"))).GetProperty("stock").GetProperty("committed").GetString());
        await AssertSumsAsync();

        var received = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "5.000"));

        Assert.Equal("200", received.Summary);
        var done = await GetRequestAsync(f.RequestId);
        Assert.Equal(("COMPLETED", "15.000"), (StatusOf(done), Text(done, "cancelled")));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Cancel_remainder_completes_at_once_when_everything_shipped_was_received_and_works_from_ON_HOLD()
    {
        var f = await ShippedAsync("5.000");
        var received = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "5.000"));
        Assert.Equal("200", received.Summary);
        Assert.Equal("PARTIALLY_SHIPPED", StatusOf(await GetRequestAsync(f.RequestId))); // a receipt alone does not complete a request that still has a remainder
        var request = await GetRequestAsync(f.RequestId);

        var cancelled = await Send(Manager(), CancelRemainder(f.RequestId, request.ETag));

        Assert.Equal(("200", "COMPLETED", "15.000"), (cancelled.Summary, StatusOf(cancelled), Text(cancelled, "cancelled")));
        Assert.Equal(["RESERVATION_CHANGED", "REMAINDER_CANCELLED", "COMPLETED"], EventTypes(cancelled).TakeLast(3));

        var onHold = await OpenAsync();
        var held = await Send(Warehouse(), Prepare(onHold.Id, onHold.ETag));
        var hold = await Send(Warehouse(), Hold(onHold.Id, held.ETag));
        Assert.Equal("ON_HOLD", StatusOf(hold));
        var fromHold = await Send(Manager(), CancelRemainder(onHold.Id, hold.ETag));
        Assert.Equal(("200", "CANCELLED"), (fromHold.Summary, StatusOf(fromHold)));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Cancel_remainder_is_refused_for_CREATED_SHIPPED_and_closed_requests()
    {
        var created = await OpenAsync();
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Manager(), CancelRemainder(created.Id, created.ETag))).Summary);

        var shipped = await ShippedAsync();
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Manager(), CancelRemainder(shipped.RequestId, shipped.RequestETag))).Summary);

        var done = await Send(Shelf(), Receive(shipped.ShipmentId, shipped.ShipmentETag, "20.000"));
        Assert.Equal("200", done.Summary);
        var completed = await GetRequestAsync(shipped.RequestId);
        Assert.Equal("409 INVALID_STATE_TRANSITION", (await Send(Manager(), CancelRemainder(shipped.RequestId, completed.ETag))).Summary);
        await AssertSumsAsync();
    }

    [Fact]
    public async Task A_top_up_of_a_PARTIALLY_SHIPPED_request_without_reservation_and_stock_waits_in_ON_HOLD_and_ON_HOLD_stays_409()
    {
        var r = await PreparedAsync("10.000"); // quantity 20, warehouse 10: reserves 10
        var shipped = await ShipMoreAsync(r.Variant, r.Id, r.ETag, "10.000");
        var request = await GetRequestAsync(r.Id);
        Assert.Equal(("PARTIALLY_SHIPPED", "0.000", "10.000"), (StatusOf(request), Text(request, "reserved"), Text(request, "remaining")));
        Assert.Equal(0m, await BalanceAsync(r.Variant, 2)); // nothing left at the warehouse

        var held = await Send(Warehouse(), Prepare(r.Id, shipped.RequestETag));

        Assert.Equal(("200", "ON_HOLD", "0.000"), (held.Summary, StatusOf(held), Text(held, "reserved")));
        var hold = Json(held).GetProperty("events").EnumerateArray().Last();
        Assert.Equal("PUT_ON_HOLD", hold.GetProperty("type").GetString());
        Assert.False(string.IsNullOrWhiteSpace(hold.GetProperty("reason").GetString()));
        Assert.Equal("409 INSUFFICIENT_STOCK", (await Send(Warehouse(), Prepare(r.Id, held.ETag))).Summary);
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Committed_follows_quantity_minus_shipped_minus_cancelled_minus_reserved()
    {
        var f = await ShippedAsync("5.000");
        var hold = await Send(Warehouse(), Hold(f.RequestId, f.RequestETag)); // reserved 15 released: committed 15
        string Committed(Reply r) => Json(r).GetProperty("stock").GetProperty("committed").GetString()!;
        Assert.Equal("15.000", Committed(await Send(Manager(), Request(HttpMethod.Get, $"/api/v1/variants/{f.Variant}"))));

        var cancelled = await Send(Manager(), CancelRemainder(f.RequestId, hold.ETag));

        Assert.Equal("200", cancelled.Summary);
        Assert.Equal("0.000", Committed(await Send(Manager(), Request(HttpMethod.Get, $"/api/v1/variants/{f.Variant}"))));
        var page = await Send(Manager(), Request(HttpMethod.Get, "/api/v1/stock/balances?pageSize=100&sort=-variantId"));
        await AssertMatchesContractAsync("StockBalancePage", page);
        await AssertSumsAsync();
    }

    // ---------- idempotency and concurrency ----------

    [Fact]
    public async Task Ten_parallel_receives_with_one_key_write_one_movement_and_nine_replays()
    {
        var f = await ShippedAsync();
        var key = NewKey();

        var replies = await RunTogether(Enumerable.Range(0, 10).Select<int, Func<Task<Reply>>>(_ => () => Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "12.000", key))));

        Assert.All(replies, x => Assert.Equal("200", x.Summary));
        Assert.Single(replies.Select(x => x.Body).Distinct());
        Assert.Single(replies.Select(x => x.ETag).Distinct());
        Assert.Equal(1, await MovementsAsync(f.Variant, "TRANSFER_RECEIPT"));
        Assert.Equal(1, await StockScenario.IdempotencyCountAsync(fx, key));
        Assert.Equal((15m, 10m, 0m, 8m), await BalancesAsync(f.Variant));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Two_receives_with_two_keys_and_one_ETag_give_one_200_and_one_409_STALE_VERSION()
    {
        var f = await ShippedAsync();

        var replies = await RunTogether([() => Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "20.000")), () => Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "20.000"))]);

        Assert.Equal(["200", "409 STALE_VERSION"], replies.Select(x => x.Summary).Order(StringComparer.Ordinal));
        Assert.Equal(1, await MovementsAsync(f.Variant, "TRANSFER_RECEIPT"));
        Assert.Equal((23m, 0m), (await BalanceAsync(f.Variant, 1), await BalanceAsync(f.Variant, 3)));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task A_key_is_replayed_for_the_same_request_and_reused_409_for_another_quantity_resolution_or_reason()
    {
        var f = await ShippedAsync();
        var key = NewKey();
        var first = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "12.000", key));
        Assert.Equal("200", first.Summary);

        var replay = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "12.000", key)); // even with the old ETag: the replay comes before STALE_VERSION
        Assert.Equal(("200", first.Body, first.ETag), (replay.Summary, replay.Body, replay.ETag));
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", (await Send(Shelf(), Receive(f.ShipmentId, first.ETag, "13.000", key))).Summary);

        var resolveKey = NewKey();
        var resolved = await Send(Manager(), Resolve(f.ShipmentId, first.ETag, "WRITE_OFF", "Lost", resolveKey));
        Assert.Equal("200", resolved.Summary);
        Assert.Equal(("200", resolved.Body), ((await Send(Manager(), Resolve(f.ShipmentId, first.ETag, "WRITE_OFF", "Lost", resolveKey))).Summary, resolved.Body));
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", (await Send(Manager(), Resolve(f.ShipmentId, resolved.ETag, "RETURN_TO_WAREHOUSE", "Lost", resolveKey))).Summary);
        Assert.Equal("409 IDEMPOTENCY_KEY_REUSED", (await Send(Manager(), Resolve(f.ShipmentId, resolved.ETag, "WRITE_OFF", "Other", resolveKey))).Summary);

        Assert.Equal((1, 1), (await MovementsAsync(f.Variant, "TRANSFER_RECEIPT"), await MovementsAsync(f.Variant, "TRANSFER_LOSS")));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Cancel_remainder_replays_with_one_key_and_two_keys_with_one_ETag_give_one_200()
    {
        var r = await PreparedAsync();
        var key = NewKey();

        var replies = await RunTogether(Enumerable.Range(0, 5).Select<int, Func<Task<Reply>>>(_ => () => Send(Manager(), CancelRemainder(r.Id, r.ETag, key: key))));

        Assert.All(replies, x => Assert.Equal("200", x.Summary));
        Assert.Single(replies.Select(x => x.Body).Distinct());
        Assert.Equal(1, await CountAsync("ReplenishmentEvents", $"ReplenishmentRequestId = {r.Id} AND EventType = 'REMAINDER_CANCELLED'"));

        var other = await PreparedAsync();
        var two = await RunTogether([() => Send(Manager(), CancelRemainder(other.Id, other.ETag)), () => Send(Manager(), CancelRemainder(other.Id, other.ETag))]);
        Assert.Equal(["200", "409 STALE_VERSION"], two.Select(x => x.Summary).Order(StringComparer.Ordinal));
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Receive_and_cancel_remainder_race_in_both_orders_without_deadlock_and_end_in_the_same_state()
    {
        for (var round = 0; round < 6; round++)
        {
            var f = await ShippedAsync("5.000"); // PARTIALLY_SHIPPED with a shipment in transit: a receipt does not touch the request row
            var calls = new List<Func<Task<Reply>>>
            {
                () => Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "5.000")),
                () => Send(Manager(), CancelRemainder(f.RequestId, f.RequestETag)),
            };
            if (round % 2 == 1) calls.Reverse(); // alternate which one is started first

            var replies = await RunTogether(calls);

            Assert.All(replies, x => Assert.Equal("200", x.Summary)); // both are legal in either order
            var request = await GetRequestAsync(f.RequestId);
            Assert.Equal(("COMPLETED", "15.000", "5.000"), (StatusOf(request), Text(request, "cancelled"), Text(request, "shipped")));
            Assert.Equal("RECEIVED", StatusOf(await GetShipmentAsync(f.ShipmentId)));
            Assert.Equal((8m, 25m, 0m, 0m), await BalancesAsync(f.Variant));
            Assert.True(replies.Max(x => x.Elapsed) < TimeSpan.FromSeconds(20));
        }

        await AssertSumsAsync();
    }

    [Fact]
    public async Task Receives_sales_prepares_holds_cancels_and_a_count_in_parallel_do_not_deadlock_and_keep_every_invariant()
    {
        var a = await ShippedAsync();
        var b = await ShippedAsync();
        var c = await PreparedAsync();
        var d = await ShippedAsync("5.000");
        var created = await Send(Warehouse(), Request(HttpMethod.Post, Counts,
            new { lines = new[] { new { variantId = c.Variant, location = "WAREHOUSE", countedQuantity = "31.000", reason = "COUNT" } } }, key: NewKey()));
        Assert.Equal("201", created.Summary);
        var countId = Json(created).GetProperty("stockCountId").GetInt64();
        var calls = new List<Func<Task<Reply>>>
        {
            () => Send(Manager(), Request(HttpMethod.Post, "/api/v1/sales", new { lines = new[] { new { variantId = a.Variant, quantity = "1.000" }, new { variantId = b.Variant, quantity = "1.000" } } }, key: NewKey())),
            () => Send(Manager(), Request(HttpMethod.Post, "/api/v1/sales", new { lines = new[] { new { variantId = b.Variant, quantity = "1.000" }, new { variantId = a.Variant, quantity = "1.000" } } }, key: NewKey())),
            () => Send(Manager(), Request(HttpMethod.Post, "/api/v1/sales", new { lines = new[] { new { variantId = b.Variant, quantity = "1.000" }, new { variantId = c.Variant, quantity = "1.000" } } }, key: NewKey())),
            () => Send(Manager(), Request(HttpMethod.Post, "/api/v1/sales", new { lines = new[] { new { variantId = c.Variant, quantity = "1.000" }, new { variantId = a.Variant, quantity = "1.000" } } }, key: NewKey())),
            () => Send(Shelf(), Receive(a.ShipmentId, a.ShipmentETag, "20.000")),
            () => Send(Shelf(), Receive(b.ShipmentId, b.ShipmentETag, "11.000")),
            () => Send(Manager(), Resolve(b.ShipmentId, b.ShipmentETag, "RETURN_TO_WAREHOUSE", "race")), // loses: the shipment is still IN_TRANSIT or the ETag is stale
            () => Send(Warehouse(), Hold(c.Id, c.ETag)),
            () => Send(Manager(), CancelRemainder(c.Id, c.ETag)),
            () => Send(Warehouse(), Prepare(c.Id, c.ETag)),
            () => Send(Manager(), CancelRemainder(d.RequestId, d.RequestETag)),
            () => Send(Shelf(), Receive(d.ShipmentId, d.ShipmentETag, "5.000")),
            () => Send(Manager(), Request(HttpMethod.Post, $"{Counts}/{countId}/approve", ifMatch: created.ETag, key: NewKey())),
        };

        var replies = await RunTogether(calls);

        Assert.All(replies, x => Assert.Contains(x.Summary, new[] { "200", "201", "409 STALE_VERSION", "409 INVALID_STATE_TRANSITION" }));
        Assert.All(replies.Take(4), x => Assert.Equal("201", x.Summary));
        Assert.Equal("200", replies[4].Summary);
        Assert.Equal("200", replies[5].Summary);
        Assert.NotEqual("200", replies[6].Summary);
        Assert.True(replies.Max(x => x.Elapsed) < TimeSpan.FromSeconds(30));
        await AssertSumsAsync();
    }

    // ---------- tamper and faults ----------

    [Fact]
    public async Task A_tampered_TRANSIT_balance_makes_the_receipt_a_500_that_rolls_everything_back_and_a_retry_works_after_the_repair()
    {
        var f = await ShippedAsync();
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE StockBalances SET OnHand = 5 WHERE VariantId = {f.Variant} AND LocationId = 3");
        var key = NewKey();
        var snapshot = (await GetShipmentAsync(f.ShipmentId)).Body;
        var requestBody = (await GetRequestAsync(f.RequestId)).Body;
        var events = await EventCountAsync(f.RequestId);

        var broken = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "20.000", key));

        Assert.Equal("500 INTERNAL_ERROR", broken.Summary);
        Assert.Equal((snapshot, requestBody), ((await GetShipmentAsync(f.ShipmentId)).Body, (await GetRequestAsync(f.RequestId)).Body));
        Assert.Equal((3m, 5m), (await BalanceAsync(f.Variant, 1), await BalanceAsync(f.Variant, 3)));
        Assert.Equal((0, events, 0), (await MovementsAsync(f.Variant, "TRANSFER_RECEIPT"), await EventCountAsync(f.RequestId), await StockScenario.IdempotencyCountAsync(fx, key)));

        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE StockBalances SET OnHand = 20 WHERE VariantId = {f.Variant} AND LocationId = 3");
        var retry = await Send(Shelf(), Receive(f.ShipmentId, f.ShipmentETag, "20.000", key));
        Assert.Equal("200", retry.Summary);
        await AssertSumsAsync();
    }

    [Fact]
    public async Task A_tampered_TRANSIT_balance_makes_the_resolution_a_500_that_rolls_everything_back()
    {
        var f = await ShortAsync(); // TRANSIT holds 8
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE StockBalances SET OnHand = 3 WHERE VariantId = {f.Variant} AND LocationId = 3");
        var snapshot = (await GetShipmentAsync(f.ShipmentId)).Body;

        var broken = await Send(Manager(), Resolve(f.ShipmentId, f.ShipmentETag, "RETURN_TO_WAREHOUSE", "x"));

        Assert.Equal("500 INTERNAL_ERROR", broken.Summary);
        Assert.Equal(snapshot, (await GetShipmentAsync(f.ShipmentId)).Body);
        Assert.Equal((10m, 3m), (await BalanceAsync(f.Variant, 2), await BalanceAsync(f.Variant, 3)));
        Assert.Equal(0, await MovementsAsync(f.Variant, "TRANSFER_RETURN"));
        await StockDbChecks.ExecuteAsync(fx.Db.ConnectionString, $"UPDATE StockBalances SET OnHand = 8 WHERE VariantId = {f.Variant} AND LocationId = 3");
        await AssertSumsAsync();
    }

    [Theory]
    [InlineData("receive")]
    [InlineData("resolve")]
    [InlineData("cancel-remainder")]
    public async Task A_failure_after_the_real_ledger_write_is_500_and_leaves_nothing_behind(string operation)
    {
        var f = operation == "cancel-remainder" ? await ShippedAsync("5.000") : operation == "resolve" ? await ShortAsync() : await ShippedAsync();
        var calls = new List<string>();
        var key = NewKey();
        var shipmentBody = (await GetShipmentAsync(f.ShipmentId)).Body;
        var requestBody = (await GetRequestAsync(f.RequestId)).Body;
        var balances = await BalancesAsync(f.Variant);
        var events = await EventCountAsync(f.RequestId);
        var movements = await CountAsync("StockMovements", $"VariantId = {f.Variant}");

        await using var failing = new ApiFactory(fx, "Production")
        {
            ExtraServices = s =>
            {
                s.AddScoped<IStockLedger>(sp => new RecordingLedger(new StockLedger(sp.GetRequiredService<YapiMarketDbContext>()), calls));
                s.AddScoped<IIdempotencyStore>(sp => new CompleteFails(new IdempotencyStore(sp.GetRequiredService<YapiMarketDbContext>())));
            },
        };
        var role = operation == "receive" ? AuthRoles.Shelf : AuthRoles.Manager;
        var broken = AuthHttp.BearerClient(failing, fx.Token(role));
        HttpRequestMessage Build() => operation switch
        {
            "receive" => Receive(f.ShipmentId, f.ShipmentETag, "12.000", key),
            "resolve" => Resolve(f.ShipmentId, f.ShipmentETag, "RETURN_TO_WAREHOUSE", "Found", key),
            _ => CancelRemainder(f.RequestId, f.RequestETag, key: key),
        };

        var reply = await Send(broken, Build());

        Assert.Equal("500 INTERNAL_ERROR", reply.Summary);
        Assert.Equal([operation == "receive" ? "post:Posted" : operation == "resolve" ? "post:Posted" : "release:True"], calls); // the ledger really wrote before the failure
        Assert.Equal((shipmentBody, requestBody), ((await GetShipmentAsync(f.ShipmentId)).Body, (await GetRequestAsync(f.RequestId)).Body));
        Assert.Equal(balances, await BalancesAsync(f.Variant));
        Assert.Equal((events, movements, 0), (await EventCountAsync(f.RequestId), await CountAsync("StockMovements", $"VariantId = {f.Variant}"), await StockScenario.IdempotencyCountAsync(fx, key)));
        await AssertSumsAsync();

        var retry = await Send(role == AuthRoles.Shelf ? Shelf() : Manager(), Build()); // same key, same ETag, healthy host
        Assert.Equal("200", retry.Summary);
        await AssertSumsAsync();
    }

    private sealed class RecordingLedger(IStockLedger inner, List<string> calls) : IStockLedger
    {
        public async Task<LedgerPostResult> PostAsync(IReadOnlyList<StockMovement> movements, CancellationToken cancellationToken = default)
        {
            var result = await inner.PostAsync(movements, cancellationToken);
            lock (calls) calls.Add("post:" + result.GetType().Name);
            return result;
        }

        public Task<bool> ReserveAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default) => inner.ReserveAsync(variantId, quantity, cancellationToken);

        public async Task<bool> ReleaseAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default)
        {
            var ok = await inner.ReleaseAsync(variantId, quantity, cancellationToken);
            lock (calls) calls.Add("release:" + ok);
            return ok;
        }
    }

    private sealed class CompleteFails(IIdempotencyStore inner) : IIdempotencyStore
    {
        public Task<IdempotencyBeginResult> BeginAsync(IdempotencyScope scope, string requestHash, CancellationToken cancellationToken = default) =>
            inner.BeginAsync(scope, requestHash, cancellationToken);

        public Task CompleteAsync(IdempotencyScope scope, string requestHash, StoredResponse response, DateTimeOffset createdAt, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("injected failure in IIdempotencyStore.CompleteAsync");
    }

    // ---------- reads ----------

    [Fact]
    public async Task The_shipment_list_filters_sorts_pages_and_matches_the_contract_and_unknown_ids_are_404()
    {
        var a = await ShippedAsync();
        var b = await ShortAsync();
        var c = await ShippedAsync("5.000");

        var all = await Send(Shelf(), Request(HttpMethod.Get, $"{Shipments}?pageSize=100&sort=replenishmentShipmentId"));
        var ids = Json(all).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("shipmentId").GetInt64()).ToArray();
        Assert.Contains(a.ShipmentId, ids);
        Assert.Equal(ids.Order(), ids);
        await AssertMatchesContractAsync("ReplenishmentShipmentPage", all);

        Items(await Send(Shelf(), Request(HttpMethod.Get, $"{Shipments}?status=IN_TRANSIT&variantId={a.Variant}")), out var inTransit);
        Assert.Equal([a.ShipmentId], inTransit);
        Items(await Send(Shelf(), Request(HttpMethod.Get, $"{Shipments}?status=DISCREPANCY&status=RESOLVED&variantId={b.Variant}")), out var discrepancy);
        Assert.Equal([b.ShipmentId], discrepancy);
        Items(await Send(Shelf(), Request(HttpMethod.Get, $"{Shipments}?requestId={c.RequestId}")), out var byRequest);
        Assert.Equal([c.ShipmentId], byRequest);
        Items(await Send(Shelf(), Request(HttpMethod.Get, $"{Shipments}?variantId={a.Variant}&status=RECEIVED")), out var none);
        Assert.Empty(none);

        var newest = await Send(Shelf(), Request(HttpMethod.Get, $"{Shipments}?pageSize=1"));
        Assert.Equal(1, Json(newest).GetProperty("items").GetArrayLength());
        Assert.True(Json(newest).GetProperty("totalCount").GetInt32() >= 3);
        Assert.Equal(ids.Max(), Json(newest).GetProperty("items")[0].GetProperty("shipmentId").GetInt64()); // default -shippedAt

        foreach (var bad in new[] { "status=NOPE", "status=", "status=in_transit", "variantId=0", "requestId=abc", "requestId=0", "sort=quantity", "page=0", "pageSize=101" })
        {
            Assert.Equal("400 VALIDATION_FAILED", (await Send(Shelf(), Request(HttpMethod.Get, $"{Shipments}?{bad}"))).Summary);
        }

        Assert.Equal("404 NOT_FOUND", (await GetShipmentAsync(99999999)).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(Shelf(), Request(HttpMethod.Get, $"{Shipments}/abc"))).Summary);
        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Request(HttpMethod.Get, Shipments))).Summary);
        var read = await GetShipmentAsync(a.ShipmentId);
        await AssertMatchesContractAsync("ReplenishmentShipmentDetail", read);
        Assert.Equal(read.ETag, Text(read, "etag"));
    }

    private static void Items(Reply reply, out long[] ids)
    {
        Assert.Equal("200", reply.Summary);
        ids = Json(reply).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("shipmentId").GetInt64()).ToArray();
    }

    // ---------- pipeline: roles, CSRF, 428, 400, 415, 404 ----------

    [Fact]
    public async Task Roles_receive_is_manager_and_shelf_resolve_and_cancel_remainder_are_manager_only()
    {
        var f = await ShippedAsync("5.000");
        var s = await ShortAsync();

        foreach (var role in new[] { AuthRoles.Warehouse, AuthRoles.Sales, AuthRoles.Purchasing })
        {
            Assert.Equal("403 FORBIDDEN", (await Send(fx.ClientWithBearer(role), Receive(f.ShipmentId, f.ShipmentETag, "5.000"))).Summary);
        }

        foreach (var role in new[] { AuthRoles.Shelf, AuthRoles.Warehouse, AuthRoles.Sales, AuthRoles.Purchasing })
        {
            Assert.Equal("403 FORBIDDEN", (await Send(fx.ClientWithBearer(role), Resolve(s.ShipmentId, s.ShipmentETag))).Summary);
            Assert.Equal("403 FORBIDDEN", (await Send(fx.ClientWithBearer(role), CancelRemainder(f.RequestId, f.RequestETag))).Summary);
        }

        Assert.Equal("401 UNAUTHENTICATED", (await Send(fx.Anonymous(), Receive(f.ShipmentId, f.ShipmentETag, "5.000"))).Summary);
        Assert.Equal(f.ShipmentETag, (await GetShipmentAsync(f.ShipmentId)).ETag); // nothing changed
        Assert.Equal(s.ShipmentETag, (await GetShipmentAsync(s.ShipmentId)).ETag);
        Assert.Equal(f.RequestETag, (await GetRequestAsync(f.RequestId)).ETag);

        Assert.Equal("200", (await Send(Manager(), Receive(f.ShipmentId, f.ShipmentETag, "5.000"))).Summary); // a manager may receive too
        Assert.Equal("200", (await Send(Manager(), Resolve(s.ShipmentId, s.ShipmentETag))).Summary);
        foreach (var role in new[] { AuthRoles.Warehouse, AuthRoles.Sales, AuthRoles.Purchasing, AuthRoles.Shelf })
        {
            Assert.Equal("200", (await Send(fx.ClientWithBearer(role), Request(HttpMethod.Get, $"{Shipments}/{f.ShipmentId}"))).Summary); // Stock.Read
        }

        await AssertSumsAsync();
    }

    [Fact]
    public async Task The_cookie_channel_needs_the_antiforgery_token_and_bearer_is_exempt()
    {
        var f = await ShippedAsync();
        var s = await ShortAsync();
        var r = await PreparedAsync();
        var shelfWeb = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Shelf]));
        var managerWeb = await fx.SignInWebAsync(await fx.CreateUserAsync([AuthRoles.Manager]));

        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(shelfWeb.Client, Receive(f.ShipmentId, f.ShipmentETag, "20.000"))).Summary);
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(managerWeb.Client, Resolve(s.ShipmentId, s.ShipmentETag))).Summary);
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(managerWeb.Client, CancelRemainder(r.Id, r.ETag))).Summary);
        Assert.Equal("403 CSRF_TOKEN_INVALID", (await Send(shelfWeb.Client, CancelRemainder(r.Id, r.ETag))).Summary); // CSRF is checked before the role
        Assert.Equal(f.ShipmentETag, (await GetShipmentAsync(f.ShipmentId)).ETag);

        var withToken = Receive(f.ShipmentId, f.ShipmentETag, "20.000");
        withToken.Headers.TryAddWithoutValidation("X-XSRF-TOKEN", shelfWeb.Xsrf);
        Assert.Equal("200", (await Send(shelfWeb.Client, withToken)).Summary);
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Missing_If_Match_is_428_after_404_and_header_path_and_body_errors_are_400_or_415()
    {
        var f = await ShippedAsync();
        var s = await ShortAsync();
        var r = await PreparedAsync();
        var shelf = Shelf();
        var manager = Manager();

        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(shelf, Receive(f.ShipmentId, null, "1.000"))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, Resolve(s.ShipmentId, null))).Summary);
        Assert.Equal("428 PRECONDITION_REQUIRED", (await Send(manager, CancelRemainder(r.Id, null))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(shelf, Receive(99999999, null, "1.000"))).Summary); // 404 before 428
        Assert.Equal("404 NOT_FOUND", (await Send(shelf, Receive(99999999, f.ShipmentETag, "1.000"))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(manager, Resolve(99999999, s.ShipmentETag))).Summary);
        Assert.Equal("404 NOT_FOUND", (await Send(manager, CancelRemainder(99999999, r.ETag))).Summary);

        Assert.Equal("400 VALIDATION_FAILED", (await Send(shelf, Request(HttpMethod.Post, $"{Shipments}/{f.ShipmentId}/receive", new { receivedQuantity = "1.000" }, ifMatch: f.ShipmentETag))).Summary); // no key
        Assert.Equal("400 VALIDATION_FAILED", (await Send(shelf, Request(HttpMethod.Post, $"{Shipments}/abc/receive", new { receivedQuantity = "1.000" }, ifMatch: f.ShipmentETag, key: NewKey()))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(shelf, Receive(f.ShipmentId, "not-an-etag", "1.000"))).Summary);
        foreach (var bad in new string?[] { null, "", "abc", "-1.000", "1", "1.0", "1000000000.000", "1.0001" })
        {
            Assert.Equal("400 VALIDATION_FAILED", (await Send(shelf, Receive(f.ShipmentId, f.ShipmentETag, bad))).Summary);
        }

        Assert.Equal("400 VALIDATION_FAILED", (await Send(shelf, Request(HttpMethod.Post, $"{Shipments}/{f.ShipmentId}/receive", new { receivedQuantity = "1.000", extra = 1 }, ifMatch: f.ShipmentETag, key: NewKey()))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(shelf, Request(HttpMethod.Post, $"{Shipments}/{f.ShipmentId}/receive", new { receivedQuantity = 5 }, ifMatch: f.ShipmentETag, key: NewKey()))).Summary);
        foreach (var (resolution, reason) in new (string?, string?)[] { (null, "x"), ("WRITE_OFF", null), ("write_off", "x"), ("SPLIT", "x"), ("WRITE_OFF", "   "), ("WRITE_OFF", new string('x', 501)) })
        {
            Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, $"{Shipments}/{s.ShipmentId}/resolve", new { resolution, reason }, ifMatch: s.ShipmentETag, key: NewKey()))).Summary);
        }

        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, CancelRemainder(r.Id, r.ETag, "   "))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, CancelRemainder(r.Id, r.ETag, new string('x', 501)))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, $"{Requests}/{r.Id}/cancel-remainder", new { reason = "x", extra = 1 }, ifMatch: r.ETag, key: NewKey()))).Summary);
        Assert.Equal("400 VALIDATION_FAILED", (await Send(manager, Request(HttpMethod.Post, $"{Requests}/{r.Id}/cancel-remainder", new { reason = "x" }, ifMatch: r.ETag))).Summary); // no key

        foreach (var request in new[]
        {
            Request(HttpMethod.Post, $"{Shipments}/{f.ShipmentId}/receive", ifMatch: f.ShipmentETag, key: NewKey()),
            Request(HttpMethod.Post, $"{Shipments}/{s.ShipmentId}/resolve", ifMatch: s.ShipmentETag, key: NewKey()),
            Request(HttpMethod.Post, $"{Requests}/{r.Id}/cancel-remainder", ifMatch: r.ETag, key: NewKey()),
        })
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "text/plain");
            Assert.Equal("415 UNSUPPORTED_MEDIA_TYPE", (await Send(manager, request)).Summary);
        }

        Assert.Equal(f.ShipmentETag, (await GetShipmentAsync(f.ShipmentId)).ETag); // nothing changed
        Assert.Equal(s.ShipmentETag, (await GetShipmentAsync(s.ShipmentId)).ETag);
        Assert.Equal(r.ETag, (await GetRequestAsync(r.Id)).ETag);
        Assert.Equal("200", (await Send(shelf, Receive(f.ShipmentId, f.ShipmentETag, "20.000"))).Summary);
        await AssertSumsAsync();
    }

    [Fact]
    public async Task Unknown_routes_and_wrong_methods_of_the_new_paths_are_404_and_405_with_an_Allow_header()
    {
        var wrong = await Shelf().SendAsync(Request(HttpMethod.Get, $"{Shipments}/1/receive"), Ct);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, wrong.StatusCode);
        Assert.Equal("POST", string.Join(", ", wrong.Content.Headers.Allow));
        var list = await Shelf().SendAsync(Request(HttpMethod.Post, Shipments, new { }), Ct);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, list.StatusCode);
        Assert.Equal("GET", string.Join(", ", list.Content.Headers.Allow));
        var remainder = await Shelf().SendAsync(Request(HttpMethod.Get, $"{Requests}/1/cancel-remainder"), Ct);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, remainder.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await Shelf().SendAsync(Request(HttpMethod.Get, $"{Shipments}/1/unknown"), Ct)).StatusCode);
    }
}
