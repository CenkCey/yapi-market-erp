using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using static YapiMarket.UnitTests.Stock.StockTestData;

namespace YapiMarket.UnitTests.Stock;

/// <summary>
/// Handler tests with recording fakes (S3-C): the exact check order of the post (404, 428, idempotency, STALE_VERSION, state, ledger), the call
/// sequence, commit versus rollback, ledger result mapping, busy mapping and the re-entrancy of the transaction delegate. Everything runs against
/// in-memory fakes; the real transaction, locks and SQL are covered by the LocalDB tests.
/// </summary>
public class OpeningBalanceHandlerTests
{
    private const long DocId = 501;
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private sealed class TransientTestException : Exception;

    /// <summary>The fake "database" plus the shared call log; every fake appends to <see cref="Calls"/>.</summary>
    private sealed class World
    {
        public List<string> Calls { get; } = [];
        public OpeningBalanceStatus Status { get; set; } = OpeningBalanceStatus.Draft;
        public bool DocumentExists { get; set; } = true;
        public int Version { get; set; } = 1;
        public IdempotencyBeginResult Begin { get; set; } = new IdempotencyBeginResult.Proceed();
        public LedgerPostResult? Ledger { get; set; }
        public bool ThrowTransientOnFirstLedgerCall { get; set; }
        public bool ThrowBusy { get; set; }
        public string? ReadETagOverride { get; set; }
        public OpeningBalance? Current { get; set; }
        public IdempotencyScope? BeginScope { get; set; }
        public string? BeginHash { get; set; }
        public List<StoredResponse> Completed { get; } = [];
        public int LedgerCalls { get; set; }

        /// <summary>The COMMITTED unit rules read under the variant lock at post time; null = same as <c>Fractions</c>.</summary>
        public IReadOnlyDictionary<int, bool>? CommittedFractions { get; set; }

        public EntityTag ETag => Tag(Version);

        public static EntityTag Tag(int version) =>
            EntityTag.TryParse($"\"v{version}\"", out var tag) ? tag : throw new InvalidOperationException();

        public OpeningBalanceHandlers Handlers() => new(
            new Runner(this), new Repository(this), new Rules(this), new LedgerFake(this), new Idempotency(this), new Reads(this),
            new Factory(this), new Threshold(this), new FixedClock());

        public OpeningBalance Load()
        {
            var created = OpeningBalance.CreateDraft(
                [new OpeningLineInput(10042, StockLocationCode.Warehouse, Q("5.000")), new OpeningLineInput(10120, StockLocationCode.ShelfArea, Q("1.500"))],
                Fractions, User, Now);
            var document = created.Value;
            Persist(document);
            if (Status == OpeningBalanceStatus.Posted)
            {
                Assert.True(document.Post(User, Now).IsSuccess);
            }
            else if (Status == OpeningBalanceStatus.Cancelled)
            {
                Assert.True(document.Cancel(User, Now).IsSuccess);
            }

            return document;
        }

        public static void Persist(OpeningBalance document)
        {
            document.Id = DocId;
            long next = 7000;
            foreach (var line in document.Lines)
            {
                line.Id = ++next;
            }
        }
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Runner(World world) : ITransactionRunner
    {
        public async Task<T> ExecuteAsync<T>(Func<CancellationToken, Task<TransactionOutcome<T>>> work, CancellationToken cancellationToken = default)
        {
            if (world.ThrowBusy)
            {
                throw new ServiceBusyException("busy");
            }

            for (var attempt = 1; ; attempt++)
            {
                TransactionOutcome<T> outcome;
                try
                {
                    outcome = await work(cancellationToken);
                }
                catch (TransientTestException) when (attempt == 1)
                {
                    world.Calls.Add("Retry"); // like a deadlock victim: the whole delegate runs again from the start
                    continue;
                }

                world.Calls.Add(outcome.Commit ? "Commit" : "Rollback");
                return outcome.Result;
            }
        }
    }

    private sealed class Repository(World world) : IOpeningBalanceRepository
    {
        public Task<EntityTag> AddAsync(OpeningBalance document, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Add");
            World.Persist(document);
            world.Current = document;
            world.Version = 1;
            return Task.FromResult(world.ETag);
        }

        public Task<bool> ExistsAsync(long openingBalanceId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Exists");
            return Task.FromResult(world.DocumentExists && openingBalanceId == DocId);
        }

        public Task<VersionedOpeningBalance?> GetForUpdateAsync(long openingBalanceId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("GetForUpdate");
            if (!world.DocumentExists || openingBalanceId != DocId)
            {
                return Task.FromResult<VersionedOpeningBalance?>(null);
            }

            var document = world.Load(); // a fresh instance per call, like a cleared change tracker
            world.Current = document;
            return Task.FromResult<VersionedOpeningBalance?>(new VersionedOpeningBalance(document, world.ETag));
        }

        public Task<EntityTag> SaveAsync(OpeningBalance document, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Save");
            world.Current = document;
            world.Version++;
            return Task.FromResult(world.ETag);
        }
    }

    private sealed class Rules(World world) : IVariantQuantityRules
    {
        public Task<IReadOnlyDictionary<int, bool>> LockAndGetAllowsFractionalAsync(IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("LockVariants");
            var rules = world.CommittedFractions ?? Fractions;
            return Task.FromResult<IReadOnlyDictionary<int, bool>>(rules.Where(p => variantIds.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value));
        }

        public Task<IReadOnlyDictionary<int, bool>> GetAllowsFractionalAsync(IReadOnlyCollection<int> variantIds, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<int, bool>>(Fractions.Where(p => variantIds.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value));
    }

    private sealed class LedgerFake(World world) : IStockLedger
    {
        public Task<bool> ReserveAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> ReleaseAsync(int variantId, Quantity quantity, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<LedgerPostResult> PostAsync(IReadOnlyList<StockMovement> movements, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Ledger");
            world.LedgerCalls++;
            if (world.ThrowTransientOnFirstLedgerCall && world.LedgerCalls == 1)
            {
                throw new TransientTestException();
            }

            return Task.FromResult(world.Ledger ?? new LedgerPostResult.Posted(movements.Select((_, i) => (long)(9000 + i)).ToList()));
        }
    }

    private sealed class Idempotency(World world) : IIdempotencyStore
    {
        public Task<IdempotencyBeginResult> BeginAsync(IdempotencyScope scope, string requestHash, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Begin");
            world.BeginScope = scope;
            world.BeginHash = requestHash;
            return Task.FromResult(world.Begin);
        }

        public Task CompleteAsync(IdempotencyScope scope, string requestHash, StoredResponse response, DateTimeOffset createdAt, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Complete");
            world.Completed.Add(response);
            return Task.CompletedTask;
        }
    }

    private sealed class Reads(World world) : IStockReadQueries
    {
        public Task<OpeningBalanceDetail?> GetOpeningBalanceAsync(long openingBalanceId, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Read");
            var d = world.Current!;
            var etag = world.ReadETagOverride is { } text && EntityTag.TryParse(text, out var forced) ? forced : world.ETag;
            return Task.FromResult<OpeningBalanceDetail?>(new OpeningBalanceDetail(
                d.Id, d.Status,
                d.Lines.Select(l => new OpeningBalanceLineView(l.Id, l.VariantId, "SKU", "Family", new StockUnitSummary(1, "PCS", "Adet", false), true, l.Location, l.Quantity)).ToList(),
                Now, new UserSummary(User, "U"), d.PostedAt, d.PostedByUserId is { } p ? new UserSummary(p, "U") : null,
                d.CancelledAt, d.CancelledByUserId is { } c ? new UserSummary(c, "U") : null, etag));
        }

        public Task<PagedResult<StockBalanceItem>> GetBalancesAsync(StockBalanceQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<StockMovementPage> GetMovementsAsync(StockMovementQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<VariantStock?> GetVariantStockAsync(int variantId, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<PagedResult<OpeningBalanceListItem>> ListOpeningBalancesAsync(OpeningBalanceListQuery query, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class Factory(World world) : IStoredResponseFactory
    {
        public StoredResponse ForPostedOpeningBalance(OpeningBalanceDetail document)
        {
            world.Calls.Add("Factory");
            return new StoredResponse(200, "application/json", $"{{\"openingBalanceId\":{document.OpeningBalanceId},\"status\":\"{document.Status}\"}}", document.ETag.ToHeaderValue());
        }

        public StoredResponse ForSale(SaleDetail sale, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForStockCount(StockCountDetail count, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForReplenishment(ReplenishmentRequestDetail request, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForReplenishmentShipment(ReplenishmentShipmentDetail shipment, int statusCode) => throw new NotSupportedException();

        public StoredResponse ForPurchaseOrder(PurchaseOrderDetail order, int statusCode) => throw new NotSupportedException();
    }

    private sealed class Threshold(World world) : IStockThresholdEvaluator
    {
        public Task EvaluateAsync(IReadOnlyCollection<int> variantIds, ThresholdTrigger trigger, CancellationToken cancellationToken = default)
        {
            world.Calls.Add("Threshold");
            return Task.CompletedTask;
        }
    }

    private static PostOpeningBalanceCommand Post(EntityTag? ifMatch, string key = "key-1") => new(User, DocId, ifMatch, key);

    private static readonly string[] WriteCalls = ["Ledger", "Save", "Complete"];

    private static void AssertNone(World world, params string[] calls)
    {
        foreach (var call in calls)
        {
            Assert.DoesNotContain(call, world.Calls);
        }
    }

    // ---------- post: precedence pairs ----------

    [Fact]
    public async Task Post_unknown_document_is_404_before_the_missing_if_match_is_looked_at()
    {
        var world = new World { DocumentExists = false };

        var result = await world.Handlers().PostAsync(Post(ifMatch: null), Ct);

        Assert.IsType<OpeningBalanceResult.NotFound>(result);
        Assert.Equal(["Exists", "Rollback"], world.Calls); // no document lock, no Begin
    }

    [Fact]
    public async Task Post_unknown_document_with_if_match_is_404_after_the_locking_read()
    {
        var world = new World { DocumentExists = false };

        var result = await world.Handlers().PostAsync(Post(World.Tag(1)), Ct);

        Assert.IsType<OpeningBalanceResult.NotFound>(result);
        Assert.Equal(["GetForUpdate", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Without_if_match_post_cancel_and_replace_never_take_the_document_lock()
    {
        var lines = new[] { new OpeningLineRequest(10042, "WAREHOUSE", "2.000") };
        foreach (var exists in new[] { true, false })
        {
            var expected = new[] { "Exists", "Rollback" };
            var p = new World { DocumentExists = exists };
            var c = new World { DocumentExists = exists };
            var r = new World { DocumentExists = exists };

            var post = await p.Handlers().PostAsync(Post(ifMatch: null), Ct);
            var cancel = await c.Handlers().CancelAsync(new CancelOpeningBalanceCommand(User, DocId, null), Ct);
            var replace = await r.Handlers().ReplaceLinesAsync(new ReplaceOpeningBalanceLinesCommand(User, DocId, null, lines), Ct);

            foreach (var result in new[] { post, cancel, replace })
            {
                if (exists) Assert.IsType<OpeningBalanceResult.PreconditionRequired>(result);
                else Assert.IsType<OpeningBalanceResult.NotFound>(result);
            }

            foreach (var world in new[] { p, c, r })
            {
                Assert.Equal(expected, world.Calls);
            }
        }
    }

    [Fact]
    public async Task Post_missing_if_match_is_428_even_when_the_key_would_replay()
    {
        var world = new World { Begin = new IdempotencyBeginResult.Replay(new StoredResponse(200, "application/json", "{}", "\"v9\"")) };

        var result = await world.Handlers().PostAsync(Post(ifMatch: null), Ct);

        Assert.IsType<OpeningBalanceResult.PreconditionRequired>(result);
        Assert.Equal(["Exists", "Rollback"], world.Calls); // idempotency never consulted, no document lock
    }

    [Fact]
    public async Task Post_replay_beats_a_stale_if_match_and_writes_nothing()
    {
        var stored = new StoredResponse(200, "application/json; charset=utf-8", "{\"openingBalanceId\":501,\"x\":\"ç\"}", "\"v7\"");
        var world = new World { Status = OpeningBalanceStatus.Posted, Version = 2, Begin = new IdempotencyBeginResult.Replay(stored) };

        var result = await world.Handlers().PostAsync(Post(World.Tag(1)), Ct); // outdated If-Match of a committed post

        var posted = Assert.IsType<OpeningBalanceResult.Posted>(result);
        Assert.True(posted.Replayed);
        Assert.Same(stored, posted.Response); // status, content type, body and ETag unchanged
        Assert.Equal(["GetForUpdate", "Begin", "Rollback"], world.Calls);
        AssertNone(world, WriteCalls);
    }

    [Theory]
    [InlineData("reused")]
    [InlineData("busy")]
    public async Task Post_key_reused_and_busy_beat_a_stale_if_match(string kind)
    {
        var world = new World { Version = 2, Begin = kind == "reused" ? new IdempotencyBeginResult.KeyReused() : new IdempotencyBeginResult.Busy() };

        var result = await world.Handlers().PostAsync(Post(World.Tag(1)), Ct);

        if (kind == "reused") Assert.IsType<OpeningBalanceResult.KeyReused>(result);
        else Assert.IsType<OpeningBalanceResult.Busy>(result);
        Assert.Equal(["GetForUpdate", "Begin", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Post_stale_if_match_beats_a_document_that_is_no_longer_a_draft()
    {
        var world = new World { Status = OpeningBalanceStatus.Posted, Version = 3 };

        var result = await world.Handlers().PostAsync(Post(World.Tag(1)), Ct);

        Assert.IsType<OpeningBalanceResult.Stale>(result);
        Assert.Equal(["GetForUpdate", "Begin", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Post_invalid_state_beats_an_existing_opening_balance_and_never_reaches_the_ledger()
    {
        var world = new World { Status = OpeningBalanceStatus.Cancelled, Ledger = new LedgerPostResult.OpeningAlreadyExists(10042, StockLocationCode.Warehouse) };

        var result = await world.Handlers().PostAsync(Post(world.ETag), Ct);

        Assert.IsType<OpeningBalanceResult.InvalidState>(result);
        AssertNone(world, WriteCalls);
        Assert.Equal(["GetForUpdate", "Begin", "Rollback"], world.Calls);
    }

    // ---------- post: fraction re-check under the variant lock (ADR-047 amendment, L5) ----------

    [Fact]
    public async Task Post_fractional_line_on_a_unit_that_no_longer_allows_fractions_is_409_before_the_ledger_and_rolls_back()
    {
        // line 10120 SHELF_AREA 1.500 was valid at draft time; the committed unit now says integral only
        var world = new World { CommittedFractions = new Dictionary<int, bool> { [10042] = false, [10120] = false }, Ledger = new LedgerPostResult.OpeningAlreadyExists(10042, StockLocationCode.Warehouse) };

        var result = await world.Handlers().PostAsync(Post(world.ETag), Ct);

        var refused = Assert.IsType<OpeningBalanceResult.FractionNotAllowed>(result);
        Assert.Equal(10120, refused.VariantId);
        AssertNone(world, WriteCalls); // beats OPENING_BALANCE_EXISTS: the ledger is never reached
        Assert.Equal(["GetForUpdate", "Begin", "LockVariants", "Rollback"], world.Calls);
    }

    [Fact]
    public async Task Post_integral_lines_pass_the_fraction_recheck_even_when_the_unit_is_integral()
    {
        var world = new World { CommittedFractions = new Dictionary<int, bool> { [10042] = false, [10120] = true } };

        Assert.IsType<OpeningBalanceResult.Posted>(await world.Handlers().PostAsync(Post(world.ETag), Ct));
    }

    [Fact]
    public async Task Post_skips_a_variant_missing_from_the_locked_read_and_leaves_the_decision_to_the_ledger()
    {
        var world = new World { CommittedFractions = new Dictionary<int, bool>(), Ledger = new LedgerPostResult.Invalid(new DomainError("BALANCE_INVARIANT_VIOLATION", "no WAREHOUSE row")) };

        var result = await world.Handlers().PostAsync(Post(world.ETag), Ct);

        Assert.IsType<OpeningBalanceResult.Defect>(result); // rolled back, never FractionNotAllowed or a partial write
        Assert.Equal(["GetForUpdate", "Begin", "LockVariants", "Ledger", "Rollback"], world.Calls);
    }

    // ---------- post: success, sequence, commit ----------

    [Fact]
    public async Task Post_success_runs_the_exact_sequence_completes_once_and_commits()
    {
        var world = new World();

        var result = await world.Handlers().PostAsync(Post(world.ETag), Ct);

        var posted = Assert.IsType<OpeningBalanceResult.Posted>(result);
        Assert.False(posted.Replayed);
        Assert.Equal(["GetForUpdate", "Begin", "LockVariants", "Ledger", "Threshold", "Save", "Read", "Factory", "Complete", "Commit"], world.Calls);
        var stored = Assert.Single(world.Completed);
        Assert.Same(stored, posted.Response);
        Assert.Equal("\"v2\"", stored.ETag); // the NEW ETag of the saved document
        Assert.Contains("\"status\":\"Posted\"", stored.Body);
    }

    [Fact]
    public async Task Post_scope_is_user_operation_key_and_the_hash_ignores_if_match()
    {
        var first = new World();
        await first.Handlers().PostAsync(Post(first.ETag, key: "abc"), Ct);
        var second = new World { Version = 5 };
        await second.Handlers().PostAsync(Post(second.ETag, key: "abc"), Ct);

        Assert.Equal(new IdempotencyScope(User, "postOpeningBalance", "abc"), first.BeginScope);
        Assert.Equal(RequestHash.ForOpeningBalanceAction("postOpeningBalance", DocId), first.BeginHash);
        Assert.Equal(first.BeginHash, second.BeginHash); // different If-Match, same hash
    }

    // ---------- post: ledger mapping ----------

    [Fact]
    public async Task Ledger_opening_exists_is_409_data_and_rolls_back_without_save_or_complete()
    {
        var world = new World { Ledger = new LedgerPostResult.OpeningAlreadyExists(10120, StockLocationCode.ShelfArea) };

        var result = await world.Handlers().PostAsync(Post(world.ETag), Ct);

        var exists = Assert.IsType<OpeningBalanceResult.OpeningExists>(result);
        Assert.Equal((10120, StockLocationCode.ShelfArea), (exists.VariantId, exists.Location));
        Assert.Equal(["GetForUpdate", "Begin", "LockVariants", "Ledger", "Rollback"], world.Calls);
        Assert.Equal([new OpeningConflict(10120, StockLocationCode.ShelfArea)], exists.Conflicts); // a single detection still yields one entry
    }

    [Fact]
    public async Task Ledger_opening_exists_with_several_conflicts_passes_all_of_them_in_order()
    {
        OpeningConflict[] all = [new(10120, StockLocationCode.ShelfArea), new(10042, StockLocationCode.Warehouse), new(10042, StockLocationCode.ShelfArea)];
        var world = new World { Ledger = new LedgerPostResult.OpeningAlreadyExists(all[0].VariantId, all[0].Location, all) };

        var exists = Assert.IsType<OpeningBalanceResult.OpeningExists>(await world.Handlers().PostAsync(Post(world.ETag), Ct));

        Assert.Equal((10120, StockLocationCode.ShelfArea), (exists.VariantId, exists.Location));
        Assert.Equal(all, exists.Conflicts);
    }

    [Fact]
    public async Task Ledger_insufficient_stock_and_invalid_are_defects_that_roll_back_and_never_complete()
    {
        foreach (LedgerPostResult ledger in new LedgerPostResult[]
                 {
                     new LedgerPostResult.InsufficientStock(10042, StockLocationCode.Warehouse, Q("1.000")),
                     new LedgerPostResult.Invalid(new DomainError(StockErrorCodes.QuantityOverflow, "x")),
                 })
        {
            var world = new World { Ledger = ledger };

            var result = await world.Handlers().PostAsync(Post(world.ETag), Ct);

            Assert.IsType<OpeningBalanceResult.Defect>(result);
            Assert.Equal(["GetForUpdate", "Begin", "LockVariants", "Ledger", "Rollback"], world.Calls);
            Assert.Empty(world.Completed);
        }
    }

    [Fact]
    public async Task A_read_back_etag_that_differs_from_the_saved_one_is_a_defect_and_is_not_stored()
    {
        var world = new World { ReadETagOverride = "\"other\"" };

        var result = await world.Handlers().PostAsync(Post(world.ETag), Ct);

        Assert.IsType<OpeningBalanceResult.Defect>(result);
        Assert.Equal(["GetForUpdate", "Begin", "LockVariants", "Ledger", "Threshold", "Save", "Read", "Rollback"], world.Calls);
        Assert.Empty(world.Completed);
    }

    // ---------- busy, re-entrancy ----------

    [Fact]
    public async Task A_service_busy_exception_from_the_runner_is_the_same_busy_result_for_all_four_writes()
    {
        var world = new World { ThrowBusy = true };
        var h = world.Handlers();
        var lines = new[] { new OpeningLineRequest(10042, "WAREHOUSE", "1.000") };

        Assert.IsType<OpeningBalanceResult.Busy>(await h.CreateAsync(new CreateOpeningBalanceCommand(User, lines), Ct));
        Assert.IsType<OpeningBalanceResult.Busy>(await h.ReplaceLinesAsync(new ReplaceOpeningBalanceLinesCommand(User, DocId, World.Tag(1), lines), Ct));
        Assert.IsType<OpeningBalanceResult.Busy>(await h.PostAsync(Post(World.Tag(1)), Ct));
        Assert.IsType<OpeningBalanceResult.Busy>(await h.CancelAsync(new CancelOpeningBalanceCommand(User, DocId, World.Tag(1)), Ct));
    }

    [Fact]
    public async Task The_delegate_is_re_entrant_a_failed_first_attempt_leaks_nothing_into_the_second()
    {
        var world = new World { ThrowTransientOnFirstLedgerCall = true };

        var result = await world.Handlers().PostAsync(Post(world.ETag), Ct);

        var posted = Assert.IsType<OpeningBalanceResult.Posted>(result); // not InvalidState: the first attempt's Post() was on a discarded instance
        Assert.False(posted.Replayed);
        Assert.Equal(
            ["GetForUpdate", "Begin", "LockVariants", "Ledger", "Retry", "GetForUpdate", "Begin", "LockVariants", "Ledger", "Threshold", "Save", "Read", "Factory", "Complete", "Commit"],
            world.Calls);
        Assert.Single(world.Completed); // Complete exactly once
        Assert.Equal(1, world.Calls.Count(c => c == "Save"));
    }

    // ---------- cancel ----------

    [Fact]
    public async Task Cancel_order_is_404_then_428_then_stale_then_invalid_state_and_never_touches_ledger_or_idempotency()
    {
        var missing = new World { DocumentExists = false };
        Assert.IsType<OpeningBalanceResult.NotFound>(await missing.Handlers().CancelAsync(new CancelOpeningBalanceCommand(User, DocId, null), Ct));

        var noTag = new World();
        Assert.IsType<OpeningBalanceResult.PreconditionRequired>(await noTag.Handlers().CancelAsync(new CancelOpeningBalanceCommand(User, DocId, null), Ct));

        var stale = new World { Status = OpeningBalanceStatus.Cancelled, Version = 4 };
        Assert.IsType<OpeningBalanceResult.Stale>(await stale.Handlers().CancelAsync(new CancelOpeningBalanceCommand(User, DocId, World.Tag(1)), Ct));

        var finalState = new World { Status = OpeningBalanceStatus.Posted };
        Assert.IsType<OpeningBalanceResult.InvalidState>(await finalState.Handlers().CancelAsync(new CancelOpeningBalanceCommand(User, DocId, finalState.ETag), Ct));

        foreach (var world in new[] { missing, noTag, stale, finalState })
        {
            AssertNone(world, "Begin", "LockVariants", "Ledger", "Save", "Complete", "Commit");
            Assert.Equal("Rollback", world.Calls[^1]);
        }
    }

    [Fact]
    public async Task Cancel_success_saves_reads_back_with_the_new_etag_and_commits()
    {
        var world = new World();

        var result = await world.Handlers().CancelAsync(new CancelOpeningBalanceCommand(User, DocId, world.ETag), Ct);

        var ok = Assert.IsType<OpeningBalanceResult.Succeeded>(result);
        Assert.Equal(OpeningBalanceStatus.Cancelled, ok.Detail.Status);
        Assert.Equal("\"v2\"", ok.Detail.ETag.ToHeaderValue());
        Assert.Equal(["GetForUpdate", "Save", "Read", "Commit"], world.Calls);
    }

    // ---------- replace ----------

    [Fact]
    public async Task Replace_invalid_lines_are_400_before_the_document_is_even_loaded()
    {
        var world = new World { DocumentExists = false };
        var lines = new[] { new OpeningLineRequest(99999, "WAREHOUSE", "1.000") };

        var result = await world.Handlers().ReplaceLinesAsync(new ReplaceOpeningBalanceLinesCommand(User, DocId, null, lines), Ct);

        var invalid = Assert.IsType<OpeningBalanceResult.Invalid>(result);
        Assert.Contains(invalid.Issues, i => i.Path == "lines[0].variantId");
        Assert.Empty(world.Calls); // not 404, not 428, no transaction
    }

    [Fact]
    public async Task Replace_order_is_404_then_428_then_stale_then_invalid_state()
    {
        var lines = new[] { new OpeningLineRequest(10042, "WAREHOUSE", "2.000") };
        ReplaceOpeningBalanceLinesCommand Cmd(EntityTag? tag) => new(User, DocId, tag, lines);

        var missing = new World { DocumentExists = false };
        Assert.IsType<OpeningBalanceResult.NotFound>(await missing.Handlers().ReplaceLinesAsync(Cmd(null), Ct));
        var noTag = new World();
        Assert.IsType<OpeningBalanceResult.PreconditionRequired>(await noTag.Handlers().ReplaceLinesAsync(Cmd(null), Ct));
        var stale = new World { Status = OpeningBalanceStatus.Posted, Version = 3 };
        Assert.IsType<OpeningBalanceResult.Stale>(await stale.Handlers().ReplaceLinesAsync(Cmd(World.Tag(1)), Ct));
        var posted = new World { Status = OpeningBalanceStatus.Posted };
        Assert.IsType<OpeningBalanceResult.InvalidState>(await posted.Handlers().ReplaceLinesAsync(Cmd(posted.ETag), Ct));

        foreach (var world in new[] { missing, noTag, stale, posted })
        {
            AssertNone(world, "Begin", "LockVariants", "Ledger", "Save", "Complete", "Commit");
        }
    }

    [Fact]
    public async Task Replace_success_changes_the_etag_calls_no_ledger_and_commits()
    {
        var world = new World();
        var lines = new[] { new OpeningLineRequest(10042, "WAREHOUSE", "2.000") };

        var result = await world.Handlers().ReplaceLinesAsync(new ReplaceOpeningBalanceLinesCommand(User, DocId, world.ETag, lines), Ct);

        var ok = Assert.IsType<OpeningBalanceResult.Succeeded>(result);
        Assert.NotEqual(World.Tag(1), ok.Detail.ETag);
        Assert.Single(ok.Detail.Lines);
        Assert.Equal(["GetForUpdate", "Save", "Read", "Commit"], world.Calls);
    }

    // ---------- create ----------

    [Fact]
    public async Task Create_stores_reads_back_and_commits()
    {
        var world = new World();
        var lines = new[] { new OpeningLineRequest(10042, "SHELF_AREA", "3.000"), new OpeningLineRequest(10120, "WAREHOUSE", "84.500") };

        var result = await world.Handlers().CreateAsync(new CreateOpeningBalanceCommand(User, lines), Ct);

        var ok = Assert.IsType<OpeningBalanceResult.Succeeded>(result);
        Assert.Equal(OpeningBalanceStatus.Draft, ok.Detail.Status);
        Assert.Equal(2, ok.Detail.Lines.Count);
        Assert.Equal(["Add", "Read", "Commit"], world.Calls);
    }

    [Fact]
    public async Task Create_with_invalid_lines_is_400_and_opens_no_transaction()
    {
        var world = new World();
        var lines = new[] { new OpeningLineRequest(10042, "WAREHOUSE", "1.500") }; // 10042 takes integral quantities only

        var result = await world.Handlers().CreateAsync(new CreateOpeningBalanceCommand(User, lines), Ct);

        var invalid = Assert.IsType<OpeningBalanceResult.Invalid>(result);
        Assert.Contains(invalid.Issues, i => i.Path == "lines[0].quantity");
        Assert.Empty(world.Calls);
    }

    [Fact]
    public void Opening_balance_results_are_exactly_the_mapped_cases()
    {
        // A new case must be mapped by the API (StockEndpoints.Map); this test forces that review.
        var names = typeof(OpeningBalanceResult).GetNestedTypes().Select(t => t.Name).Order().ToArray();
        Assert.Equal(
            new[] { "Busy", "Defect", "FractionNotAllowed", "InvalidState", "Invalid", "KeyReused", "NotFound", "OpeningExists", "Posted", "PreconditionRequired", "Stale", "Succeeded" }
                .Order().ToArray(),
            names);
    }
}
