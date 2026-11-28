using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.UnitTests.Stock;

/// <summary>ADR-049 amendment 2, slice S2: the domain rules of prepare, hold and ship, the dispatch movement, and the lock flow of the handlers (fakes, no database).</summary>
public partial class ReplenishmentTests
{
    private static ReplenishmentRequest Open(ReplenishmentStatus status, decimal reserved = 0m, decimal shipped = 0m, decimal quantity = 10m) =>
        new()
        {
            Id = 7, VariantId = 1, Status = status, IsOpen = ReplenishmentStatuses.IsOpen(status), Quantity = Q(quantity), InitialQuantity = Q(quantity),
            ReservedQuantity = Q(reserved), ShippedQuantity = Q(shipped), CreatedAt = Now.AddHours(-1), RowVersion = [1],
            PreparedAt = status == ReplenishmentStatus.Created ? null : Now.AddMinutes(-30), PreparedByUserId = status == ReplenishmentStatus.Created ? null : User,
        };

    private static void AssertInvariants(ReplenishmentRequest r)
    {
        Assert.True(r.ReservedQuantity.Value >= 0 && r.ShippedQuantity.Value >= 0);
        Assert.True(r.ReservedQuantity.Value + r.ShippedQuantity.Value + r.CancelledQuantity.Value <= r.Quantity.Value);
        Assert.Equal(r.Quantity.Value - r.ShippedQuantity.Value - r.CancelledQuantity.Value, r.Remaining.Value);
    }

    // ---------- domain: prepare ----------

    [Theory]
    [InlineData("4.000", "4.000", ReplenishmentStatus.Preparing)] // less than needed: reserve what is there
    [InlineData("10.000", "10.000", ReplenishmentStatus.Preparing)]
    [InlineData("25.000", "10.000", ReplenishmentStatus.Preparing)] // more than needed: never over-reserve
    public void Prepare_from_CREATED_reserves_the_minimum_of_remaining_and_available(string available, string reserved, ReplenishmentStatus expected)
    {
        var request = Open(ReplenishmentStatus.Created);

        var result = request.Prepare(Quantity.TryParse(available, out var a) ? a : default, User, Now);

        Assert.True(result.IsSuccess);
        Assert.Equal(Quantity.TryParse(reserved, out var r) ? r : default, result.Value.Reserve);
        Assert.Equal((expected, result.Value.Reserve, User, Now), (request.Status, request.ReservedQuantity, request.PreparedByUserId, request.PreparedAt));
        var started = Assert.Single(result.Value.Events);
        Assert.Equal((ReplenishmentEventType.PreparationStarted, null, request.ReservedQuantity), (started.Type, started.OldQuantity, started.NewQuantity));
        AssertInvariants(request);
    }

    [Fact]
    public void Prepare_with_nothing_available_moves_CREATED_to_ON_HOLD_with_two_events_and_reserves_nothing()
    {
        var request = Open(ReplenishmentStatus.Created);

        var result = request.Prepare(Quantity.Zero, User, Now);

        Assert.True(result.IsSuccess);
        Assert.Equal((ReplenishmentStatus.OnHold, Quantity.Zero, true), (request.Status, result.Value.Reserve, request.IsOpen));
        Assert.Equal([ReplenishmentEventType.PreparationStarted, ReplenishmentEventType.PutOnHold], result.Value.Events.Select(e => e.Type));
        Assert.False(string.IsNullOrWhiteSpace(result.Value.Events[1].Reason));
        Assert.Equal(Now, request.PreparedAt);
        AssertInvariants(request);
    }

    [Fact]
    public void Prepare_on_ON_HOLD_with_nothing_available_is_INSUFFICIENT_STOCK_and_changes_nothing_then_tops_up_when_stock_arrives()
    {
        var request = Open(ReplenishmentStatus.OnHold);

        var refused = request.Prepare(Quantity.Zero, User, Now);

        Assert.Equal(StockErrorCodes.InsufficientStock, refused.Error.Code);
        Assert.Equal((ReplenishmentStatus.OnHold, Quantity.Zero), (request.Status, request.ReservedQuantity));

        var topped = request.Prepare(Q(3m), User, Now);

        Assert.Equal((ReplenishmentStatus.Preparing, Q(3m), Q(3m)), (request.Status, topped.Value.Reserve, request.ReservedQuantity));
        var change = Assert.Single(topped.Value.Events);
        Assert.Equal((ReplenishmentEventType.ReservationChanged, Q(0m), Q(3m)), (change.Type, change.OldQuantity, change.NewQuantity));
    }

    [Fact]
    public void Prepare_tops_up_a_partial_reservation_and_keeps_PARTIALLY_SHIPPED_after_a_shipment()
    {
        var preparing = Open(ReplenishmentStatus.Preparing, reserved: 4m);
        var partly = Open(ReplenishmentStatus.PartiallyShipped, reserved: 0m, shipped: 4m);

        var a = preparing.Prepare(Q(100m), User, Now);
        var b = partly.Prepare(Q(100m), User, Now);

        Assert.Equal((Q(6m), Q(10m), ReplenishmentStatus.Preparing), (a.Value.Reserve, preparing.ReservedQuantity, preparing.Status));
        Assert.Equal((Q(6m), Q(6m), ReplenishmentStatus.PartiallyShipped), (b.Value.Reserve, partly.ReservedQuantity, partly.Status)); // 10 - 4 shipped
        AssertInvariants(preparing);
        AssertInvariants(partly);
    }

    [Fact]
    public void Prepare_with_everything_already_reserved_is_a_no_op_without_events()
    {
        var request = Open(ReplenishmentStatus.Preparing, reserved: 10m);

        var result = request.Prepare(Q(50m), User, Now);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value.Reserve.IsZero);
        Assert.Empty(result.Value.Events);
        Assert.Equal(Q(10m), request.ReservedQuantity);
    }

    [Theory]
    [InlineData(ReplenishmentStatus.Shipped)]
    [InlineData(ReplenishmentStatus.Completed)]
    [InlineData(ReplenishmentStatus.Cancelled)]
    public void Prepare_is_refused_for_a_request_that_is_shipped_or_closed(ReplenishmentStatus status)
    {
        var request = Open(status);

        Assert.Equal(StockErrorCodes.InvalidStateTransition, request.Prepare(Q(5m), User, Now).Error.Code);
        Assert.Equal(status, request.Status);
    }

    // ---------- domain: hold ----------

    [Fact]
    public void Hold_releases_the_whole_reservation_sets_ON_HOLD_and_writes_the_release_then_the_hold_event()
    {
        var request = Open(ReplenishmentStatus.PartiallyShipped, reserved: 4m, shipped: 3m);

        var result = request.Hold(User, "  warehouse inventory  ", Now);

        Assert.True(result.IsSuccess);
        Assert.Equal((ReplenishmentStatus.OnHold, Quantity.Zero, Q(4m), Q(3m)), (request.Status, request.ReservedQuantity, result.Value.Release, request.ShippedQuantity));
        Assert.Equal([ReplenishmentEventType.ReservationChanged, ReplenishmentEventType.PutOnHold], result.Value.Events.Select(e => e.Type));
        Assert.Equal((Q(4m), Q(0m)), (result.Value.Events[0].OldQuantity, result.Value.Events[0].NewQuantity));
        Assert.Equal("warehouse inventory", result.Value.Events[1].Reason);
        AssertInvariants(request);
    }

    [Theory]
    [InlineData(ReplenishmentStatus.Created)]
    [InlineData(ReplenishmentStatus.OnHold)]
    [InlineData(ReplenishmentStatus.Shipped)]
    [InlineData(ReplenishmentStatus.Cancelled)]
    public void Hold_is_refused_unless_the_request_is_PREPARING_or_PARTIALLY_SHIPPED(ReplenishmentStatus status)
    {
        var request = Open(status);

        Assert.Equal(StockErrorCodes.InvalidStateTransition, request.Hold(User, "x", Now).Error.Code);
        Assert.Equal(status, request.Status);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void Hold_needs_a_reason(string? reason)
    {
        var request = Open(ReplenishmentStatus.Preparing, reserved: 5m);

        Assert.Equal("reason", request.Hold(User, reason, Now).Error.Issues!.Single().Path);
        Assert.Equal(Q(5m), request.ReservedQuantity);
    }

    // ---------- domain: ship ----------

    [Fact]
    public void Ship_a_part_keeps_the_leftover_reservation_and_the_whole_remaining_gives_SHIPPED()
    {
        var request = Open(ReplenishmentStatus.Preparing, reserved: 10m);

        var first = request.Ship(Q(4m), true, User, Now);
        Assert.Equal((ReplenishmentStatus.PartiallyShipped, Q(6m), Q(4m), Q(6m)), (request.Status, request.ReservedQuantity, request.ShippedQuantity, request.Remaining));
        Assert.Equal((ReplenishmentEventType.Shipped, null, Q(4m)), (first.Value.Type, first.Value.OldQuantity, first.Value.NewQuantity));
        AssertInvariants(request);

        var second = request.Ship(Q(6m), true, User, Now);
        Assert.True(second.IsSuccess);
        Assert.Equal((ReplenishmentStatus.Shipped, Quantity.Zero, Q(10m), true), (request.Status, request.ReservedQuantity, request.ShippedQuantity, request.IsOpen)); // open until S3
        AssertInvariants(request);
    }

    [Fact]
    public void Ship_above_the_reserved_quantity_is_QUANTITY_EXCEEDS_RESERVED_and_changes_nothing()
    {
        var request = Open(ReplenishmentStatus.Preparing, reserved: 4m);

        var result = request.Ship(Q(4.001m), true, User, Now);

        Assert.Equal(StockErrorCodes.QuantityExceedsReserved, result.Error.Code);
        Assert.Equal((ReplenishmentStatus.Preparing, Q(4m), Quantity.Zero), (request.Status, request.ReservedQuantity, request.ShippedQuantity));
    }

    [Theory]
    [InlineData(ReplenishmentStatus.Created)]
    [InlineData(ReplenishmentStatus.OnHold)]
    [InlineData(ReplenishmentStatus.Shipped)]
    [InlineData(ReplenishmentStatus.Completed)]
    [InlineData(ReplenishmentStatus.Cancelled)]
    public void Ship_is_refused_outside_PREPARING_and_PARTIALLY_SHIPPED(ReplenishmentStatus status)
    {
        var request = Open(status);

        Assert.Equal(StockErrorCodes.InvalidStateTransition, request.Ship(Q(1m), true, User, Now).Error.Code);
    }

    [Fact]
    public void Ship_checks_state_then_bounds_then_the_fraction_rule_then_the_reservation()
    {
        var request = Open(ReplenishmentStatus.Preparing, reserved: 4m);

        Assert.Equal(StockErrorCodes.ValidationFailed, request.Ship(Quantity.Zero, true, User, Now).Error.Code);
        Assert.Equal(StockErrorCodes.ValidationFailed, request.Ship(Quantity.TryParse("1000000000.000", out var big) ? big : default, true, User, Now).Error.Code);
        Assert.Equal(StockErrorCodes.FractionNotAllowed, request.Ship(Q(9.5m), false, User, Now).Error.Code); // fraction before the reserved check
        Assert.Equal(StockErrorCodes.QuantityExceedsReserved, request.Ship(Q(9m), false, User, Now).Error.Code);
        Assert.Equal(Q(4m), request.ReservedQuantity);
    }

    [Fact]
    public void Prepare_hold_prepare_ship_sequence_never_breaks_the_quantity_invariants()
    {
        var request = Open(ReplenishmentStatus.Created);
        Assert.True(request.Prepare(Q(6m), User, Now).IsSuccess);
        AssertInvariants(request);
        Assert.True(request.Ship(Q(2m), true, User, Now).IsSuccess);
        AssertInvariants(request);
        Assert.True(request.Hold(User, "recount", Now).IsSuccess);
        AssertInvariants(request);
        Assert.Equal(ReplenishmentStatus.OnHold, request.Status);
        Assert.True(request.Prepare(Q(100m), User, Now).IsSuccess);
        AssertInvariants(request);
        Assert.Equal((ReplenishmentStatus.PartiallyShipped, Q(8m), Q(2m)), (request.Status, request.ReservedQuantity, request.ShippedQuantity));
        Assert.True(request.Ship(Q(8m), true, User, Now).IsSuccess);
        Assert.Equal(ReplenishmentStatus.Shipped, request.Status);
        AssertInvariants(request);
    }

    // ---------- dispatch movement ----------

    [Fact]
    public void The_dispatch_movement_goes_from_WAREHOUSE_to_TRANSIT_and_its_warehouse_leg_consumes_the_reservation()
    {
        var movement = StockMovement.CreateTransferDispatch(5, Q(3m), 900, User, Now);

        Assert.True(movement.IsSuccess);
        Assert.Equal((MovementType.TransferDispatch, StockLocationCode.Warehouse, StockLocationCode.Transit), (movement.Value.Type, movement.Value.From, movement.Value.To));
        Assert.Equal((MovementReferenceType.ReplenishmentShipment, 900L, (long?)null), (movement.Value.Reference.Type, movement.Value.Reference.Id, movement.Value.Reference.LineId));
        var legs = movement.Value.BalanceLegs();
        Assert.Equal(2, legs.Count);
        Assert.True(legs[0].ConsumesReservation);
        Assert.Equal((StockLocationCode.Warehouse, LegDirection.Outgoing), (legs[0].Location, legs[0].Direction));
        Assert.False(legs[1].ConsumesReservation);
        Assert.Equal((StockLocationCode.Transit, LegDirection.Incoming), (legs[1].Location, legs[1].Direction));
        Assert.Equal("TRANSFER_DISPATCH", MovementTypes.ToWire(MovementType.TransferDispatch));
        Assert.True(MovementTypes.TryParse("TRANSFER_DISPATCH", out _));
    }

    [Fact]
    public void A_REPLENISHMENT_SHIPMENT_reference_belongs_to_the_dispatch_only_and_other_locations_are_refused()
    {
        var reference = new MovementReference(MovementReferenceType.ReplenishmentShipment, 1, null);

        Assert.False(StockMovement.Create(MovementType.Sale, 1, StockLocationCode.ShelfArea, StockLocationCode.Customer, Q(1m), reference, User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.TransferDispatch, 1, StockLocationCode.ShelfArea, StockLocationCode.Transit, Q(1m), reference, User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.TransferDispatch, 1, StockLocationCode.Warehouse, StockLocationCode.ShelfArea, Q(1m), reference, User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.TransferDispatch, 1, StockLocationCode.Warehouse, StockLocationCode.Transit, Q(1m),
            new MovementReference(MovementReferenceType.Sale, 1, null), User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.TransferDispatch, 1, StockLocationCode.Warehouse, StockLocationCode.Transit, Q(1m),
            new MovementReference(MovementReferenceType.ReplenishmentShipment, 1, 2), User, Now).IsSuccess); // no line id
    }

    // ---------- request hashes ----------

    [Fact]
    public void Request_hashes_differ_by_operation_request_reason_and_quantity_and_ignore_the_quantity_spelling()
    {
        Assert.NotEqual(RequestHash.ForReplenishmentPrepare(7), RequestHash.ForReplenishmentPrepare(8));
        Assert.NotEqual(RequestHash.ForReplenishmentHold(7, "a"), RequestHash.ForReplenishmentHold(7, "b"));
        Assert.NotEqual(RequestHash.ForReplenishmentHold(7, "a"), RequestHash.ForReplenishmentPrepare(7));
        Assert.NotEqual(RequestHash.ForReplenishmentShip(7, Q(1m)), RequestHash.ForReplenishmentShip(7, Q(1.001m)));
        Assert.Equal(RequestHash.ForReplenishmentShip(7, Q(1m)), RequestHash.ForReplenishmentShip(7, Quantity.TryParse("1.000", out var one) ? one : default));
    }

    // ---------- handlers: lock flow ----------

    private sealed class LedgerFake(World world) : IStockLedger
    {
        public Task<LedgerPostResult> PostAsync(IReadOnlyList<StockMovement> movements, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Ledger:" + string.Join("+", movements.Select(m => m.Type)));
            return Task.FromResult<LedgerPostResult>(world.ReserveOk
                ? new LedgerPostResult.Posted(movements.Select((_, i) => (long)(9000 + i)).ToList())
                : new LedgerPostResult.InsufficientStock(1, StockLocationCode.Warehouse, Q(1m)));
        }

        public Task<bool> ReserveAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Reserve:" + quantity);
            return Task.FromResult(world.ReserveOk);
        }

        public Task<bool> ReleaseAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Release:" + quantity);
            return Task.FromResult(world.ReserveOk);
        }
    }

    private sealed class Idempotency(World world) : IIdempotencyStore
    {
        public Task<IdempotencyBeginResult> BeginAsync(IdempotencyScope scope, string requestHash, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Begin");
            return Task.FromResult(world.Begin);
        }

        public Task CompleteAsync(IdempotencyScope scope, string requestHash, StoredResponse response, DateTimeOffset createdAt, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Complete");
            world.Completed = response;
            return Task.CompletedTask;
        }
    }

    private sealed class Factory : IStoredResponseFactory
    {
        public StoredResponse ForPostedOpeningBalance(OpeningBalanceDetail document) => throw new NotSupportedException();

        public StoredResponse ForSale(SaleDetail sale, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForStockCount(StockCountDetail count, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForReplenishment(ReplenishmentRequestDetail request, int statusCode) =>
            new(statusCode, "application/json", $"{{\"status\":\"{ReplenishmentStatuses.ToWire(request.Status)}\"}}", request.ETag.ToHeaderValue());

        public StoredResponse ForReplenishmentShipment(ReplenishmentShipmentDetail shipment, int statusCode) =>
            new(statusCode, "application/json", $"{{\"status\":\"{shipment.Status}\"}}", shipment.ETag.ToHeaderValue());

        public StoredResponse ForPurchaseOrder(PurchaseOrderDetail order, int statusCode) =>
            new(statusCode, "application/json", $"{{\"status\":\"{PurchaseOrderStatuses.ToWire(order.Status)}\"}}", order.ETag.ToHeaderValue());
    }

    private static PrepareReplenishmentCommand Prepare(EntityTag? ifMatch) => new(User, 7, ifMatch, "key-1");

    [Fact]
    public async Task Prepare_flow_is_applock_variant_W_request_row_available_reserve_save_read_complete_commit()
    {
        var world = new World { Available = Q(4m) };

        var result = await Handlers(world).PrepareAsync(Prepare(world.Tag), Ct);

        var stored = Assert.IsType<ReplenishmentResult.Stored>(result);
        Assert.False(stored.Replayed);
        Assert.Equal(200, stored.Response.StatusCode);
        Assert.Equal(["Begin", "GetVariantId", "LockWarehouse", "LockRequest", "Available", "Reserve:4.000", "Save:PreparationStarted", "Read", "Complete", "Commit"], world.Calls);
        Assert.Equal(Q(4m), world.Request!.ReservedQuantity);
        Assert.Equal(world.Completed, stored.Response);
    }

    [Fact]
    public async Task Prepare_with_nothing_available_on_CREATED_holds_without_a_ledger_call_and_on_ON_HOLD_is_409_and_rolls_back()
    {
        var created = new World { Available = Quantity.Zero };
        Assert.IsType<ReplenishmentResult.Stored>(await Handlers(created).PrepareAsync(Prepare(created.Tag), Ct));
        Assert.Equal(ReplenishmentStatus.OnHold, created.Request!.Status);
        Assert.DoesNotContain(created.Calls, c => c.StartsWith("Reserve", StringComparison.Ordinal));
        Assert.Contains("Save:PreparationStarted+PutOnHold", created.Calls);

        var held = new World { Request = Open(ReplenishmentStatus.OnHold), Available = Quantity.Zero };
        Assert.IsType<ReplenishmentResult.InsufficientStock>(await Handlers(held).PrepareAsync(Prepare(held.Tag), Ct));
        Assert.False(held.Committed);
        Assert.DoesNotContain(held.Calls, c => c.StartsWith("Save", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_replayed_key_writes_nothing_and_a_reused_key_is_a_conflict()
    {
        var world = new World { Begin = new IdempotencyBeginResult.Replay(new StoredResponse(200, "application/json", "{}", "\"x\"")) };
        var replay = Assert.IsType<ReplenishmentResult.Stored>(await Handlers(world).PrepareAsync(Prepare(world.Tag), Ct));
        Assert.True(replay.Replayed);
        Assert.Equal(["Begin", "Rollback"], world.Calls);

        world.Calls.Clear();
        world.Begin = new IdempotencyBeginResult.KeyReused();
        Assert.IsType<ReplenishmentResult.KeyReused>(await Handlers(world).PrepareAsync(Prepare(world.Tag), Ct));
        world.Begin = new IdempotencyBeginResult.Busy();
        Assert.IsType<ReplenishmentResult.Busy>(await Handlers(world).PrepareAsync(Prepare(world.Tag), Ct));
    }

    [Fact]
    public async Task Without_If_Match_the_answer_is_404_or_428_before_the_idempotency_claim_and_a_stale_tag_stops_before_the_ledger()
    {
        var world = new World();
        Assert.IsType<ReplenishmentResult.PreconditionRequired>(await Handlers(world).PrepareAsync(Prepare(null), Ct));
        Assert.Equal(["Exists", "Rollback"], world.Calls);

        world.Calls.Clear();
        world.Available = Q(5m);
        Assert.IsType<ReplenishmentResult.Stale>(await Handlers(world).PrepareAsync(Prepare(EntityTag.FromRowVersion([9])), Ct));
        Assert.Equal(["Begin", "GetVariantId", "LockWarehouse", "LockRequest", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task A_refused_reservation_is_a_defect_and_rolls_back()
    {
        var world = new World { Available = Q(4m), ReserveOk = false };

        Assert.IsType<ReplenishmentResult.Defect>(await Handlers(world).PrepareAsync(Prepare(world.Tag), Ct));

        Assert.False(world.Committed);
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Save", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Hold_releases_at_the_ledger_and_validates_the_reason_before_the_transaction()
    {
        var world = new World { Request = Open(ReplenishmentStatus.Preparing, reserved: 6m) };

        var bad = Assert.IsType<ReplenishmentResult.Invalid>(await Handlers(world).HoldAsync(new HoldReplenishmentCommand(User, 7, world.Tag, "k", " "), Ct));
        Assert.Equal("reason", bad.Issues.Single().Path);
        Assert.Empty(world.Calls);

        var stored = Assert.IsType<ReplenishmentResult.Stored>(await Handlers(world).HoldAsync(new HoldReplenishmentCommand(User, 7, world.Tag, "k", "recount"), Ct));
        Assert.Equal(200, stored.Response.StatusCode);
        Assert.Equal(["Begin", "GetVariantId", "LockWarehouse", "LockRequest", "Release:6.000", "Save:ReservationChanged+PutOnHold", "Read", "Complete", "Commit"], world.Calls);
        Assert.Equal(ReplenishmentStatus.OnHold, world.Request!.Status);
    }

    [Fact]
    public async Task Ship_inserts_the_shipment_before_the_dispatch_movement_and_answers_201()
    {
        var world = new World { Request = Open(ReplenishmentStatus.Preparing, reserved: 6m) };

        var stored = Assert.IsType<ReplenishmentResult.Stored>(
            await Handlers(world).ShipAsync(new ShipReplenishmentCommand(User, 7, world.Tag, "k", "4.000"), Ct));

        Assert.Equal(201, stored.Response.StatusCode);
        Assert.Equal(["Begin", "GetVariantId", "LockWarehouse", "LockRequest", "Unit", "AddShipment", "Ledger:TransferDispatch", "Save:Shipped", "Read", "Complete", "Commit"], world.Calls);
        Assert.Equal((Q(2m), Q(4m), ReplenishmentStatus.PartiallyShipped), (world.Request!.ReservedQuantity, world.Request.ShippedQuantity, world.Request.Status));
    }

    [Theory]
    [InlineData("12", "INVALID_FORMAT")]
    [InlineData("0.000", "NOT_POSITIVE")]
    [InlineData("1000000000.000", "EXCEEDS_MAXIMUM")]
    [InlineData(null, "REQUIRED")]
    public async Task Ship_validates_the_quantity_before_the_transaction(string? quantity, string code)
    {
        var world = new World { Request = Open(ReplenishmentStatus.Preparing, reserved: 6m) };

        var invalid = Assert.IsType<ReplenishmentResult.Invalid>(await Handlers(world).ShipAsync(new ShipReplenishmentCommand(User, 7, world.Tag, "k", quantity), Ct));

        Assert.Equal(("quantity", code), (invalid.Issues.Single().Path, invalid.Issues.Single().Code));
        Assert.Empty(world.Calls);
    }

    [Fact]
    public async Task Ship_conflicts_roll_back_before_any_shipment_or_ledger_write()
    {
        var over = new World { Request = Open(ReplenishmentStatus.Preparing, reserved: 2m) };
        Assert.IsType<ReplenishmentResult.QuantityExceedsReserved>(await Handlers(over).ShipAsync(new ShipReplenishmentCommand(User, 7, over.Tag, "k", "3.000"), Ct));
        Assert.DoesNotContain(over.Calls, c => c is "AddShipment" || c.StartsWith("Ledger", StringComparison.Ordinal));

        var held = new World { Request = Open(ReplenishmentStatus.OnHold) };
        Assert.IsType<ReplenishmentResult.InvalidState>(await Handlers(held).ShipAsync(new ShipReplenishmentCommand(User, 7, held.Tag, "k", "1.000"), Ct));

        var fractions = new World { Request = Open(ReplenishmentStatus.Preparing, reserved: 6m), Fractions = false };
        Assert.IsType<ReplenishmentResult.FractionNotAllowed>(await Handlers(fractions).ShipAsync(new ShipReplenishmentCommand(User, 7, fractions.Tag, "k", "1.500"), Ct));
        Assert.All([over, held, fractions], w => Assert.False(w.Committed));
    }

    [Fact]
    public async Task A_refused_dispatch_post_is_a_defect_and_rolls_back()
    {
        var world = new World { Request = Open(ReplenishmentStatus.Preparing, reserved: 6m), ReserveOk = false };

        Assert.IsType<ReplenishmentResult.Defect>(await Handlers(world).ShipAsync(new ShipReplenishmentCommand(User, 7, world.Tag, "k", "1.000"), Ct));

        Assert.False(world.Committed);
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Save", StringComparison.Ordinal));
    }
}
