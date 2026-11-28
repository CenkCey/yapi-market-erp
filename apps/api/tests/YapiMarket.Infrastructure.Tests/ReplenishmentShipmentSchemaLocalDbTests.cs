using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using YapiMarket.Domain.Stock;
using YapiMarket.Infrastructure.Persistence;
using YapiMarket.Infrastructure.Stock;
using YapiMarket.TestSupport;

namespace YapiMarket.Infrastructure.Tests;

/// <summary>
/// Schema of ADR-049 amendment 2 (S2, migration AddReplenishmentShipments): per-state quantity CHECKs, S2 event shapes, the append-only shipments table,
/// the TRANSFER_DISPATCH movement rules and unique index, the reservation integrity query, the S1-data upgrade and the guarded Down.
/// </summary>
[Trait("Category", "LocalDb")]
public sealed class ReplenishmentShipmentSchemaLocalDbTests
{
    private const string PreviousMigrationId = "20261113142801_AddReplenishmentRequests";
    private const string Now = "SYSDATETIMEOFFSET() AT TIME ZONE 'UTC'";
    private const string Later = "DATEADD(SECOND, 1, SYSDATETIMEOFFSET()) AT TIME ZONE 'UTC'";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<SqlException> Rejected(string cs, string sql, int number, string expectedText)
    {
        var ex = await Assert.ThrowsAsync<SqlException>(() => StockDbChecks.ExecuteAsync(cs, sql, Ct));
        Assert.Equal(number, ex.Number);
        Assert.Contains(expectedText.Split('|'), alt => ex.Message.Contains(alt, StringComparison.Ordinal));
        return ex;
    }

    private static async Task<(Guid UserId, int[] Variants)> ArrangeAsync(LocalDbTestDatabase db, int variants)
    {
        await using var ctx = db.CreateContext();
        var user = await AuthTestData.AddUserAsync(ctx, ct: Ct);
        return (user.Id, await StockTestData.AddVariantsAsync(ctx, variants, ct: Ct));
    }

    /// <summary>A request with explicit S2 columns. Prepared data is added when <paramref name="preparedBy"/> is given (and PreparedAt unless <paramref name="preparedAt"/> is "NULL").</summary>
    private static string InsertRequest(
        int variant, string status = "CREATED", string quantity = "10", string reserved = "0", string shipped = "0", Guid? preparedBy = null, string? preparedAt = null, Guid? cancelUser = null)
    {
        var open = status is "COMPLETED" or "CANCELLED" ? 0 : 1;
        var at = preparedAt ?? (preparedBy is null ? "NULL" : "DATEADD(SECOND, 1, SYSDATETIMEOFFSET()) AT TIME ZONE 'UTC'"); // not Now: PreparedAt >= CreatedAt, two clock reads can differ
        var by = preparedBy is null ? "NULL" : $"'{preparedBy}'";
        var cancel = status == "CANCELLED" ? $"{Later}, {(cancelUser is null ? "NULL" : $"'{cancelUser}'")}, N'gerek kalmadi'" : "NULL, NULL, NULL";
        return "INSERT INTO dbo.ReplenishmentRequests (VariantId, Status, IsOpen, InitialQuantity, Quantity, TriggerType, TriggerReferenceId, ShelfQuantityAtTrigger, ShelfMinimumAtTrigger, CancelledAt, CancelledByUserId, CancelReason, CreatedAt, ReservedQuantity, ShippedQuantity, PreparedAt, PreparedByUserId) " +
               $"VALUES ({variant}, '{status}', {open}, {quantity}, {quantity}, 'SALE', 1, 2, 5, {cancel}, {Now}, {reserved}, {shipped}, {at}, {by})";
    }

    private static string InsertShipment(long request, int variant, Guid user, string quantity = "4", string status = "IN_TRANSIT") =>
        "INSERT INTO dbo.ReplenishmentShipments (ReplenishmentRequestId, VariantId, Quantity, Status, ShippedAt, ShippedByUserId) " +
        $"VALUES ({request}, {variant}, {quantity}, '{status}', {Now}, '{user}')";

    private static string InsertEvent(long request, string type, string oldQ = "NULL", string newQ = "NULL", string reason = "NULL", string shipment = "NULL") =>
        "INSERT INTO dbo.ReplenishmentEvents (ReplenishmentRequestId, EventType, OldQuantity, NewQuantity, ActorUserId, OccurredAt, Reason, ShipmentId) " +
        $"VALUES ({request}, '{type}', {oldQ}, {newQ}, NULL, {Now}, {reason}, {shipment})";

    private static string InsertMovement(
        Guid user, int variant, string type = "TRANSFER_DISPATCH", int from = 2, int to = 3, string refType = "REPLENISHMENT_SHIPMENT", string refId = "1", string line = "NULL", string reversal = "NULL") =>
        "INSERT INTO dbo.StockMovements (MovementType, VariantId, FromLocationId, ToLocationId, Quantity, ReversalOfMovementId, CreatedByUserId, OccurredAt, ReferenceId, ReferenceLineId, ReferenceType) " +
        $"VALUES ('{type}', {variant}, {from}, {to}, 4, {reversal}, '{user}', {Now}, {refId}, {line}, '{refType}')";

    [Fact]
    public async Task Request_state_checks_accept_every_legal_shape_and_reject_the_illegal_ones()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v) = await ArrangeAsync(db, 7);
        var bad = v[6]; // no open request: the unique index would otherwise fire before the CHECKs

        // Legal: CREATED 0/0; PREPARING reserved only; ON_HOLD after a partial ship; PARTIALLY_SHIPPED with leftover reservation; SHIPPED fully shipped.
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[0]), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[1], "PREPARING", reserved: "6", preparedBy: user), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[2], "ON_HOLD", shipped: "4", preparedBy: user), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[3], "PARTIALLY_SHIPPED", reserved: "3", shipped: "4", preparedBy: user), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[4], "SHIPPED", shipped: "10", preparedBy: user), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[5], "PREPARING", preparedBy: user), Ct); // reserved 0 right after a prepare is a state the app maps to ON_HOLD, the DB does not force it
        await Rejected(cs, InsertRequest(v[1], "PARTIALLY_SHIPPED", reserved: "1", shipped: "1", preparedBy: user), 2601, "UX_ReplenishmentRequests_Open_Variant"); // every S2 state is open
        // Closed states keep their prepared data (S3) but never a reservation.
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[0], "COMPLETED", shipped: "10"), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[0], "CANCELLED", cancelUser: user), Ct);

        const string quantities = "CK_ReplenishmentRequests_Status_Quantities";
        await Rejected(cs, InsertRequest(bad, "CREATED", reserved: "1"), 547, quantities);
        await Rejected(cs, InsertRequest(bad, "CREATED", shipped: "1"), 547, quantities);
        await Rejected(cs, InsertRequest(bad, "ON_HOLD", reserved: "1", preparedBy: user), 547, quantities);
        await Rejected(cs, InsertRequest(bad, "SHIPPED", shipped: "9", preparedBy: user), 547, quantities);
        await Rejected(cs, InsertRequest(bad, "SHIPPED", shipped: "10", reserved: "1", preparedBy: user), 547, "CK_ReplenishmentRequests_Reserved_Shipped_Range|" + quantities);
        await Rejected(cs, InsertRequest(bad, "PREPARING", reserved: "1", shipped: "1", preparedBy: user), 547, quantities);
        await Rejected(cs, InsertRequest(bad, "PARTIALLY_SHIPPED", reserved: "2", preparedBy: user), 547, quantities);
        await Rejected(cs, InsertRequest(bad, "COMPLETED", reserved: "1", shipped: "9"), 547, quantities);
        await Rejected(cs, InsertRequest(bad, "CANCELLED", reserved: "1", cancelUser: user), 547, quantities);

        const string range = "CK_ReplenishmentRequests_Reserved_Shipped_Range";
        await Rejected(cs, InsertRequest(bad, "PARTIALLY_SHIPPED", reserved: "7", shipped: "4", preparedBy: user), 547, range); // 11 > 10
        await Rejected(cs, InsertRequest(bad, "PREPARING", reserved: "-1", preparedBy: user), 547, range);
        await Rejected(cs, InsertRequest(bad, "PARTIALLY_SHIPPED", shipped: "-1", preparedBy: user), 547, range);
        await Rejected(cs, InsertRequest(bad, "PREPARING", reserved: "10.001", preparedBy: user), 547, range);

        const string prepared = "CK_ReplenishmentRequests_Prepared_Consistent";
        await Rejected(cs, InsertRequest(bad, "PREPARING", reserved: "1", preparedBy: user, preparedAt: "NULL"), 547, prepared); // by without at
        await Rejected(cs, InsertRequest(bad, "PREPARING", reserved: "1", preparedAt: Now), 547, prepared); // at without by
        await Rejected(cs, InsertRequest(bad, "PREPARING", reserved: "1"), 547, prepared); // prepared state without prepared data
        await Rejected(cs, InsertRequest(bad, "CREATED", preparedBy: user), 547, prepared);
        await Rejected(cs, InsertRequest(bad, "PREPARING", reserved: "1", preparedBy: user, preparedAt: $"DATEADD(DAY, -1, {Now})"), 547, prepared); // before creation
        await Rejected(cs, InsertRequest(bad, "PREPARING", reserved: "1", preparedBy: user, preparedAt: "SYSDATETIMEOFFSET() AT TIME ZONE 'Turkey Standard Time'"), 547, "CK_ReplenishmentRequests_PreparedAt_Utc");
        await Rejected(cs, InsertRequest(bad, "PREPARING", reserved: "1", preparedBy: Guid.NewGuid()), 547, "FK_ReplenishmentRequests_Users_PreparedByUserId");

        // Updates are checked the same way: a CREATED request cannot be flagged reserved without moving state.
        await Rejected(cs, $"UPDATE dbo.ReplenishmentRequests SET ReservedQuantity = 1 WHERE VariantId = {v[0]} AND Status = 'CREATED'", 547, quantities);
    }

    [Fact]
    public async Task S2_event_types_have_their_own_shapes_reason_and_shipment_rules()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v) = await ArrangeAsync(db, 1);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[0], "PARTIALLY_SHIPPED", reserved: "3", shipped: "4", preparedBy: user), Ct);
        var request = await StockDbChecks.ScalarAsync<long>(cs, "SELECT ReplenishmentRequestId FROM dbo.ReplenishmentRequests", Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertShipment(request, v[0], user), Ct);
        var shipment = await StockDbChecks.ScalarAsync<long>(cs, "SELECT ReplenishmentShipmentId FROM dbo.ReplenishmentShipments", Ct);

        await StockDbChecks.ExecuteAsync(cs, InsertEvent(request, "PREPARATION_STARTED"), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertEvent(request, "PREPARATION_STARTED", newQ: "0"), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertEvent(request, "RESERVATION_CHANGED", oldQ: "0", newQ: "6"), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertEvent(request, "RESERVATION_CHANGED", oldQ: "6", newQ: "0"), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertEvent(request, "PUT_ON_HOLD", oldQ: "6", newQ: "0", reason: "N'sevkiyat gecikti'"), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertEvent(request, "SHIPPED", newQ: "4", shipment: shipment.ToString(System.Globalization.CultureInfo.InvariantCulture)), Ct);

        await Rejected(cs, InsertEvent(request, "RESERVATION_CHANGED", oldQ: "5", newQ: "5"), 547, "CK_ReplenishmentEvents_Shape");
        await Rejected(cs, InsertEvent(request, "RESERVATION_CHANGED", newQ: "5"), 547, "CK_ReplenishmentEvents_Shape");
        await Rejected(cs, InsertEvent(request, "PUT_ON_HOLD"), 547, "CK_ReplenishmentEvents_Reason");
        await Rejected(cs, InsertEvent(request, "PUT_ON_HOLD", reason: "N''"), 547, "CK_ReplenishmentEvents_Reason");
        await Rejected(cs, InsertEvent(request, "PREPARATION_STARTED", reason: "N'x'"), 547, "CK_ReplenishmentEvents_Reason");
        await Rejected(cs, InsertEvent(request, "SHIPPED", newQ: "4"), 547, "CK_ReplenishmentEvents_ShipmentId");
        await Rejected(cs, InsertEvent(request, "SHIPPED", shipment: shipment.ToString(System.Globalization.CultureInfo.InvariantCulture)), 547, "CK_ReplenishmentEvents_Shape");
        await Rejected(cs, InsertEvent(request, "SHIPPED", newQ: "0", shipment: shipment.ToString(System.Globalization.CultureInfo.InvariantCulture)), 547, "CK_ReplenishmentEvents_Quantities_Range");
        await Rejected(cs, InsertEvent(request, "SHIPPED", newQ: "4", shipment: "9999"), 547, "FK_ReplenishmentEvents_ReplenishmentShipments_ShipmentId");
        await Rejected(cs, InsertEvent(request, "CREATED", newQ: "5", shipment: shipment.ToString(System.Globalization.CultureInfo.InvariantCulture)), 547, "CK_ReplenishmentEvents_ShipmentId");
        await Rejected(cs, InsertEvent(request, "CREATED", newQ: "0"), 547, "CK_ReplenishmentEvents_Quantities_Range"); // zero stays illegal for the S1 types
        await Rejected(cs, InsertEvent(request, "CANCELLED", reason: "N'x'"), 547, "CK_ReplenishmentEvents_Reason");
        await Rejected(cs, InsertEvent(request, "SHIPPED_BY_MAGIC"), 547, "CK_ReplenishmentEvents_EventType");
        await Rejected(cs, "UPDATE dbo.ReplenishmentEvents SET OccurredAt = SYSDATETIMEOFFSET() AT TIME ZONE 'UTC'", 50905, "append-only");
    }

    [Fact]
    public async Task Shipments_have_checks_foreign_keys_and_are_append_only_with_restricted_deletes()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v) = await ArrangeAsync(db, 1);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[0], "PARTIALLY_SHIPPED", reserved: "3", shipped: "4", preparedBy: user), Ct);
        var request = await StockDbChecks.ScalarAsync<long>(cs, "SELECT ReplenishmentRequestId FROM dbo.ReplenishmentRequests", Ct);

        await Rejected(cs, InsertShipment(request, v[0], user, quantity: "0"), 547, "CK_ReplenishmentShipments_Quantity_Range");
        await Rejected(cs, InsertShipment(request, v[0], user, quantity: "1000000000"), 547, "CK_ReplenishmentShipments_Quantity_Range");
        await Rejected(cs, InsertShipment(request, v[0], user, status: "LOST"), 547, "CK_ReplenishmentShipments_Status|CK_ReplenishmentShipments_Receipt_Shape");
        await Rejected(cs, InsertShipment(request + 1, v[0], user), 547, "FK_ReplenishmentShipments_ReplenishmentRequests_ReplenishmentRequestId");
        await Rejected(cs, InsertShipment(request, 999999, user), 547, "FK_ReplenishmentShipments_ProductVariants_VariantId");
        await Rejected(cs, InsertShipment(request, v[0], Guid.NewGuid()), 547, "FK_ReplenishmentShipments_Users_ShippedByUserId");
        await Rejected(cs, InsertShipment(request, v[0], user).Replace(Now, "SYSDATETIMEOFFSET() AT TIME ZONE 'Turkey Standard Time'", StringComparison.Ordinal), 547, "CK_ReplenishmentShipments_ShippedAt_Utc");

        await StockDbChecks.ExecuteAsync(cs, InsertShipment(request, v[0], user), Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertShipment(request, v[0], user, quantity: "2.5"), Ct); // several shipments per request
        await Rejected(cs, "UPDATE dbo.ReplenishmentShipments SET Quantity = 1", 50906, "immutable");
        await Rejected(cs, "DELETE FROM dbo.ReplenishmentShipments", 50906, "never deleted");
        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ReplenishmentShipments", Ct));
        await Rejected(cs, "DELETE FROM dbo.ReplenishmentRequests", 547, "FK_ReplenishmentShipments_ReplenishmentRequests_ReplenishmentRequestId|FK_ReplenishmentEvents");
    }

    [Fact]
    public async Task Requests_events_and_shipments_round_trip_through_the_mapping_and_shipments_cannot_be_modified_through_EF()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var (user, v) = await ArrangeAsync(db, 1);
        var request = new ReplenishmentRequest
        {
            VariantId = v[0], Status = ReplenishmentStatus.Created, IsOpen = true, InitialQuantity = Quantity.From(10m), Quantity = Quantity.From(10m),
            TriggerType = ReplenishmentTriggerType.Sale, TriggerReferenceId = 3, ShelfQuantityAtTrigger = Quantity.From(1m), ShelfMinimumAtTrigger = Quantity.From(4m), CreatedAt = DateTimeOffset.UtcNow,
        };
        await using (var ctx = db.CreateContext())
        {
            ctx.ReplenishmentRequests.Add(request);
            await ctx.SaveChangesAsync(Ct);
            // New rows start at 0/0 and no prepared data (the shadow properties' CLR default).
            Assert.Equal(0m, await StockDbChecks.ScalarAsync<decimal>(db.ConnectionString, "SELECT ReservedQuantity + ShippedQuantity FROM dbo.ReplenishmentRequests", Ct));
        }

        long shipmentId;
        await using (var ctx = db.CreateContext())
        {
            var loaded = await ctx.ReplenishmentRequests.SingleAsync(Ct);
            loaded.Status = ReplenishmentStatus.Preparing;
            ctx.Entry(loaded).Property("ReservedQuantity").CurrentValue = Quantity.From(7m);
            ctx.Entry(loaded).Property("PreparedAt").CurrentValue = (DateTimeOffset?)DateTimeOffset.UtcNow;
            ctx.Entry(loaded).Property("PreparedByUserId").CurrentValue = (Guid?)user;
            var shipment = new ReplenishmentShipment { ReplenishmentRequestId = loaded.Id, VariantId = v[0], Quantity = Quantity.From(4m), ShippedAt = DateTimeOffset.UtcNow, ShippedByUserId = user };
            ctx.ReplenishmentShipments.Add(shipment);
            await ctx.SaveChangesAsync(Ct);
            shipmentId = shipment.Id;
            Assert.True(shipmentId >= 1 && shipment.RowVersion.Length == 8);

            var shipped = new ReplenishmentEvent { ReplenishmentRequestId = loaded.Id, Type = ReplenishmentEventType.Created, NewQuantity = Quantity.From(10m), OccurredAt = DateTimeOffset.UtcNow };
            ctx.ReplenishmentEvents.Add(shipped);
            await ctx.SaveChangesAsync(Ct);
        }

        await using (var ctx = db.CreateContext())
        {
            var loaded = await ctx.ReplenishmentRequests.AsNoTracking().SingleAsync(Ct);
            Assert.Equal(ReplenishmentStatus.Preparing, loaded.Status);
            Assert.Equal(7m, await StockDbChecks.ScalarAsync<decimal>(db.ConnectionString, "SELECT ReservedQuantity FROM dbo.ReplenishmentRequests", Ct));
            Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(db.ConnectionString, "SELECT COUNT(*) FROM dbo.ReplenishmentRequests WHERE PreparedByUserId IS NOT NULL AND PreparedAt IS NOT NULL", Ct));
            var s = await ctx.ReplenishmentShipments.AsNoTracking().SingleAsync(Ct);
            Assert.Equal((4m, ReplenishmentShipment.StatusInTransit), (s.Quantity.Value, s.Status));
        }

        await using (var ctx = db.CreateContext())
        {
            (await ctx.ReplenishmentShipments.SingleAsync(Ct)).Quantity = Quantity.From(1m);
            await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
        }

        await using (var ctx = db.CreateContext())
        {
            ctx.ReplenishmentShipments.Remove(await ctx.ReplenishmentShipments.SingleAsync(Ct));
            await Assert.ThrowsAsync<StockWritePathViolationException>(() => ctx.SaveChangesAsync(Ct));
        }
    }

    [Fact]
    public async Task Transfer_dispatch_movements_have_a_shape_and_exactly_one_per_shipment()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v) = await ArrangeAsync(db, 2);

        await StockDbChecks.ExecuteAsync(cs, InsertMovement(user, v[0], refId: "1"), Ct);
        await Rejected(cs, InsertMovement(user, v[0], refId: "1"), 2601, "UX_StockMovements_ReplenishmentShipment"); // same shipment twice
        await Rejected(cs, InsertMovement(user, v[1], refId: "1"), 2601, "UX_StockMovements_ReplenishmentShipment"); // the index is per shipment, not per variant
        await StockDbChecks.ExecuteAsync(cs, InsertMovement(user, v[0], refId: "2", line: "1"), Ct); // another shipment is fine (a line id is allowed)

        const string shape = "CK_StockMovements_TransferDispatch_Shape";
        await Rejected(cs, InsertMovement(user, v[0], from: 3, to: 2, refId: "3"), 547, shape); // wrong direction
        await Rejected(cs, InsertMovement(user, v[0], from: 1, to: 3, refId: "3"), 547, shape); // not from the warehouse
        await Rejected(cs, InsertMovement(user, v[0], from: 2, to: 1, refId: "3"), 547, shape); // not to transit
        await Rejected(cs, InsertMovement(user, v[0], refType: "SALE", refId: "3", line: "1"), 547, shape);
        await Rejected(cs, InsertMovement(user, v[0], type: "OPENING", from: 4, to: 2, refType: "REPLENISHMENT_SHIPMENT", refId: "3", line: "1"), 547, shape); // the reference belongs to dispatches only
        await Rejected(cs, InsertMovement(user, v[0], refId: "3", reversal: "(SELECT MIN(MovementId) FROM dbo.StockMovements)"), 547, shape);
        await Rejected(cs, InsertMovement(user, v[0], type: "TRANSFER_TELEPORT", from: 3, to: 1, refId: "3"), 547, "CK_StockMovements_MovementType|CK_StockMovements_TransferDispatch_Shape");
        await Rejected(cs, InsertMovement(user, v[0], refId: "0"), 547, "CK_StockMovements_ReferenceId_Positive");

        // Other movement types are unaffected by the unique index (a sale may share a ReferenceId with a shipment).
        await StockDbChecks.ExecuteAsync(cs, "INSERT INTO dbo.StockMovements (MovementType, VariantId, FromLocationId, ToLocationId, Quantity, ReversalOfMovementId, CreatedByUserId, OccurredAt, ReferenceId, ReferenceLineId, ReferenceType) " +
            $"VALUES ('OPENING', {v[1]}, 4, 2, 5, NULL, '{user}', {Now}, 1, 1, 'OPENING_BALANCE')", Ct);
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs,
            "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UX_StockMovements_ReplenishmentShipment' AND is_unique = 1 AND filter_definition = N'([ReferenceType]=''REPLENISHMENT_SHIPMENT'')'", Ct));
    }

    [Fact]
    public async Task The_reservation_integrity_query_finds_every_variant_where_open_reservations_differ_from_the_warehouse_balance()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v) = await ArrangeAsync(db, 3);
        await using var ctx = db.CreateContext();

        Assert.Empty(await StockIntegrityChecks.FindReservationMismatchesAsync(ctx, Ct));

        // Request reserves 6, the balance does not know: mismatch.
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[0], "PREPARING", reserved: "6", preparedBy: user), Ct);
        var mismatch = Assert.Single(await StockIntegrityChecks.FindReservationMismatchesAsync(ctx, Ct));
        Assert.Equal(new ReservationMismatch(v[0], 6m, 0m), mismatch);
        Assert.Contains(StartupIntegrityCheck.ReplenishmentReservationMismatch, (await StartupIntegrityCheck.RunAsync(ctx, Ct)).Select(f => f.Code));

        // Balance catches up: consistent.
        await StockDbChecks.ExecuteAsync(cs, $"UPDATE dbo.StockBalances SET OnHand = 10, Reserved = 6 WHERE VariantId = {v[0]} AND LocationId = 2", Ct);
        Assert.Empty(await StockIntegrityChecks.FindReservationMismatchesAsync(ctx, Ct));
        Assert.DoesNotContain(StartupIntegrityCheck.ReplenishmentReservationMismatch, (await StartupIntegrityCheck.RunAsync(ctx, Ct)).Select(f => f.Code));

        // A reservation without any request (leak) and a closed request do not hide each other.
        await StockDbChecks.ExecuteAsync(cs, $"UPDATE dbo.StockBalances SET OnHand = 5, Reserved = 2 WHERE VariantId = {v[1]} AND LocationId = 2", Ct);
        await StockDbChecks.ExecuteAsync(cs, InsertRequest(v[2], "CANCELLED", cancelUser: user), Ct);
        Assert.Equal(new ReservationMismatch(v[1], 0m, 2m), Assert.Single(await StockIntegrityChecks.FindReservationMismatchesAsync(ctx, Ct)));

        // Two open requests are impossible per variant, so the sum is one row; other locations' reserved never counts (SHELF_AREA cannot reserve at all).
        await StockDbChecks.ExecuteAsync(cs, $"UPDATE dbo.StockBalances SET Reserved = 0 WHERE VariantId = {v[1]} AND LocationId = 2", Ct);
        Assert.Empty(await StockIntegrityChecks.FindReservationMismatchesAsync(ctx, Ct));
    }

    [Fact]
    public async Task Existing_S1_data_migrates_with_zero_reservations_and_down_keeps_it_while_refusing_when_S2_data_exists()
    {
        await using var db = await LocalDbTestDatabase.CreateAsync(ct: Ct);
        var cs = db.ConnectionString;
        var (user, v) = await ArrangeAsync(db, 2);

        // Back to the S1 schema, then S1-shaped data (request #1 CREATED with its events, request #2 CANCELLED), like YapiMarket_Dev.
        await using (var ctx = db.CreateContext())
        {
            await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct);
        }

        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE name = N'ReplenishmentShipments'", Ct));
        const string s1Columns = "(VariantId, Status, IsOpen, InitialQuantity, Quantity, TriggerType, TriggerReferenceId, ShelfQuantityAtTrigger, ShelfMinimumAtTrigger, CancelledAt, CancelledByUserId, CancelReason, CreatedAt)";
        await StockDbChecks.ExecuteAsync(cs, $"INSERT INTO dbo.ReplenishmentRequests {s1Columns} VALUES ({v[0]}, 'CREATED', 1, 10, 10, 'SALE', 1, 2, 5, NULL, NULL, NULL, {Now})", Ct);
        await StockDbChecks.ExecuteAsync(cs, $"INSERT INTO dbo.ReplenishmentRequests {s1Columns} VALUES ({v[1]}, 'CANCELLED', 0, 8, 8, 'SALE', 2, 1, 5, {Later}, '{user}', N'gerek kalmadi', {Now})", Ct);
        await StockDbChecks.ExecuteAsync(cs, "INSERT INTO dbo.ReplenishmentEvents (ReplenishmentRequestId, EventType, OldQuantity, NewQuantity, ActorUserId, OccurredAt) " +
            $"SELECT ReplenishmentRequestId, 'CREATED', NULL, Quantity, NULL, {Now} FROM dbo.ReplenishmentRequests", Ct);

        await using (var ctx = db.CreateContext())
        {
            await ctx.Database.MigrateAsync(Ct);
        }

        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ReplenishmentRequests WHERE ReservedQuantity = 0 AND ShippedQuantity = 0 AND PreparedAt IS NULL AND PreparedByUserId IS NULL", Ct));
        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ReplenishmentEvents WHERE Reason IS NULL AND ShipmentId IS NULL", Ct));
        Assert.Equal(["CANCELLED", "CREATED"], (await StockDbChecks.ScalarAsync<string>(cs, "SELECT STRING_AGG(Status, ',') WITHIN GROUP (ORDER BY Status) FROM dbo.ReplenishmentRequests", Ct)).Split(','));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.triggers WHERE name = N'TR_ReplenishmentShipments_AppendOnly' AND is_disabled = 0", Ct));
        await using (var ctx = db.CreateContext())
        {
            Assert.Empty(await ctx.Database.GetPendingMigrationsAsync(Ct));
        }

        // S1 data only: Down works and keeps the S1 rows, Up again restores the S2 objects.
        await using (var ctx = db.CreateContext())
        {
            await ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct);
        }

        Assert.Equal(2, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM dbo.ReplenishmentRequests", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID(N'dbo.ReplenishmentRequests') AND name IN (N'ReservedQuantity', N'ShippedQuantity', N'PreparedAt', N'PreparedByUserId')", Ct));
        Assert.Equal(0, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.indexes WHERE name = N'UX_StockMovements_TransferDispatch' OR name = N'UX_StockMovements_ReplenishmentShipment'", Ct));
        await using (var ctx = db.CreateContext())
        {
            await ctx.Database.MigrateAsync(Ct);
        }

        // S2 data present: Down is refused and changes nothing.
        await StockDbChecks.ExecuteAsync(cs, $"UPDATE dbo.ReplenishmentRequests SET Status = 'PREPARING', ReservedQuantity = 5, PreparedAt = {Now}, PreparedByUserId = '{user}' WHERE Status = 'CREATED'", Ct);
        await using (var ctx = db.CreateContext())
        {
            var ex = await Assert.ThrowsAsync<SqlException>(() => ctx.GetService<IMigrator>().MigrateAsync(PreviousMigrationId, Ct));
            Assert.Equal(50907, ex.Number);
        }

        Assert.Equal(5m, await StockDbChecks.ScalarAsync<decimal>(cs, "SELECT ReservedQuantity FROM dbo.ReplenishmentRequests WHERE Status = 'PREPARING'", Ct));
        Assert.Equal(1, await StockDbChecks.ScalarAsync<int>(cs, "SELECT COUNT(*) FROM sys.tables WHERE name = N'ReplenishmentShipments'", Ct));
    }
}
