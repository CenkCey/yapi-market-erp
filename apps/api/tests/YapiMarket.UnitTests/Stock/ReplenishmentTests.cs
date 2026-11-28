using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.UnitTests.Stock;

/// <summary>ADR-049 amendment 1, slice S1: the evaluator decision, the domain rules of edit and cancel, and the lock flow of the handlers (fakes, no database).</summary>
public partial class ReplenishmentTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 13, 10, 0, 0, TimeSpan.Zero);
    private static readonly Guid User = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Quantity Q(decimal v) => Quantity.From(v);

    private static ThresholdFacts Facts(
        int id = 1, bool active = true, decimal? min = 3m, decimal? request = 10m, decimal shelf = 3m, decimal transit = 0m, bool open = false) =>
        new(id, active, min is { } m ? Q(m) : null, request is { } r ? Q(r) : null, Q(shelf), Q(transit), open);

    private static readonly ThresholdTrigger Trigger = new(ReplenishmentTriggerType.Sale, 77);

    // ---------- evaluator decision ----------

    [Theory]
    [InlineData("3.000", "0.000", true)] // exactly the minimum
    [InlineData("3.001", "0.000", false)] // minimum + 0.001
    [InlineData("2.000", "1.000", true)] // in transit counts (ADR-012)
    [InlineData("2.000", "1.001", false)]
    [InlineData("0.000", "0.000", true)]
    public void Boundary_is_shelf_plus_in_transit_at_or_below_the_minimum(string shelf, string transit, bool creates)
    {
        var fact = Facts(shelf: decimal.Parse(shelf, System.Globalization.CultureInfo.InvariantCulture), transit: decimal.Parse(transit, System.Globalization.CultureInfo.InvariantCulture));

        var request = ShelfReplenishmentEvaluator.Decide(fact, Trigger, Now);

        Assert.Equal(creates, request is not null);
        if (request is null) return;
        Assert.Equal((ReplenishmentStatus.Created, true, Q(10m), Q(10m), 1), (request.Status, request.IsOpen, request.Quantity, request.InitialQuantity, request.VariantId));
        Assert.Equal((ReplenishmentTriggerType.Sale, 77L, Q(3m), Now), (request.TriggerType, request.TriggerReferenceId, request.ShelfMinimumAtTrigger, request.CreatedAt));
        Assert.Equal(fact.ShelfOnHand + fact.TransitOnHand, request.ShelfQuantityAtTrigger);
    }

    [Fact]
    public void Nothing_is_created_for_an_inactive_variant_an_incomplete_policy_a_zero_quantity_or_an_open_request()
    {
        Assert.Null(ShelfReplenishmentEvaluator.Decide(Facts(active: false), Trigger, Now));
        Assert.Null(ShelfReplenishmentEvaluator.Decide(Facts(min: null), Trigger, Now));
        Assert.Null(ShelfReplenishmentEvaluator.Decide(Facts(request: null), Trigger, Now));
        Assert.Null(ShelfReplenishmentEvaluator.Decide(Facts(request: 0m), Trigger, Now));
        Assert.Null(ShelfReplenishmentEvaluator.Decide(Facts(open: true), Trigger, Now));
        Assert.NotNull(ShelfReplenishmentEvaluator.Decide(Facts(min: 0m, shelf: 0m), Trigger, Now)); // a zero minimum is a real minimum
    }

    private sealed class EvaluatorStore(params ThresholdFacts[] facts) : IReplenishmentEvaluatorStore
    {
        public List<int[]> Locked { get; } = [];
        public List<ReplenishmentRequest[]> Added { get; } = [];

        public Task<IReadOnlyList<ThresholdFacts>> LockAndReadAsync(IReadOnlyList<int> ascendingVariantIds, CancellationToken cancellationToken = default)
        {
            Locked.Add(ascendingVariantIds.ToArray());
            return Task.FromResult<IReadOnlyList<ThresholdFacts>>(facts.Where(f => ascendingVariantIds.Contains(f.VariantId)).Reverse().ToList());
        }

        public Task AddAsync(IReadOnlyList<ReplenishmentRequest> requests, CancellationToken cancellationToken = default)
        {
            Added.Add(requests.ToArray());
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task The_evaluator_sorts_and_deduplicates_the_ids_creates_in_ascending_order_and_stores_the_trigger()
    {
        var store = new EvaluatorStore(Facts(id: 5), Facts(id: 9, shelf: 50m), Facts(id: 2, active: false), Facts(id: 7));
        var evaluator = new ShelfReplenishmentEvaluator(store, new FixedClock(Now));

        await evaluator.EvaluateAsync([9, 5, 7, 5, 2, 9], new ThresholdTrigger(ReplenishmentTriggerType.CountApproval, 12), Ct);

        Assert.Equal([2, 5, 7, 9], store.Locked.Single());
        var added = store.Added.Single();
        Assert.Equal([5, 7], added.Select(r => r.VariantId)); // ascending; 9 is above its minimum, 2 inactive
        Assert.All(added, r => Assert.Equal((ReplenishmentTriggerType.CountApproval, 12L), (r.TriggerType, r.TriggerReferenceId)));
    }

    [Fact]
    public async Task The_evaluator_does_not_touch_the_store_for_no_ids_and_writes_nothing_when_nothing_qualifies()
    {
        var store = new EvaluatorStore(Facts(id: 1, shelf: 99m));
        var evaluator = new ShelfReplenishmentEvaluator(store, new FixedClock(Now));

        await evaluator.EvaluateAsync([], Trigger, Ct);
        await evaluator.EvaluateAsync([1], Trigger, Ct);

        Assert.Single(store.Locked); // the empty call returned before the lock
        Assert.Empty(store.Added);
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // ---------- domain: edit and cancel ----------

    private static ReplenishmentRequest Created(ReplenishmentStatus status = ReplenishmentStatus.Created) =>
        new()
        {
            Id = 7, VariantId = 1, Status = status, IsOpen = ReplenishmentStatuses.IsOpen(status), Quantity = Q(10m), InitialQuantity = Q(10m),
            CreatedAt = Now.AddHours(-1), RowVersion = [1],
        };

    [Fact]
    public void ChangeQuantity_writes_the_event_with_old_and_new_quantity_and_the_same_value_writes_none()
    {
        var request = Created();

        var changed = request.ChangeQuantity(Q(12.5m), true, User, Now);
        var same = request.ChangeQuantity(Q(12.5m), true, User, Now);

        Assert.Equal(Q(12.5m), request.Quantity);
        var @event = changed.Value!;
        Assert.Equal((ReplenishmentEventType.QuantityChanged, Q(10m), Q(12.5m), User, 7L), (@event.Type, @event.OldQuantity, @event.NewQuantity, @event.ActorUserId, @event.ReplenishmentRequestId));
        Assert.True(same.IsSuccess);
        Assert.Null(same.Value);
        Assert.Equal(Q(10m), request.InitialQuantity); // never changes
    }

    [Theory]
    [InlineData("0.000")]
    [InlineData("1000000000.000")]
    public void ChangeQuantity_rejects_zero_and_above_the_business_limit(string value)
    {
        var request = Created();

        var result = request.ChangeQuantity(Quantity.TryParse(value, out var q) ? q : default, true, User, Now);

        Assert.Equal(StockErrorCodes.ValidationFailed, result.Error.Code);
        Assert.Equal("quantity", result.Error.Issues!.Single().Path);
        Assert.Equal(Q(10m), request.Quantity);
    }

    [Fact]
    public void ChangeQuantity_rejects_a_fraction_on_an_integral_unit_after_the_state_check()
    {
        Assert.Equal(StockErrorCodes.FractionNotAllowed, Created().ChangeQuantity(Q(2.5m), false, User, Now).Error.Code);
        Assert.True(Created().ChangeQuantity(Q(2m), false, User, Now).IsSuccess);
        Assert.Equal(StockErrorCodes.RequestLocked, Created(ReplenishmentStatus.Preparing).ChangeQuantity(Q(2.5m), false, User, Now).Error.Code);
    }

    [Theory]
    [InlineData(ReplenishmentStatus.Preparing, StockErrorCodes.RequestLocked)]
    [InlineData(ReplenishmentStatus.OnHold, StockErrorCodes.RequestLocked)]
    [InlineData(ReplenishmentStatus.PartiallyShipped, StockErrorCodes.RequestLocked)]
    [InlineData(ReplenishmentStatus.Shipped, StockErrorCodes.RequestLocked)]
    [InlineData(ReplenishmentStatus.Completed, StockErrorCodes.InvalidStateTransition)]
    [InlineData(ReplenishmentStatus.Cancelled, StockErrorCodes.InvalidStateTransition)]
    public void Edit_and_cancel_are_refused_outside_CREATED_open_is_locked_closed_is_an_invalid_transition(ReplenishmentStatus status, string code)
    {
        var request = Created(status);

        Assert.Equal(code, request.ChangeQuantity(Q(5m), true, User, Now).Error.Code);
        Assert.Equal(code, request.Cancel(User, "reason", Now).Error.Code);
        Assert.Equal(status, request.Status);
        Assert.Equal(Q(10m), request.Quantity);
    }

    [Fact]
    public void Cancel_closes_the_request_trims_the_reason_and_writes_the_event()
    {
        var request = Created();

        var result = request.Cancel(User, "  not needed  ", Now);

        Assert.Equal((ReplenishmentStatus.Cancelled, false, "not needed", User, Now), (request.Status, request.IsOpen, request.CancelReason, request.CancelledByUserId, request.CancelledAt));
        Assert.Equal((ReplenishmentEventType.Cancelled, null, null, User), (result.Value.Type, result.Value.OldQuantity, result.Value.NewQuantity, result.Value.ActorUserId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Cancel_needs_a_reason(string? reason)
    {
        var request = Created();

        var result = request.Cancel(User, reason, Now);

        Assert.Equal("reason", result.Error.Issues!.Single().Path);
        Assert.Equal(ReplenishmentStatus.Created, request.Status);
    }

    [Fact]
    public void Cancel_reason_is_limited_to_500_characters_after_trimming()
    {
        Assert.True(Created().Cancel(User, new string('x', 500) + "   ", Now).IsSuccess);
        Assert.False(Created().Cancel(User, new string('x', 501), Now).IsSuccess);
    }

    // ---------- handlers: lock flow ----------

    private sealed class World
    {
        public List<string> Calls { get; } = [];
        public ReplenishmentRequest? Request { get; set; } = Created();
        public byte Version { get; set; } = 1;
        public bool Fractions { get; set; } = true;
        public bool Committed { get; set; }
        public Quantity Available { get; set; } = Quantity.Zero;
        public long NextShipmentId { get; set; } = 500;
        public ShipmentRecord? Shipment { get; set; }
        public bool OtherInTransit { get; set; }
        public Func<ThresholdTrigger, Task>? OnEvaluate { get; set; }
        public IdempotencyBeginResult Begin { get; set; } = new IdempotencyBeginResult.Proceed();
        public bool ReserveOk { get; set; } = true;
        public StoredResponse? Completed { get; set; }

        public byte ShipmentVersion { get; set; } = 1;

        public EntityTag Tag => EntityTag.FromRowVersion([Version]);

        public EntityTag ShipmentTag => EntityTag.FromRowVersion([ShipmentVersion]);
    }

    private sealed class Runner(World world) : ITransactionRunner
    {
        public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default)
        {
            var outcome = await work(cancellationToken);
            world.Calls.Add(outcome.Commit ? "Commit" : "Rollback");
            world.Committed = outcome.Commit;
            return outcome.Result;
        }
    }

    private sealed class Repository(World world) : IReplenishmentRepository
    {
        public Task<bool> ExistsAsync(long requestId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Exists");
            return Task.FromResult(world.Request is not null && requestId == 7);
        }

        public Task<int?> GetVariantIdAsync(long requestId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("GetVariantId");
            return Task.FromResult<int?>(world.Request is not null && requestId == 7 ? 1 : null);
        }

        public Task LockWarehouseBalanceAsync(int variantId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LockWarehouse");
            return Task.CompletedTask;
        }

        public Task<VersionedReplenishmentRequest?> GetForUpdateAsync(long requestId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LockRequest");
            return Task.FromResult<VersionedReplenishmentRequest?>(new VersionedReplenishmentRequest(world.Request!, world.Tag));
        }

        public Task<bool> ShipmentExistsAsync(long shipmentId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("ShipmentExists");
            return Task.FromResult(world.Shipment is not null && shipmentId == world.Shipment.ShipmentId);
        }

        public Task<(long RequestId, int VariantId)?> GetShipmentKeysAsync(long shipmentId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("GetShipmentKeys");
            return Task.FromResult<(long, int)?>(world.Shipment is { } s && shipmentId == s.ShipmentId ? (s.RequestId, s.VariantId) : null);
        }

        public Task LockVariantAsync(int variantId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LockVariant");
            return Task.CompletedTask;
        }

        public Task<ShipmentRecord?> GetShipmentForUpdateAsync(long shipmentId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LockShipment");
            return Task.FromResult(world.Shipment is { } s ? s with { ETag = world.ShipmentTag } : null);
        }

        public Task<bool> HasInTransitShipmentAsync(long requestId, long exceptShipmentId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("HasInTransit");
            return Task.FromResult(world.OtherInTransit);
        }

        public Task<EntityTag> SaveReceiptAsync(long shipmentId, ReceiptDecision decision, Guid receivedByUserId, DateTimeOffset receivedAt, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"SaveReceipt:{decision.Status}:{decision.Received}:{decision.Discrepancy}");
            world.ShipmentVersion++;
            return Task.FromResult(world.ShipmentTag);
        }

        public Task<EntityTag> SaveResolutionAsync(long shipmentId, ShipmentResolution resolution, string reason, Guid resolvedByUserId, DateTimeOffset resolvedAt, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"SaveResolution:{resolution}:{reason}");
            world.ShipmentVersion++;
            return Task.FromResult(world.ShipmentTag);
        }

        public Task<bool> UnitAllowsFractionsAsync(int variantId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Unit");
            return Task.FromResult(world.Fractions);
        }

        public Task<Quantity> GetWarehouseAvailableAsync(int variantId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Available");
            return Task.FromResult(world.Available);
        }

        public Task<long> AddShipmentAsync(long requestId, int variantId, Quantity quantity, Guid shippedByUserId, DateTimeOffset shippedAt, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("AddShipment");
            return Task.FromResult(world.NextShipmentId++);
        }

        public Task<EntityTag> SaveAsync(ReplenishmentRequest request, IReadOnlyList<ReplenishmentEvent> events, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Save:" + string.Join("+", events.Select(e => e.Type)));
            world.Version++;
            return Task.FromResult(world.Tag);
        }
    }

    private sealed class Reads(World world) : IReplenishmentReadQueries
    {
        public Task<ReplenishmentRequestDetail?> GetAsync(long requestId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Read");
            var r = world.Request!;
            return Task.FromResult<ReplenishmentRequestDetail?>(new ReplenishmentRequestDetail(
                r.Id, r.VariantId, "SKU", "Family", new StockUnitSummary(1, "ADET", "Adet", world.Fractions), true, r.Status, r.Quantity, r.InitialQuantity,
                ReplenishmentTriggerType.Sale, null, Q(1m), Q(3m), r.CreatedAt, r.CancelledAt, null, r.CancelReason,
                r.ReservedQuantity, r.ShippedQuantity, r.Remaining, r.CancelledQuantity, r.PreparedAt, null, [], false, [], world.Tag));
        }

        public Task<ReplenishmentShipmentDetail?> GetShipmentAsync(long shipmentId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("ReadShipment");
            var s = world.Shipment!;
            return Task.FromResult<ReplenishmentShipmentDetail?>(new ReplenishmentShipmentDetail(
                s.ShipmentId, s.RequestId, s.VariantId, "SKU", "Family", new StockUnitSummary(1, "ADET", "Adet", world.Fractions), s.Quantity, s.Status, Now,
                new UserSummary(User, "u"), s.ReceivedQuantity, s.DiscrepancyQuantity, null, null, null, null, null, null, world.ShipmentTag));
        }

        public Task<Application.Catalog.PagedResult<ReplenishmentShipmentDetail>> ListShipmentsAsync(ReplenishmentShipmentListQuery query, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Application.Catalog.PagedResult<ReplenishmentRequestListItem>> ListAsync(ReplenishmentListQuery query, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static ReplenishmentHandlers Handlers(World world, bool busy = false) =>
        new(busy ? new BusyRunner() : new Runner(world), new Repository(world), new Reads(world), new LedgerFake(world), new Idempotency(world), new Factory(), new Evaluator(world), new FixedClock(Now));

    private sealed class Evaluator(World world) : IStockThresholdEvaluator
    {
        public async Task EvaluateAsync(IReadOnlyCollection<int> variantIds, ThresholdTrigger trigger, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"Evaluate:{trigger.Type}:{trigger.ReferenceId}:{string.Join(",", variantIds)}");
            if (world.OnEvaluate is { } hook)
            {
                await hook(trigger);
            }
        }
    }

    private sealed class BusyRunner : ITransactionRunner
    {
        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default) =>
            throw new ServiceBusyException("busy");
    }

    private static ChangeReplenishmentQuantityCommand Change(EntityTag? ifMatch, string? quantity = "12.000") => new(User, 7, ifMatch, quantity);

    [Fact]
    public async Task Edit_reads_the_variant_unlocked_then_takes_W_then_the_request_row_then_compares_the_ETag_then_saves()
    {
        var world = new World();

        var result = await Handlers(world).ChangeQuantityAsync(Change(world.Tag), Ct);

        var done = Assert.IsType<ReplenishmentResult.Succeeded>(result);
        Assert.Equal(["GetVariantId", "LockWarehouse", "LockVariant", "LockRequest", "Unit", "Save:QuantityChanged", "Evaluate:ReplenishmentEdit:7:1", "Read", "Commit"], world.Calls);
        Assert.Equal(world.Tag, done.Detail.ETag);
        Assert.Equal(Q(12m), world.Request!.Quantity);
    }

    [Fact]
    public async Task Without_If_Match_the_answer_is_404_or_428_before_any_lock()
    {
        var world = new World();

        Assert.IsType<ReplenishmentResult.PreconditionRequired>(await Handlers(world).ChangeQuantityAsync(Change(null), Ct));
        world.Request = null;
        Assert.IsType<ReplenishmentResult.NotFound>(await Handlers(world).CancelAsync(new CancelReplenishmentRequestCommand(User, 7, null, "x"), Ct));

        Assert.Equal(["Exists", "Rollback", "Exists", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task A_stale_ETag_is_checked_under_the_lock_before_the_state_and_changes_nothing()
    {
        var world = new World { Request = Created(ReplenishmentStatus.Preparing) };
        var old = EntityTag.FromRowVersion([9]);

        Assert.IsType<ReplenishmentResult.Stale>(await Handlers(world).ChangeQuantityAsync(Change(old), Ct));
        Assert.Equal(["GetVariantId", "LockWarehouse", "LockVariant", "LockRequest", "Rollback"], world.Calls);
        Assert.False(world.Committed);

        world.Calls.Clear();
        Assert.IsType<ReplenishmentResult.Locked>(await Handlers(world).CancelAsync(new CancelReplenishmentRequestCommand(User, 7, world.Tag, "x"), Ct));
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Save", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_same_quantity_commits_without_a_save_and_keeps_the_ETag()
    {
        var world = new World();

        var done = Assert.IsType<ReplenishmentResult.Succeeded>(await Handlers(world).ChangeQuantityAsync(Change(world.Tag, "10.000"), Ct));

        Assert.Equal(["GetVariantId", "LockWarehouse", "LockVariant", "LockRequest", "Unit", "Read", "Commit"], world.Calls);
        Assert.Equal(EntityTag.FromRowVersion([1]), done.Detail.ETag);
    }

    [Fact]
    public async Task Malformed_input_is_a_400_before_the_transaction_and_a_fraction_conflict_is_409()
    {
        var world = new World();

        var bad = Assert.IsType<ReplenishmentResult.Invalid>(await Handlers(world).ChangeQuantityAsync(Change(world.Tag, "12"), Ct));
        Assert.Equal("quantity", bad.Issues.Single().Path);
        var noReason = Assert.IsType<ReplenishmentResult.Invalid>(await Handlers(world).CancelAsync(new CancelReplenishmentRequestCommand(User, 7, world.Tag, " "), Ct));
        Assert.Equal("reason", noReason.Issues.Single().Path);
        Assert.Empty(world.Calls);

        world.Fractions = false;
        Assert.IsType<ReplenishmentResult.FractionNotAllowed>(await Handlers(world).ChangeQuantityAsync(Change(world.Tag, "2.500"), Ct));
        Assert.False(world.Committed);
    }

    [Fact]
    public async Task Cancel_saves_the_cancelled_event_and_a_busy_runner_is_a_busy_result()
    {
        var world = new World();

        var done = Assert.IsType<ReplenishmentResult.Succeeded>(await Handlers(world).CancelAsync(new CancelReplenishmentRequestCommand(User, 7, world.Tag, "no longer needed"), Ct));

        Assert.Equal(["GetVariantId", "LockWarehouse", "LockRequest", "Save:Cancelled", "Read", "Commit"], world.Calls); // no unit read: a cancel has no quantity
        Assert.Equal(ReplenishmentStatus.Cancelled, done.Detail.Status);
        Assert.IsType<ReplenishmentResult.Busy>(await Handlers(world, busy: true).ChangeQuantityAsync(Change(world.Tag), Ct));
    }
}
