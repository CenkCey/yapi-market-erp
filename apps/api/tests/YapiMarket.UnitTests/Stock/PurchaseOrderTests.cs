using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;

namespace YapiMarket.UnitTests.Stock;

/// <summary>ADR-050 slice S3: the purchase order state rules, request validation, request hashes and the lock flow of create and close (fakes, no database).</summary>
public class PurchaseOrderTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 17, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid User = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Quantity Q(decimal v) => Quantity.From(v);

    // ---------- rules ----------

    [Fact]
    public void Status_wire_values_round_trip_and_are_case_sensitive()
    {
        foreach (var status in Enum.GetValues<PurchaseOrderStatus>())
        {
            Assert.True(PurchaseOrderStatuses.TryParse(PurchaseOrderStatuses.ToWire(status), out var parsed));
            Assert.Equal(status, parsed);
        }

        Assert.False(PurchaseOrderStatuses.TryParse("submitted", out _));
        Assert.False(PurchaseOrderStatuses.TryParse(null, out _));
        Assert.False(PurchaseOrderStatuses.TryParse("", out _));
    }

    [Theory]
    [InlineData(PurchaseOrderStatus.Submitted, true)]
    [InlineData(PurchaseOrderStatus.PartiallyReceived, true)]
    [InlineData(PurchaseOrderStatus.Completed, false)]
    [InlineData(PurchaseOrderStatus.ClosedShort, false)]
    [InlineData(PurchaseOrderStatus.Cancelled, false)]
    public void Only_open_orders_can_be_closed(PurchaseOrderStatus status, bool allowed)
    {
        var result = PurchaseOrderRules.RequireOpen(status);

        Assert.Equal(allowed, result.IsSuccess);
        if (!allowed) Assert.Equal(StockErrorCodes.InvalidStateTransition, result.Error.Code);
    }

    [Fact]
    public void A_close_cancels_when_nothing_was_received_and_closes_short_otherwise()
    {
        Assert.Equal(PurchaseOrderStatus.Cancelled, PurchaseOrderRules.ClosedStatus(Quantity.Zero));
        Assert.Equal(PurchaseOrderStatus.ClosedShort, PurchaseOrderRules.ClosedStatus(Q(0.001m)));
    }

    // ---------- validation ----------

    private static PurchaseOrderLineRequest Line(long id = 9001, string? quantity = "5.000", string? version = "\"AQ==\"") => new(id, quantity, version);

    private static CreatePurchaseOrderCommand Create(int? supplier = 7, IReadOnlyList<PurchaseOrderLineRequest>? lines = null, string key = "key-1") =>
        new(User, key, supplier, lines ?? [Line()]);

    private static string[] Paths(CreatePurchaseOrderCommand command) => PurchaseOrderHandlers.Validate(command).Issues.Select(i => i.Path).ToArray();

    [Fact]
    public void A_valid_command_yields_typed_lines_and_no_issue()
    {
        var (issues, lines) = PurchaseOrderHandlers.Validate(Create(lines: [Line(5), Line(6, "0.001")]));

        Assert.Empty(issues);
        Assert.Equal([5L, 6L], lines.Select(l => l.ProcurementRequestId));
        Assert.Equal(Q(0.001m), lines[1].Quantity);
    }

    [Theory]
    [InlineData(null, "supplierId")]
    [InlineData(0, "supplierId")]
    [InlineData(-3, "supplierId")]
    public void The_supplier_is_a_required_positive_integer(int? supplier, string path) => Assert.Equal([path], Paths(Create(supplier)));

    [Fact]
    public void Lines_are_required_and_limited_to_one_to_one_hundred()
    {
        Assert.Equal(["lines"], Paths(new CreatePurchaseOrderCommand(User, "k", 7, null)));
        Assert.Equal(["lines"], Paths(Create(lines: [])));
        Assert.Equal(["lines"], Paths(Create(lines: Enumerable.Range(1, 101).Select(i => Line(i)).ToArray())));
        Assert.Empty(Paths(Create(lines: Enumerable.Range(1, 100).Select(i => Line(i)).ToArray())));
    }

    [Theory]
    [InlineData(0L, "lines[0].procurementRequestId")]
    [InlineData(-1L, "lines[0].procurementRequestId")]
    [InlineData(9007199254740992L, "lines[0].procurementRequestId")]
    public void The_request_id_is_a_safe_positive_integer(long id, string path) => Assert.Equal([path], Paths(Create(lines: [Line(id)])));

    [Theory]
    [InlineData(null, "lines[0].quantity")]
    [InlineData("5", "lines[0].quantity")]
    [InlineData("5.0", "lines[0].quantity")]
    [InlineData("05.000", "lines[0].quantity")]
    [InlineData("-1.000", "lines[0].quantity")]
    [InlineData("0.000", "lines[0].quantity")]
    [InlineData("1000000000.000", "lines[0].quantity")]
    [InlineData("", "lines[0].quantity")]
    public void The_quantity_is_a_canonical_positive_quantity(string? quantity, string path) => Assert.Equal([path], Paths(Create(lines: [Line(quantity: quantity)])));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("AQ==")]
    [InlineData("W/\"AQ==\"")]
    public void The_version_is_a_required_quoted_entity_tag(string? version) => Assert.Equal(["lines[0].version"], Paths(Create(lines: [Line(version: version)])));

    [Fact]
    public void A_null_line_and_a_repeated_request_are_reported_under_their_index()
    {
        Assert.Equal(["lines[0]"], Paths(Create(lines: [null!])));
        Assert.Equal(["lines[1].procurementRequestId"], Paths(Create(lines: [Line(5), Line(5)])));
    }

    [Fact]
    public void Every_problem_of_a_line_is_reported_at_once()
    {
        var paths = Paths(Create(0, [Line(0, null, null)]));

        Assert.Equal(["supplierId", "lines[0].procurementRequestId", "lines[0].quantity", "lines[0].version"], paths);
    }

    // ---------- request hashes ----------

    private static PurchaseOrderLineInput Input(long id, decimal quantity, string version = "AQ==") =>
        new(id, Q(quantity), EntityTag.TryParse("\"" + version + "\"", out var tag) ? tag : throw new InvalidOperationException());

    [Fact]
    public void The_create_hash_ignores_the_order_of_the_lines_and_sees_every_other_difference()
    {
        var a = Input(1, 5m);
        var b = Input(2, 6m);
        var hash = RequestHash.ForPurchaseOrderCreate(7, [a, b]);

        Assert.Equal(hash, RequestHash.ForPurchaseOrderCreate(7, [b, a]));
        Assert.NotEqual(hash, RequestHash.ForPurchaseOrderCreate(8, [a, b]));
        Assert.NotEqual(hash, RequestHash.ForPurchaseOrderCreate(7, [a]));
        Assert.NotEqual(hash, RequestHash.ForPurchaseOrderCreate(7, [Input(1, 5.5m), b]));
        Assert.NotEqual(hash, RequestHash.ForPurchaseOrderCreate(7, [Input(1, 5m, "Ag=="), b]));
        Assert.NotEqual(RequestHash.ForPurchaseOrderClose(5, "x"), RequestHash.ForPurchaseOrderClose(6, "x"));
        Assert.NotEqual(RequestHash.ForPurchaseOrderClose(5, "x"), RequestHash.ForPurchaseOrderClose(5, "y"));
    }

    // ---------- handlers ----------

    private sealed class World
    {
        public List<string> Calls { get; } = [];
        public IdempotencyBeginResult Begin { get; set; } = new IdempotencyBeginResult.Proceed();
        public Dictionary<long, int> VariantOf { get; set; } = new() { [1] = 11, [2] = 12 };
        public ProcurementStatus RequestStatus { get; set; } = ProcurementStatus.PendingApproval;
        public byte RequestVersion { get; set; } = 1;
        public bool Fractions { get; set; }
        public SupplierCheck Supplier { get; set; } = SupplierCheck.Ok;
        public Dictionary<int, SupplierCheck> SupplierByVariant { get; set; } = [];
        public HashSet<int> InactiveVariants { get; set; } = [];
        public PurchaseOrderStatus OrderStatus { get; set; } = PurchaseOrderStatus.Submitted;
        public byte OrderVersion { get; set; } = 1;
        public List<PurchaseOrderLineRecord> Lines { get; set; } = [new(1, 11, Q(10m), Quantity.Zero, Quantity.Zero), new(2, 12, Q(5m), Quantity.Zero, Quantity.Zero)];
        public PurchaseOrderStatus? SavedStatus { get; set; }
        public bool Committed { get; set; }
        public EntityTag OrderTag => EntityTag.FromRowVersion([OrderVersion]);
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

    private sealed class Orders(World world) : IPurchaseOrderRepository
    {
        public Task<bool> ExistsAsync(long purchaseOrderId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Exists");
            return Task.FromResult(true);
        }

        public Task<IReadOnlyDictionary<long, int>> GetRequestVariantIdsAsync(IReadOnlyCollection<long> requestIds, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("RequestVariants");
            return Task.FromResult<IReadOnlyDictionary<long, int>>(world.VariantOf.Where(p => requestIds.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value));
        }

        public Task<IReadOnlyList<int>> GetLineVariantIdsAsync(long purchaseOrderId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LineVariants");
            return Task.FromResult<IReadOnlyList<int>>(world.Lines.Select(l => l.VariantId).Distinct().Order().ToList());
        }

        public Task LockWarehouseBalanceAsync(int variantId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"W{variantId}");
            return Task.CompletedTask;
        }

        public Task<bool> IsVariantActiveAsync(int variantId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"Active{variantId}");
            return Task.FromResult(!world.InactiveVariants.Contains(variantId));
        }

        public Task LockVariantAsync(int variantId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"V{variantId}");
            return Task.CompletedTask;
        }

        public Task<PurchaseOrderRecord?> GetForUpdateAsync(long purchaseOrderId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LockOrder");
            return Task.FromResult<PurchaseOrderRecord?>(new PurchaseOrderRecord(purchaseOrderId, 7, world.OrderStatus, world.OrderTag));
        }

        public Task<IReadOnlyList<PurchaseOrderLineRecord>> GetLinesForUpdateAsync(long purchaseOrderId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LockLines");
            return Task.FromResult<IReadOnlyList<PurchaseOrderLineRecord>>(world.Lines);
        }

        public Task<(long PurchaseOrderId, EntityTag ETag)> AddAsync(int supplierId, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("AddOrder");
            return Task.FromResult((500L, world.OrderTag));
        }

        public Task AddLinesAsync(long purchaseOrderId, IReadOnlyList<NewPurchaseOrderLine> lines, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("AddLines:" + string.Join(",", lines.Select(l => $"{l.VariantId}={l.Ordered}")));
            return Task.CompletedTask;
        }

        public Task<EntityTag> SaveClosedAsync(long purchaseOrderId, PurchaseOrderStatus status, string reason, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"SaveClosed:{PurchaseOrderStatuses.ToWire(status)}:{reason}");
            world.SavedStatus = status;
            world.OrderStatus = status;
            world.OrderVersion++;
            return Task.FromResult(world.OrderTag);
        }

        public Task<EntityTag> SaveShipmentAsync(long purchaseOrderId, string shipmentStatus, DateOnly? expectedDeliveryDate, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"SaveShipment:{shipmentStatus}:{expectedDeliveryDate:yyyy-MM-dd}");
            world.OrderVersion++;
            return Task.FromResult(world.OrderTag);
        }
    }

    private sealed class Requests(World world) : IProcurementRepository
    {
        public Task<bool> ExistsAsync(long requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<int?> GetVariantIdAsync(long requestId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task LockWarehouseBalanceAsync(int variantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ProcurementRecord?> GetForUpdateAsync(long requestId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"LockRequest{requestId}");
            return Task.FromResult<ProcurementRecord?>(new ProcurementRecord(requestId, world.VariantOf[requestId], world.RequestStatus, Q(30m), null, EntityTag.FromRowVersion([world.RequestVersion])));
        }

        public Task<bool> UnitAllowsFractionsAsync(int variantId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"Unit{variantId}");
            return Task.FromResult(world.Fractions);
        }

        public Task<SupplierCheck> CheckSupplierAsync(int variantId, int supplierId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"Supplier{variantId}");
            return Task.FromResult(world.SupplierByVariant.TryGetValue(variantId, out var check) ? check : world.Supplier);
        }

        public Task<EntityTag> SaveQuantityAsync(long requestId, Quantity oldQuantity, Quantity newQuantity, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<EntityTag> SaveSupplierAsync(long requestId, int? oldSupplierId, int? newSupplierId, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task SaveConvertedAsync(long requestId, int supplierId, Quantity ordered, long purchaseOrderId, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"Converted{requestId}={ordered}@{purchaseOrderId}");
            return Task.CompletedTask;
        }

        public Task<EntityTag> SaveRejectAsync(long requestId, string reason, Guid actorUserId, DateTimeOffset at, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Reads(World world) : IPurchaseOrderReadQueries
    {
        public Task<PurchaseOrderDetail?> GetAsync(long purchaseOrderId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Read");
            var unit = new StockUnitSummary(1, "ADET", "Adet", false);
            var lines = world.Lines.Select(l => new PurchaseOrderLineView(l.LineId, l.VariantId, "SKU", "Family", unit, l.LineId, l.Ordered, l.Received, l.Closed)).ToList();
            return Task.FromResult<PurchaseOrderDetail?>(new PurchaseOrderDetail(
                purchaseOrderId, new SupplierSummary(7, "S", "Supplier", true), world.OrderStatus, lines, Now, new UserSummary(User, "U"), null, null, null, world.OrderTag));
        }

        public Task<PagedResult<PurchaseOrderListItem>> ListAsync(PurchaseOrderListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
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
            world.Calls.Add($"Complete:{response.StatusCode}");
            return Task.CompletedTask;
        }
    }

    private sealed class Responses : IStoredResponseFactory
    {
        public StoredResponse ForPostedOpeningBalance(OpeningBalanceDetail document) => throw new NotSupportedException();

        public StoredResponse ForDocument(OpeningBalanceDetail document, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForSale(SaleDetail sale, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForStockCount(StockCountDetail count, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForReplenishment(ReplenishmentRequestDetail request, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForReplenishmentShipment(ReplenishmentShipmentDetail shipment, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForPurchaseOrder(PurchaseOrderDetail order, int statusCode) =>
            new(statusCode, "application/json", $"{{\"status\":\"{PurchaseOrderStatuses.ToWire(order.Status)}\"}}", order.ETag.ToHeaderValue());
    }

    private sealed class Evaluator(World world) : IStockThresholdEvaluator
    {
        public Task EvaluateAsync(IReadOnlyCollection<int> variantIds, ThresholdTrigger trigger, CancellationToken cancellationToken = default)
        {
            world.Calls.Add($"Evaluate:{trigger.Type}:{trigger.ReferenceId}:{string.Join(",", variantIds)}");
            return Task.CompletedTask;
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static PurchaseOrderHandlers Handlers(World world) =>
        new(new Runner(world), new Orders(world), new Requests(world), new Reads(world), new Idempotency(world), new Responses(), new Evaluator(world), new FixedClock(Now));

    private static EntityTag Tag(byte version) => EntityTag.FromRowVersion([version]);

    private static CreatePurchaseOrderCommand TwoLines(byte version = 1, string quantity1 = "10.000") =>
        Create(7, [Line(2, "5.000", Tag(version).ToHeaderValue()), Line(1, quantity1, Tag(version).ToHeaderValue())]);

    [Fact]
    public async Task Create_takes_every_W_then_every_V_in_ascending_variant_order_then_the_request_rows_then_checks_then_writes()
    {
        var world = new World();

        var result = await Handlers(world).CreateAsync(TwoLines(), Ct);

        var stored = Assert.IsType<ProcurementResult.Stored>(result);
        Assert.Equal((201, false), (stored.Response.StatusCode, stored.Replayed));
        Assert.Equal(
            ["Begin", "RequestVariants", "W11", "W12", "V11", "V12", "LockRequest1", "LockRequest2", "Active11", "Active12", "Unit11", "Unit12", "Supplier11", "Supplier12",
                "AddOrder", "Converted1=10.000@500", "Converted2=5.000@500", "AddLines:11=10.000,12=5.000", "Read", "Complete:201", "Commit"],
            world.Calls);
    }

    [Fact]
    public async Task Create_never_runs_the_evaluator()
    {
        var world = new World();

        await Handlers(world).CreateAsync(TwoLines(), Ct);

        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Evaluate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Create_replay_writes_nothing_and_takes_no_lock()
    {
        var world = new World { Begin = new IdempotencyBeginResult.Replay(new StoredResponse(201, "application/json", "{}", "\"x\"")) };

        var result = await Handlers(world).CreateAsync(TwoLines(), Ct);

        Assert.True(Assert.IsType<ProcurementResult.Stored>(result).Replayed);
        Assert.Equal(["Begin", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Create_maps_key_reuse_and_busy_without_locks()
    {
        var reused = new World { Begin = new IdempotencyBeginResult.KeyReused() };
        var busy = new World { Begin = new IdempotencyBeginResult.Busy() };

        Assert.IsType<ProcurementResult.KeyReused>(await Handlers(reused).CreateAsync(TwoLines(), Ct));
        Assert.IsType<ProcurementResult.Busy>(await Handlers(busy).CreateAsync(TwoLines(), Ct));
        Assert.Equal(["Begin", "Rollback"], reused.Calls);
    }

    [Fact]
    public async Task Create_reports_an_unknown_request_and_two_lines_of_one_variant_as_validation_problems()
    {
        var unknown = new World { VariantOf = new Dictionary<long, int> { [1] = 11 } };
        var sameVariant = new World { VariantOf = new Dictionary<long, int> { [1] = 11, [2] = 11 } };

        var a = Assert.IsType<ProcurementResult.Invalid>(await Handlers(unknown).CreateAsync(TwoLines(), Ct));
        var b = Assert.IsType<ProcurementResult.Invalid>(await Handlers(sameVariant).CreateAsync(TwoLines(), Ct));

        Assert.Equal(("lines[0].procurementRequestId", ValidationIssueCodes.UnknownRequest), (a.Issues.Single().Path, a.Issues.Single().Code));
        Assert.Equal(("lines[1].procurementRequestId", ValidationIssueCodes.Duplicate), (b.Issues.Single().Path, b.Issues.Single().Code));
        Assert.DoesNotContain("AddOrder", unknown.Calls);
        Assert.False(unknown.Committed);
    }

    [Fact]
    public async Task Create_checks_in_the_contract_order_and_writes_nothing_on_a_conflict()
    {
        var stale = new World { RequestVersion = 9 };
        var state = new World { RequestStatus = ProcurementStatus.Rejected };
        var fraction = new World { Fractions = false };
        var notMapped = new World { Supplier = SupplierCheck.NotMapped };
        var inactive = new World { Supplier = SupplierCheck.Inactive };

        Assert.IsType<ProcurementResult.Stale>(await Handlers(stale).CreateAsync(TwoLines(), Ct));
        Assert.IsType<ProcurementResult.InvalidState>(await Handlers(state).CreateAsync(TwoLines(), Ct));
        Assert.IsType<ProcurementResult.FractionNotAllowed>(await Handlers(fraction).CreateAsync(TwoLines(quantity1: "1.500"), Ct));
        Assert.IsType<ProcurementResult.SupplierNotMapped>(await Handlers(notMapped).CreateAsync(TwoLines(), Ct));
        Assert.IsType<ProcurementResult.SupplierInactive>(await Handlers(inactive).CreateAsync(TwoLines(), Ct));
        foreach (var world in new[] { stale, state, fraction, notMapped, inactive })
        {
            Assert.DoesNotContain("AddOrder", world.Calls);
            Assert.False(world.Committed);
        }

        // a stale version wins over an invalid state (first failing check)
        var both = new World { RequestVersion = 9, RequestStatus = ProcurementStatus.Rejected };
        Assert.IsType<ProcurementResult.Stale>(await Handlers(both).CreateAsync(TwoLines(), Ct));
    }


    [Fact]
    public async Task Create_refuses_an_inactive_variant_by_ascending_id_after_the_state_check_and_before_the_unit_and_supplier_checks()
    {
        var world = new World { InactiveVariants = [11, 12] };

        var result = await Handlers(world).CreateAsync(TwoLines(), Ct);

        Assert.Equal(11, Assert.IsType<ProcurementResult.VariantInactive>(result).VariantId);
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("Unit", StringComparison.Ordinal) || c.StartsWith("Supplier", StringComparison.Ordinal) || c == "AddOrder");
        Assert.False(world.Committed);
        var stale = new World { InactiveVariants = [11], RequestVersion = 9 };
        Assert.IsType<ProcurementResult.Stale>(await Handlers(stale).CreateAsync(TwoLines(), Ct)); // stale and state win
    }

    [Fact]
    public async Task Supplier_not_mapped_on_any_line_beats_supplier_inactive_on_an_earlier_line()
    {
        var world = new World { SupplierByVariant = new() { [11] = SupplierCheck.Inactive, [12] = SupplierCheck.NotMapped } };
        var onlyInactive = new World { SupplierByVariant = new() { [11] = SupplierCheck.Inactive } };

        Assert.IsType<ProcurementResult.SupplierNotMapped>(await Handlers(world).CreateAsync(TwoLines(), Ct));
        Assert.IsType<ProcurementResult.SupplierInactive>(await Handlers(onlyInactive).CreateAsync(TwoLines(), Ct));
        Assert.DoesNotContain("AddOrder", world.Calls);
        Assert.DoesNotContain("AddOrder", onlyInactive.Calls);
    }
    [Fact]
    public async Task Create_rechecks_the_supplier_mapping_after_the_variant_lock()
    {
        var world = new World();

        await Handlers(world).CreateAsync(TwoLines(), Ct);

        Assert.True(world.Calls.IndexOf("V12") < world.Calls.IndexOf("Supplier11"), "the mapping is checked while V(v) of every variant is held");
    }

    [Fact]
    public async Task Create_with_a_busy_runner_is_503_not_an_exception()
    {
        var handlers = new PurchaseOrderHandlers(
            new BusyRunner(), new Orders(new World()), new Requests(new World()), new Reads(new World()), new Idempotency(new World()), new Responses(),
            new Evaluator(new World()), new FixedClock(Now));

        Assert.IsType<ProcurementResult.Busy>(await handlers.CreateAsync(TwoLines(), Ct));
    }

    private sealed class BusyRunner : ITransactionRunner
    {
        public Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default) => throw new ServiceBusyException("busy");
    }

    private static ClosePurchaseOrderCommand Close(EntityTag? ifMatch, string? reason = " Supplier stopped ") => new(User, 500, ifMatch, "key-c", reason);

    [Fact]
    public async Task Close_locks_the_header_first_then_W_then_V_then_the_lines_and_evaluates_after_the_save()
    {
        var world = new World();

        var result = await Handlers(world).CloseAsync(Close(Tag(1)), Ct);

        Assert.Equal(200, Assert.IsType<ProcurementResult.Stored>(result).Response.StatusCode);
        Assert.Equal(
            ["LockOrder", "Begin", "LineVariants", "W11", "W12", "V11", "V12", "LockLines", "SaveClosed:CANCELLED:Supplier stopped",
                "Evaluate:PoClose:500:11,12", "Read", "Complete:200", "Commit"],
            world.Calls);
        Assert.Equal(PurchaseOrderStatus.Cancelled, world.SavedStatus);
    }

    [Fact]
    public async Task Close_after_a_partial_receipt_is_CLOSED_SHORT()
    {
        var world = new World
        {
            OrderStatus = PurchaseOrderStatus.PartiallyReceived,
            Lines = [new(1, 11, Q(10m), Q(4m), Quantity.Zero), new(2, 12, Q(5m), Quantity.Zero, Quantity.Zero)],
        };

        await Handlers(world).CloseAsync(Close(Tag(1)), Ct);

        Assert.Equal(PurchaseOrderStatus.ClosedShort, world.SavedStatus);
    }

    [Fact]
    public async Task Close_answers_404_and_428_without_a_lock_and_409_on_stale_and_final_orders()
    {
        var missing = new World();
        Assert.IsType<ProcurementResult.PreconditionRequired>(await Handlers(missing).CloseAsync(Close(null), Ct));
        Assert.Equal(["Exists", "Rollback"], missing.Calls);

        var stale = new World { OrderVersion = 9 };
        Assert.IsType<ProcurementResult.Stale>(await Handlers(stale).CloseAsync(Close(Tag(1)), Ct));

        var final = new World { OrderStatus = PurchaseOrderStatus.Cancelled };
        Assert.IsType<ProcurementResult.InvalidState>(await Handlers(final).CloseAsync(Close(Tag(1)), Ct));
        Assert.DoesNotContain(final.Calls, c => c.StartsWith("SaveClosed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Close_needs_a_reason(string? reason)
    {
        var world = new World();

        var result = await Handlers(world).CloseAsync(Close(Tag(1), reason), Ct);

        Assert.Equal("reason", Assert.IsType<ProcurementResult.Invalid>(result).Issues.Single().Path);
        Assert.Empty(world.Calls);
    }

    // ---------- shipment (S5a) ----------

    private static SetPurchaseOrderShipmentCommand Ship(EntityTag? ifMatch, string? status = "IN_TRANSIT", string? date = "2026-12-01") => new(User, 500, ifMatch, status, date);

    private static readonly DateOnly Today = new(2026, 11, 17);

    [Theory]
    [InlineData(PurchaseOrderStatus.Submitted, true)]
    [InlineData(PurchaseOrderStatus.PartiallyReceived, true)]
    [InlineData(PurchaseOrderStatus.Completed, false)]
    [InlineData(PurchaseOrderStatus.ClosedShort, false)]
    [InlineData(PurchaseOrderStatus.Cancelled, false)]
    public void Only_open_orders_take_a_shipment_edit(PurchaseOrderStatus status, bool allowed)
    {
        var result = PurchaseOrderRules.RequireShipmentEditable(status);

        Assert.Equal(allowed, result.IsSuccess);
        if (!allowed) Assert.Equal(StockErrorCodes.InvalidStateTransition, result.Error.Code);
    }

    [Theory]
    [InlineData(null, "2026-12-01", "shipmentStatus")]
    [InlineData("DELIVERED", "2026-12-01", "shipmentStatus")]
    [InlineData("in_transit", null, "shipmentStatus")]
    [InlineData("IN_TRANSIT", "2026-13-01", "expectedDeliveryDate")]
    [InlineData("IN_TRANSIT", "2026-12-1", "expectedDeliveryDate")]
    [InlineData("IN_TRANSIT", "", "expectedDeliveryDate")]
    [InlineData("IN_TRANSIT", "2027-11-18", "expectedDeliveryDate")]
    [InlineData("IN_TRANSIT", "2025-11-16", "expectedDeliveryDate")]
    public void Shipment_input_is_validated_under_the_contract_keys(string? status, string? date, string path) =>
        Assert.Equal([path], PurchaseOrderHandlers.ValidateShipment(Ship(null, status, date), Today).Issues.Select(i => i.Path));

    [Theory]
    [InlineData("2027-11-17")]
    [InlineData("2025-11-17")]
    [InlineData("2026-11-17")]
    [InlineData(null)]
    public void Shipment_dates_within_a_year_of_today_and_null_are_accepted(string? date) =>
        Assert.Empty(PurchaseOrderHandlers.ValidateShipment(Ship(null, "AWAITING_SHIPMENT", date), Today).Issues);

    [Fact]
    public async Task Shipment_edit_locks_only_the_header_checks_then_saves_and_reads_back_without_stock_effects()
    {
        var world = new World();

        var result = await Handlers(world).SetShipmentAsync(Ship(Tag(1)), Ct);

        Assert.Equal(200, Assert.IsType<ProcurementResult.Stored>(result).Response.StatusCode);
        Assert.Equal(["LockOrder", "SaveShipment:IN_TRANSIT:2026-12-01", "Read", "Commit"], world.Calls);
    }

    [Fact]
    public async Task Shipment_edit_answers_404_428_stale_and_invalid_state_and_writes_nothing()
    {
        var missing = new World();
        Assert.IsType<ProcurementResult.PreconditionRequired>(await Handlers(missing).SetShipmentAsync(Ship(null), Ct));
        Assert.Equal(["Exists", "Rollback"], missing.Calls);

        var stale = new World { OrderVersion = 9 };
        Assert.IsType<ProcurementResult.Stale>(await Handlers(stale).SetShipmentAsync(Ship(Tag(1)), Ct));

        var final = new World { OrderStatus = PurchaseOrderStatus.ClosedShort };
        Assert.IsType<ProcurementResult.InvalidState>(await Handlers(final).SetShipmentAsync(Ship(Tag(1)), Ct));

        var both = new World { OrderVersion = 9, OrderStatus = PurchaseOrderStatus.Cancelled };
        Assert.IsType<ProcurementResult.Stale>(await Handlers(both).SetShipmentAsync(Ship(Tag(1)), Ct)); // stale wins
        foreach (var w in new[] { stale, final, both }) Assert.DoesNotContain(w.Calls, c => c.StartsWith("SaveShipment", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Shipment_edit_with_invalid_input_takes_no_lock()
    {
        var world = new World();

        var result = await Handlers(world).SetShipmentAsync(Ship(Tag(1), "NOPE"), Ct);

        Assert.IsType<ProcurementResult.Invalid>(result);
        Assert.Empty(world.Calls);
    }

    [Fact]
    public async Task Close_replay_writes_nothing_whatever_the_ETag_is_now()
    {
        var world = new World { OrderVersion = 9, Begin = new IdempotencyBeginResult.Replay(new StoredResponse(200, "application/json", "{}", "\"x\"")) };

        var result = await Handlers(world).CloseAsync(Close(Tag(1)), Ct);

        Assert.True(Assert.IsType<ProcurementResult.Stored>(result).Replayed);
        Assert.DoesNotContain(world.Calls, c => c.StartsWith("SaveClosed", StringComparison.Ordinal));
    }
}
