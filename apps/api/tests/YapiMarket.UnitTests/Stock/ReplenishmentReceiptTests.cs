using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.UnitTests.Stock;

/// <summary>ADR-049 amendment 3, slice S3: the domain rules of receive, resolve and cancel-remainder, the TRANSFER_RECEIPT / RETURN / LOSS movements, and the lock flow of the handlers (fakes, no database).</summary>
public partial class ReplenishmentTests
{
    private static ReplenishmentRequest Closing(ReplenishmentStatus status, decimal reserved = 0m, decimal shipped = 0m, decimal cancelled = 0m, decimal quantity = 10m)
    {
        var request = Open(status, reserved, shipped, quantity);
        request.CancelledQuantity = Q(cancelled);
        return request;
    }

    // ---------- domain: prepare top-up without a reservation ----------

    [Fact]
    public void A_top_up_of_a_PARTIALLY_SHIPPED_request_without_reservation_and_stock_waits_in_ON_HOLD_with_a_system_reason()
    {
        var request = Open(ReplenishmentStatus.PartiallyShipped, reserved: 0m, shipped: 4m);

        var result = request.Prepare(Quantity.Zero, User, Now);

        Assert.True(result.IsSuccess);
        Assert.Equal((ReplenishmentStatus.OnHold, Quantity.Zero, Q(4m), true), (request.Status, request.ReservedQuantity, request.ShippedQuantity, request.IsOpen));
        var hold = Assert.Single(result.Value.Events);
        Assert.Equal(ReplenishmentEventType.PutOnHold, hold.Type);
        Assert.False(string.IsNullOrWhiteSpace(hold.Reason));
        AssertInvariants(request);
        Assert.Equal(StockErrorCodes.InsufficientStock, request.Prepare(Quantity.Zero, User, Now).Error.Code); // ON_HOLD stays 409 (O2)
    }

    [Fact]
    public void A_top_up_that_already_holds_a_reservation_and_finds_no_stock_is_still_INSUFFICIENT_STOCK()
    {
        var request = Open(ReplenishmentStatus.PartiallyShipped, reserved: 2m, shipped: 4m);

        Assert.Equal(StockErrorCodes.InsufficientStock, request.Prepare(Quantity.Zero, User, Now).Error.Code);
        Assert.Equal((ReplenishmentStatus.PartiallyShipped, Q(2m)), (request.Status, request.ReservedQuantity));
    }

    // ---------- domain: cancel remainder ----------

    [Fact]
    public void Cancel_remainder_of_a_prepared_request_with_nothing_shipped_cancels_it_and_releases_the_reservation()
    {
        var request = Closing(ReplenishmentStatus.Preparing, reserved: 4m);

        var result = request.CancelRemainder(User, "  supplier stop  ", false, Now);

        Assert.True(result.IsSuccess);
        Assert.Equal((ReplenishmentStatus.Cancelled, false, Q(10m), Quantity.Zero, Quantity.Zero), (request.Status, request.IsOpen, request.CancelledQuantity, request.ReservedQuantity, request.Remaining));
        Assert.Equal(("supplier stop", User, Now), (request.CancelReason, request.CancelledByUserId, request.CancelledAt));
        Assert.Equal(Q(4m), result.Value.Release);
        Assert.Equal([ReplenishmentEventType.ReservationChanged, ReplenishmentEventType.RemainderCancelled], result.Value.Events.Select(e => e.Type));
        var cancelled = result.Value.Events[1];
        Assert.Equal((null, Q(10m), "supplier stop"), (cancelled.OldQuantity, cancelled.NewQuantity, cancelled.Reason));
        AssertInvariants(request);
    }

    [Fact]
    public void Cancel_remainder_of_a_request_on_hold_writes_no_reservation_event()
    {
        var request = Closing(ReplenishmentStatus.OnHold);

        var result = request.CancelRemainder(User, "x", false, Now);

        Assert.Equal(ReplenishmentStatus.Cancelled, request.Status);
        Assert.True(result.Value.Release.IsZero);
        Assert.Equal([ReplenishmentEventType.RemainderCancelled], result.Value.Events.Select(e => e.Type));
    }

    [Fact]
    public void Cancel_remainder_after_a_shipment_in_transit_gives_SHIPPED_and_stays_open_without_cancel_data()
    {
        var request = Closing(ReplenishmentStatus.PartiallyShipped, reserved: 2m, shipped: 3m);

        var result = request.CancelRemainder(User, "x", hasInTransit: true, Now);

        Assert.Equal((ReplenishmentStatus.Shipped, true, Q(7m), Quantity.Zero, Quantity.Zero), (request.Status, request.IsOpen, request.CancelledQuantity, request.ReservedQuantity, request.Remaining));
        Assert.Null(request.CancelledAt); // only CANCELLED carries cancel data (the DB CHECK)
        Assert.Null(request.CancelReason);
        Assert.Equal(Q(2m), result.Value.Release);
        Assert.Equal([ReplenishmentEventType.ReservationChanged, ReplenishmentEventType.RemainderCancelled], result.Value.Events.Select(e => e.Type));
        AssertInvariants(request);
    }

    [Fact]
    public void Cancel_remainder_with_everything_shipped_received_completes_the_request()
    {
        var request = Closing(ReplenishmentStatus.PartiallyShipped, shipped: 3m);

        var result = request.CancelRemainder(User, "x", hasInTransit: false, Now);

        Assert.Equal((ReplenishmentStatus.Completed, false, Q(7m)), (request.Status, request.IsOpen, request.CancelledQuantity));
        Assert.Equal([ReplenishmentEventType.RemainderCancelled, ReplenishmentEventType.Completed], result.Value.Events.Select(e => e.Type));
        Assert.Null(result.Value.Events[1].ShipmentId);
        AssertInvariants(request);
    }

    [Theory]
    [InlineData(ReplenishmentStatus.Created)]
    [InlineData(ReplenishmentStatus.Shipped)]
    [InlineData(ReplenishmentStatus.Completed)]
    [InlineData(ReplenishmentStatus.Cancelled)]
    public void Cancel_remainder_is_refused_outside_PREPARING_ON_HOLD_and_PARTIALLY_SHIPPED(ReplenishmentStatus status)
    {
        var request = Closing(status);

        Assert.Equal(StockErrorCodes.InvalidStateTransition, request.CancelRemainder(User, "x", false, Now).Error.Code);
        Assert.Equal((status, Quantity.Zero), (request.Status, request.CancelledQuantity));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Cancel_remainder_needs_a_reason_and_changes_nothing_without_one(string? reason)
    {
        var request = Closing(ReplenishmentStatus.Preparing, reserved: 5m);

        Assert.Equal("reason", request.CancelRemainder(User, reason, false, Now).Error.Issues!.Single().Path);
        Assert.Equal((ReplenishmentStatus.Preparing, Q(5m), Quantity.Zero), (request.Status, request.ReservedQuantity, request.CancelledQuantity));
    }

    // ---------- domain: completion at receipt ----------

    [Fact]
    public void The_receipt_of_the_last_shipment_completes_a_SHIPPED_request_and_names_the_shipment()
    {
        var request = Closing(ReplenishmentStatus.Shipped, shipped: 10m);

        var completed = request.CompleteAfterReceipt(900, otherInTransit: false, User, Now);

        Assert.NotNull(completed);
        Assert.Equal((ReplenishmentStatus.Completed, false), (request.Status, request.IsOpen));
        Assert.Equal((ReplenishmentEventType.Completed, 900L, User), (completed.Type, completed.ShipmentId, completed.ActorUserId));
    }

    [Theory]
    [InlineData(ReplenishmentStatus.Shipped, true)]
    [InlineData(ReplenishmentStatus.PartiallyShipped, false)]
    [InlineData(ReplenishmentStatus.Preparing, false)]
    [InlineData(ReplenishmentStatus.OnHold, false)]
    public void A_receipt_does_not_complete_a_request_that_has_another_shipment_in_transit_or_is_not_SHIPPED(ReplenishmentStatus status, bool otherInTransit)
    {
        var request = Closing(status, shipped: 5m);

        Assert.Null(request.CompleteAfterReceipt(900, otherInTransit, User, Now));
        Assert.Equal(status, request.Status);
    }

    // ---------- domain: shipment rules ----------

    [Theory]
    [InlineData("10.000", "10.000", "RECEIVED", "0.000")]
    [InlineData("10.000", "7.000", "DISCREPANCY", "3.000")]
    [InlineData("10.000", "0.000", "DISCREPANCY", "10.000")] // nothing arrived: allowed
    [InlineData("10.000", "9.999", "DISCREPANCY", "0.001")]
    public void Receive_decides_RECEIVED_or_DISCREPANCY_with_the_exact_difference(string shipped, string received, string status, string difference)
    {
        var result = ReplenishmentShipmentRules.Receive("IN_TRANSIT", Quantity.TryParse(shipped, out var s) ? s : default, Quantity.TryParse(received, out var r) ? r : default, true);

        Assert.True(result.IsSuccess);
        Assert.Equal((status, received, difference), (result.Value.Status, result.Value.Received.ToString(), result.Value.Discrepancy.ToString()));
    }

    [Fact]
    public void Receive_checks_state_then_bounds_then_the_fraction_rule_then_the_shipped_quantity()
    {
        Assert.Equal(StockErrorCodes.InvalidStateTransition, ReplenishmentShipmentRules.Receive("RECEIVED", Q(5m), Q(5m), true).Error.Code);
        Assert.Equal(StockErrorCodes.InvalidStateTransition, ReplenishmentShipmentRules.Receive("DISCREPANCY", Q(5m), Q(1m), true).Error.Code);
        Assert.Equal(StockErrorCodes.ValidationFailed, ReplenishmentShipmentRules.Receive("IN_TRANSIT", Q(5m), Quantity.TryParse("1000000000.000", out var big) ? big : default, true).Error.Code);
        Assert.Equal(StockErrorCodes.FractionNotAllowed, ReplenishmentShipmentRules.Receive("IN_TRANSIT", Q(5m), Q(9.5m), false).Error.Code); // fraction before the shipped check
        Assert.Equal(StockErrorCodes.QuantityExceedsShipped, ReplenishmentShipmentRules.Receive("IN_TRANSIT", Q(5m), Q(6m), false).Error.Code);
        Assert.Equal(StockErrorCodes.QuantityExceedsShipped, ReplenishmentShipmentRules.Receive("IN_TRANSIT", Q(5m), Q(5.001m), true).Error.Code);
    }

    [Fact]
    public void Resolve_needs_a_DISCREPANCY_and_a_reason_and_trims_it()
    {
        var ok = ReplenishmentShipmentRules.Resolve("DISCREPANCY", "  damaged  ");

        Assert.Equal("damaged", ok.Value.Reason);
        Assert.Equal(StockErrorCodes.InvalidStateTransition, ReplenishmentShipmentRules.Resolve("IN_TRANSIT", "x").Error.Code);
        Assert.Equal(StockErrorCodes.InvalidStateTransition, ReplenishmentShipmentRules.Resolve("RECEIVED", "x").Error.Code);
        Assert.Equal(StockErrorCodes.InvalidStateTransition, ReplenishmentShipmentRules.Resolve("RESOLVED", "x").Error.Code);
        Assert.Equal("reason", ReplenishmentShipmentRules.Resolve("DISCREPANCY", "  ").Error.Issues!.Single().Path);
        Assert.Equal("reason", ReplenishmentShipmentRules.Resolve("DISCREPANCY", new string('x', 501)).Error.Issues!.Single().Path);
    }

    [Fact]
    public void Wire_values_of_the_S3_enums_are_unique_and_round_trip()
    {
        Assert.True(ShipmentResolutions.TryParse("WRITE_OFF", out var writeOff));
        Assert.Equal((ShipmentResolution.WriteOff, "RETURN_TO_WAREHOUSE"), (writeOff, ShipmentResolutions.ToWire(ShipmentResolution.ReturnToWarehouse)));
        Assert.False(ShipmentResolutions.TryParse("write_off", out _));
        Assert.False(ShipmentResolutions.TryParse(null, out _));
        foreach (var type in Enum.GetValues<ReplenishmentTriggerType>())
        {
            Assert.True(ReplenishmentTriggerTypes.TryParse(ReplenishmentTriggerTypes.ToWire(type), out var back) && back == type);
        }

        foreach (var type in Enum.GetValues<ReplenishmentEventType>())
        {
            Assert.True(ReplenishmentEventTypes.TryParse(ReplenishmentEventTypes.ToWire(type), out var back) && back == type);
        }

        foreach (var type in Enum.GetValues<MovementType>())
        {
            Assert.True(MovementTypes.TryParse(MovementTypes.ToWire(type), out var back) && back == type);
        }

        Assert.Equal(["RECEIPT", "REMAINDER_CANCEL", "DISCREPANCY_RESOLUTION"], new[] { ReplenishmentTriggerType.Receipt, ReplenishmentTriggerType.RemainderCancel, ReplenishmentTriggerType.DiscrepancyResolution }.Select(ReplenishmentTriggerTypes.ToWire));
        Assert.Equal(["COMPLETED", "REMAINDER_CANCELLED"], new[] { ReplenishmentEventType.Completed, ReplenishmentEventType.RemainderCancelled }.Select(ReplenishmentEventTypes.ToWire));
    }

    // ---------- movements ----------

    [Fact]
    public void The_receipt_return_and_loss_movements_leave_TRANSIT_for_the_shelf_the_warehouse_and_the_loss_location()
    {
        var receipt = StockMovement.CreateTransferReceipt(5, Q(3m), 900, User, Now);
        var back = StockMovement.CreateTransferReturn(5, Q(3m), 900, User, Now);
        var loss = StockMovement.CreateTransferLoss(5, Q(3m), 900, User, Now);

        Assert.Equal((StockLocationCode.Transit, StockLocationCode.ShelfArea), (receipt.Value.From, receipt.Value.To));
        Assert.Equal((StockLocationCode.Transit, StockLocationCode.Warehouse), (back.Value.From, back.Value.To));
        Assert.Equal((StockLocationCode.Transit, StockLocationCode.Loss), (loss.Value.From, loss.Value.To));
        Assert.All(new[] { receipt.Value, back.Value, loss.Value }, m =>
        {
            Assert.Equal((MovementReferenceType.ReplenishmentShipment, 900L, (long?)null), (m.Reference.Type, m.Reference.Id, m.Reference.LineId));
            Assert.False(m.BalanceLegs()[0].ConsumesReservation);
            Assert.Equal((StockLocationCode.Transit, LegDirection.Outgoing), (m.BalanceLegs()[0].Location, m.BalanceLegs()[0].Direction));
        });
        Assert.Equal([StockLocationCode.ShelfArea], receipt.Value.BalanceLegs().Skip(1).Select(l => l.Location));
        Assert.Equal([StockLocationCode.Warehouse], back.Value.BalanceLegs().Skip(1).Select(l => l.Location));
        Assert.Single(loss.Value.BalanceLegs()); // LOSS has no balance: the quantity simply leaves the stock
        Assert.Equal(["TRANSFER_RECEIPT", "TRANSFER_RETURN", "TRANSFER_LOSS"], new[] { receipt.Value, back.Value, loss.Value }.Select(m => MovementTypes.ToWire(m.Type)));
    }

    [Fact]
    public void The_transfer_movements_refuse_wrong_locations_references_and_reversals()
    {
        var reference = new MovementReference(MovementReferenceType.ReplenishmentShipment, 1, null);

        Assert.False(StockMovement.Create(MovementType.TransferReceipt, 1, StockLocationCode.Warehouse, StockLocationCode.ShelfArea, Q(1m), reference, User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.TransferReceipt, 1, StockLocationCode.Transit, StockLocationCode.Warehouse, Q(1m), reference, User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.TransferReturn, 1, StockLocationCode.Transit, StockLocationCode.ShelfArea, Q(1m), reference, User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.TransferLoss, 1, StockLocationCode.Transit, StockLocationCode.Warehouse, Q(1m), reference, User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.TransferLoss, 1, StockLocationCode.Transit, StockLocationCode.Loss, Q(1m), new MovementReference(MovementReferenceType.Sale, 1, 1), User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.TransferReceipt, 1, StockLocationCode.Transit, StockLocationCode.ShelfArea, Q(1m), new MovementReference(MovementReferenceType.ReplenishmentShipment, 1, 2), User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.TransferReceipt, 1, StockLocationCode.Transit, StockLocationCode.ShelfArea, Q(0m), reference, User, Now).IsSuccess);
        Assert.False(StockMovement.Create(MovementType.TransferReturn, 1, StockLocationCode.Transit, StockLocationCode.Warehouse, Q(1m), reference, User, Now, reversalOfMovementId: 5).IsSuccess);
    }

    [Fact]
    public void S3_request_hashes_differ_by_operation_id_quantity_resolution_and_reason()
    {
        Assert.NotEqual(RequestHash.ForReplenishmentReceive(7, Q(1m)), RequestHash.ForReplenishmentReceive(7, Q(2m)));
        Assert.NotEqual(RequestHash.ForReplenishmentReceive(7, Q(1m)), RequestHash.ForReplenishmentReceive(8, Q(1m)));
        Assert.NotEqual(RequestHash.ForReplenishmentResolve(7, ShipmentResolution.WriteOff, "a"), RequestHash.ForReplenishmentResolve(7, ShipmentResolution.ReturnToWarehouse, "a"));
        Assert.NotEqual(RequestHash.ForReplenishmentResolve(7, ShipmentResolution.WriteOff, "a"), RequestHash.ForReplenishmentResolve(7, ShipmentResolution.WriteOff, "b"));
        Assert.NotEqual(RequestHash.ForReplenishmentCancelRemainder(7, "a"), RequestHash.ForReplenishmentHold(7, "a"));
        Assert.Equal(RequestHash.ForReplenishmentReceive(7, Q(1m)), RequestHash.ForReplenishmentReceive(7, Quantity.TryParse("1.000", out var one) ? one : default));
    }

    // ---------- handlers: lock flow ----------

    private static ShipmentRecord InTransit(World world, string quantity = "10.000", string status = "IN_TRANSIT", string? received = null, string? discrepancy = null) =>
        new(500, 7, 1, Quantity.TryParse(quantity, out var q) ? q : default, status,
            received is null ? null : Quantity.TryParse(received, out var r) ? r : default, discrepancy is null ? null : Quantity.TryParse(discrepancy, out var d) ? d : default, world.Tag);

    private static ReceiveShipmentCommand Receive(EntityTag? ifMatch, string? received = "10.000") => new(User, 500, ifMatch, "key-r", received);

    private static ResolveShipmentCommand Resolve(EntityTag? ifMatch, string? resolution = "WRITE_OFF", string? reason = "damaged") => new(User, 500, ifMatch, "key-s", resolution, reason);

    private static CancelRemainderCommand CancelRemainder(EntityTag? ifMatch, string? reason = "supplier stop") => new(User, 7, ifMatch, "key-c", reason);

    [Fact]
    public async Task Receive_flow_is_applock_ids_W_V_request_shipment_ledger_save_complete_evaluate_read_commit()
    {
        var world = new World { Request = Closing(ReplenishmentStatus.Shipped, shipped: 10m) };
        world.Shipment = InTransit(world);

        var result = await Handlers(world).ReceiveAsync(Receive(world.Tag), Ct);

        var stored = Assert.IsType<ReplenishmentResult.Stored>(result);
        Assert.False(stored.Replayed);
        Assert.Equal(200, stored.Response.StatusCode);
        Assert.Equal(
            ["Begin", "GetShipmentKeys", "LockWarehouse", "LockVariant", "LockRequest", "LockShipment", "Unit", "Ledger:TransferReceipt", "SaveReceipt:RECEIVED:10.000:0.000",
                "HasInTransit", "Save:Completed", "Evaluate:Receipt:500:1", "ReadShipment", "Complete", "Commit"],
            world.Calls);
        Assert.Equal((ReplenishmentStatus.Completed, false), (world.Request!.Status, world.Request.IsOpen));
    }

    [Fact]
    public async Task A_receipt_of_zero_posts_no_movement_and_a_short_receipt_keeps_a_PARTIALLY_SHIPPED_request_untouched()
    {
        var world = new World { Request = Closing(ReplenishmentStatus.PartiallyShipped, reserved: 5m, shipped: 5m) };
        world.Shipment = InTransit(world, "5.000");

        var result = await Handlers(world).ReceiveAsync(Receive(world.Tag, "0.000"), Ct);

        Assert.IsType<ReplenishmentResult.Stored>(result);
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Ledger", StringComparison.Ordinal));
        Assert.Contains("SaveReceipt:DISCREPANCY:0.000:5.000", world.Calls);
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Save:", StringComparison.Ordinal)); // the request row is not written
        Assert.Equal(ReplenishmentStatus.PartiallyShipped, world.Request!.Status);
        Assert.Contains("Evaluate:Receipt:500:1", world.Calls);
    }

    [Fact]
    public async Task A_receipt_above_the_shipped_quantity_a_stale_ETag_and_a_closed_shipment_roll_back_before_the_ledger()
    {
        var world = new World { Request = Closing(ReplenishmentStatus.Shipped, shipped: 10m) };
        world.Shipment = InTransit(world);

        Assert.IsType<ReplenishmentResult.QuantityExceedsShipped>(await Handlers(world).ReceiveAsync(Receive(world.Tag, "10.001"), Ct));
        Assert.IsType<ReplenishmentResult.Stale>(await Handlers(world).ReceiveAsync(Receive(EntityTag.FromRowVersion([99])), Ct));
        world.Shipment = InTransit(world, status: "RECEIVED", received: "10.000", discrepancy: "0.000");
        var closed = Assert.IsType<ReplenishmentResult.InvalidState>(await Handlers(world).ReceiveAsync(Receive(world.Tag), Ct));

        Assert.False(string.IsNullOrWhiteSpace(closed.Message));
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Ledger", StringComparison.Ordinal) || c.StartsWith("Save", StringComparison.Ordinal) || c.StartsWith("Evaluate", StringComparison.Ordinal));
        Assert.False(world.Committed);
    }

    [Fact]
    public async Task A_receipt_body_is_validated_before_any_lock()
    {
        var world = new World { Shipment = InTransit(new World()) };

        Assert.IsType<ReplenishmentResult.Invalid>(await Handlers(world).ReceiveAsync(Receive(world.Tag, null), Ct));
        Assert.IsType<ReplenishmentResult.Invalid>(await Handlers(world).ReceiveAsync(Receive(world.Tag, "abc"), Ct));
        Assert.IsType<ReplenishmentResult.Invalid>(await Handlers(world).ReceiveAsync(Receive(world.Tag, "1000000000.000"), Ct));
        Assert.IsType<ReplenishmentResult.Invalid>(await Handlers(world).ReceiveAsync(Receive(world.Tag, "-1.000"), Ct));

        Assert.Empty(world.Calls);
    }

    [Fact]
    public async Task A_ledger_refusal_of_the_receipt_is_a_defect_and_rolls_back_without_saving_or_evaluating()
    {
        var world = new World { Request = Closing(ReplenishmentStatus.Shipped, shipped: 10m), ReserveOk = false };
        world.Shipment = InTransit(world);

        var result = await Handlers(world).ReceiveAsync(Receive(world.Tag), Ct);

        Assert.IsType<ReplenishmentResult.Defect>(result);
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Save", StringComparison.Ordinal) || c.StartsWith("Evaluate", StringComparison.Ordinal) || c == "Complete");
        Assert.Equal("Rollback", world.Calls[^1]);
    }

    [Fact]
    public async Task Without_If_Match_receive_resolve_and_cancel_remainder_answer_404_or_428_before_any_lock_and_a_replay_writes_nothing()
    {
        var world = new World { Request = Closing(ReplenishmentStatus.Preparing, reserved: 5m) };
        world.Shipment = InTransit(world);

        Assert.IsType<ReplenishmentResult.PreconditionRequired>(await Handlers(world).ReceiveAsync(Receive(null), Ct));
        Assert.IsType<ReplenishmentResult.PreconditionRequired>(await Handlers(world).ResolveAsync(Resolve(null), Ct));
        Assert.IsType<ReplenishmentResult.PreconditionRequired>(await Handlers(world).CancelRemainderAsync(CancelRemainder(null), Ct));
        Assert.Equal(["ShipmentExists", "Rollback", "ShipmentExists", "Rollback", "Exists", "Rollback"], world.Calls);

        world.Calls.Clear();
        world.Begin = new IdempotencyBeginResult.Replay(new StoredResponse(200, "application/json", "{}", "\"1\""));
        var replay = Assert.IsType<ReplenishmentResult.Stored>(await Handlers(world).ReceiveAsync(Receive(world.Tag), Ct));
        Assert.True(replay.Replayed);
        Assert.Equal(["Begin", "Rollback"], world.Calls);
        world.Shipment = null;
        world.Begin = new IdempotencyBeginResult.Proceed();
        world.Calls.Clear();
        Assert.IsType<ReplenishmentResult.NotFound>(await Handlers(world).ReceiveAsync(Receive(world.Tag), Ct));
    }

    [Fact]
    public async Task Resolve_flow_skips_the_request_row_and_posts_the_return_or_the_loss()
    {
        var world = new World();
        world.Shipment = InTransit(world, status: "DISCREPANCY", received: "6.000", discrepancy: "4.000");

        var written = await Handlers(world).ResolveAsync(Resolve(world.Tag), Ct);

        Assert.IsType<ReplenishmentResult.Stored>(written);
        Assert.Equal(
            ["Begin", "GetShipmentKeys", "LockWarehouse", "LockVariant", "LockShipment", "Ledger:TransferLoss", "SaveResolution:WriteOff:damaged",
                "Evaluate:DiscrepancyResolution:500:1", "ReadShipment", "Complete", "Commit"],
            world.Calls);

        world.Calls.Clear();
        await Handlers(world).ResolveAsync(Resolve(world.ShipmentTag, "RETURN_TO_WAREHOUSE", "  found  "), Ct);
        Assert.Contains("Ledger:TransferReturn", world.Calls);
        Assert.Contains("SaveResolution:ReturnToWarehouse:found", world.Calls);
    }

    [Fact]
    public async Task Resolve_validates_the_body_first_then_refuses_a_shipment_that_is_not_in_DISCREPANCY()
    {
        var world = new World();
        world.Shipment = InTransit(world, status: "DISCREPANCY", received: "6.000", discrepancy: "4.000");

        Assert.IsType<ReplenishmentResult.Invalid>(await Handlers(world).ResolveAsync(Resolve(world.Tag, null), Ct));
        Assert.IsType<ReplenishmentResult.Invalid>(await Handlers(world).ResolveAsync(Resolve(world.Tag, "write_off"), Ct));
        Assert.IsType<ReplenishmentResult.Invalid>(await Handlers(world).ResolveAsync(Resolve(world.Tag, "WRITE_OFF", "  "), Ct));
        Assert.Empty(world.Calls);

        world.Shipment = InTransit(world, status: "RESOLVED", received: "6.000", discrepancy: "4.000");
        Assert.IsType<ReplenishmentResult.InvalidState>(await Handlers(world).ResolveAsync(Resolve(world.Tag), Ct));
        world.Shipment = InTransit(world);
        Assert.IsType<ReplenishmentResult.InvalidState>(await Handlers(world).ResolveAsync(Resolve(world.Tag), Ct));
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Ledger", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Cancel_remainder_flow_locks_W_then_V_then_the_request_releases_saves_then_evaluates_after_the_save()
    {
        var world = new World { Request = Closing(ReplenishmentStatus.PartiallyShipped, reserved: 6m, shipped: 4m), OtherInTransit = true };

        var result = await Handlers(world).CancelRemainderAsync(CancelRemainder(world.Tag), Ct);

        Assert.IsType<ReplenishmentResult.Stored>(result);
        Assert.Equal(
            ["Begin", "GetVariantId", "LockWarehouse", "LockVariant", "LockRequest", "HasInTransit", "Release:6.000", "Save:ReservationChanged+RemainderCancelled",
                "Evaluate:RemainderCancel:7:1", "Read", "Complete", "Commit"],
            world.Calls);
        Assert.Equal((ReplenishmentStatus.Shipped, Q(6m)), (world.Request!.Status, world.Request.CancelledQuantity));
    }

    [Fact]
    public async Task Cancel_remainder_in_a_wrong_state_or_with_a_refused_release_rolls_back_without_saving()
    {
        var created = new World { Request = Closing(ReplenishmentStatus.Created) };
        Assert.IsType<ReplenishmentResult.InvalidState>(await Handlers(created).CancelRemainderAsync(CancelRemainder(created.Tag), Ct));
        Assert.DoesNotContain(created.Calls, c => c.StartsWith("Save", StringComparison.Ordinal) || c.StartsWith("Evaluate", StringComparison.Ordinal));

        var refused = new World { Request = Closing(ReplenishmentStatus.Preparing, reserved: 6m), ReserveOk = false };
        Assert.IsType<ReplenishmentResult.Defect>(await Handlers(refused).CancelRemainderAsync(CancelRemainder(refused.Tag), Ct));
        Assert.DoesNotContain(refused.Calls, c => c.StartsWith("Save", StringComparison.Ordinal) || c.StartsWith("Evaluate", StringComparison.Ordinal));

        var noReason = new World { Request = Closing(ReplenishmentStatus.Preparing, reserved: 6m) };
        Assert.IsType<ReplenishmentResult.Invalid>(await Handlers(noReason).CancelRemainderAsync(CancelRemainder(noReason.Tag, " "), Ct));
        Assert.Empty(noReason.Calls);
    }
}
