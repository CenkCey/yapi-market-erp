using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using static YapiMarket.UnitTests.Stock.StockTestData;

namespace YapiMarket.UnitTests.Stock;

/// <summary>Stock count aggregate, line rules, request validator and the ADJUSTMENT movement rules (ADR-024, ADR-048 D1/D3).</summary>
public class StockCountTests
{
    private static StockCountLineInput Line(
        int variantId, string system, string counted, StockLocationCode location = StockLocationCode.Warehouse,
        StockCountReason reason = StockCountReason.Count, string? note = null) =>
        new(variantId, location, Q(system), Q(counted), reason, note);

    private static StockCount Persisted(StockCount count, long id = 8001)
    {
        count.Id = id;
        long next = 15000;
        foreach (var line in count.Lines)
        {
            line.Id = ++next;
        }

        return count;
    }

    private static StockCount Submitted() => Persisted(StockCount.Create(
        [
            Line(10120, "10.000", "12.500"),                                   // surplus 2.500
            Line(10042, "5.000", "3.000", StockLocationCode.ShelfArea),         // shortage 2.000
            Line(10042, "7.000", "7.000"),                                      // no difference
        ], User, Now).Value);

    // ---------- state machine ----------

    [Fact]
    public void Only_submitted_can_move_to_a_closed_state_and_nothing_stays_put()
    {
        foreach (var to in Enum.GetValues<StockCountStatus>())
        {
            Assert.Equal(to != StockCountStatus.Submitted, StockCountStatuses.CanTransition(StockCountStatus.Submitted, to));
            foreach (var from in new[] { StockCountStatus.Approved, StockCountStatus.Rejected, StockCountStatus.Cancelled })
            {
                Assert.False(StockCountStatuses.CanTransition(from, to));
            }
        }
    }

    [Fact]
    public void Wire_codes_round_trip_exactly_and_case_sensitively()
    {
        foreach (var s in Enum.GetValues<StockCountStatus>())
        {
            Assert.True(StockCountStatuses.TryParse(StockCountStatuses.ToWire(s), out var back) && back == s);
        }

        foreach (var r in Enum.GetValues<StockCountReason>())
        {
            Assert.True(StockCountReasons.TryParse(StockCountReasons.ToWire(r), out var back) && back == r);
        }

        Assert.False(StockCountStatuses.TryParse("submitted", out _));
        Assert.False(StockCountReasons.TryParse("count", out _));
        Assert.Equal("ENTRY_ERROR", StockCountReasons.ToWire(StockCountReason.EntryError));
    }

    // ---------- create ----------

    [Fact]
    public void Create_stores_a_submitted_count_with_open_lines_and_the_system_quantity_of_count_time()
    {
        var result = StockCount.Create([Line(10042, "5.000", "3.000", note: "  two broken  ")], User, Now);

        Assert.True(result.IsSuccess);
        var count = result.Value;
        Assert.Equal((StockCountStatus.Submitted, 1, User), (count.Status, count.Revision, count.CreatedByUserId));
        var line = Assert.Single(count.Lines);
        Assert.True(line.IsOpen);
        Assert.Equal(("5.000", "3.000", "two broken"), (line.SystemQuantity.ToString(), line.CountedQuantity.ToString(), line.Note));
        Assert.Equal((-1, "2.000"), (line.DifferenceSign, line.DifferenceMagnitude.ToString()));
        Assert.Null(count.ClosedAt);
    }

    [Fact]
    public void Create_rejects_zero_and_over_100_lines_with_the_lines_key()
    {
        var none = StockCount.Create([], User, Now);
        var many = StockCount.Create(Enumerable.Range(1, 101).Select(i => Line(i, "1.000", "1.000")).ToList(), User, Now);

        Assert.Equal("lines", Assert.Single(none.Error.Issues!).Path);
        Assert.Equal(ValidationIssueCodes.OutOfRange, Assert.Single(many.Error.Issues!).Code);
        Assert.True(StockCount.Create(Enumerable.Range(1, 100).Select(i => Line(i, "1.000", "1.000")).ToList(), User, Now).IsSuccess);
    }

    [Fact]
    public void Create_accepts_counted_zero_and_rejects_over_the_bound_unknown_location_and_duplicates_with_indexed_keys()
    {
        Assert.True(StockCount.Create([Line(1, "4.000", "0.000")], User, Now).IsSuccess);

        var result = StockCount.Create(
            [
                Line(1, "1.000", "1000000000.000"),
                Line(2, "1.000", "1.000", StockLocationCode.Transit),
                Line(3, "1.000", "1.000"),
                Line(3, "1.000", "2.000"),
                Line(3, "1.000", "2.000", StockLocationCode.ShelfArea), // other location: not a duplicate
            ], User, Now);

        Assert.Equal(
            [("lines[0].countedQuantity", "EXCEEDS_MAXIMUM"), ("lines[1].location", "LOCATION_NOT_ALLOWED"), ("lines[3].variantId", "DUPLICATE")],
            result.Error.Issues!.Select(i => (i.Path, i.Code)));
    }

    [Theory]
    [InlineData(StockCountReason.Other, null)]
    [InlineData(StockCountReason.Other, "   ")]
    public void The_note_is_required_for_reason_OTHER(StockCountReason reason, string? note)
    {
        var result = StockCount.Create([Line(1, "1.000", "2.000", reason: reason, note: note)], User, Now);

        var issue = Assert.Single(result.Error.Issues!);
        Assert.Equal(("lines[0].note", "REQUIRED"), (issue.Path, issue.Code));
    }

    [Fact]
    public void The_note_is_optional_otherwise_blank_becomes_null_and_over_500_is_refused()
    {
        var blank = StockCount.Create([Line(1, "1.000", "2.000", reason: StockCountReason.Damage, note: "  ")], User, Now).Value;
        var tooLong = StockCount.Create([Line(1, "1.000", "2.000", note: new string('x', 501))], User, Now);

        Assert.Null(blank.Lines[0].Note);
        Assert.Equal(("lines[0].note", "EXCEEDS_MAXIMUM"), (tooLong.Error.Issues![0].Path, tooLong.Error.Issues[0].Code));
        Assert.True(StockCount.Create([Line(1, "1.000", "2.000", note: new string('x', 500))], User, Now).IsSuccess);
        var padded = StockCount.Create([Line(1, "1.000", "2.000", note: "  " + new string('x', 500) + "   ")], User, Now); // the bound counts AFTER trimming
        Assert.True(padded.IsSuccess);
        Assert.Equal(500, padded.Value.Lines[0].Note!.Length);
    }

    // ---------- approve ----------

    [Fact]
    public void Approve_posts_only_the_differences_ordered_by_variant_then_location_and_closes_the_lines()
    {
        var count = Submitted();

        var result = count.Approve(OtherUser, Now);

        Assert.True(result.IsSuccess);
        var movements = result.Value;
        Assert.Equal(2, movements.Count); // the zero difference posts nothing
        Assert.All(movements, m => Assert.Equal(MovementType.Adjustment, m.Type));
        var shortage = movements[0];
        Assert.Equal((10042, StockLocationCode.ShelfArea, StockLocationCode.Adjustment, "2.000"), (shortage.VariantId, shortage.From, shortage.To, shortage.Quantity.ToString()));
        var surplus = movements[1];
        Assert.Equal((10120, StockLocationCode.Adjustment, StockLocationCode.Warehouse, "2.500"), (surplus.VariantId, surplus.From, surplus.To, surplus.Quantity.ToString()));
        Assert.All(movements, m => Assert.Equal(OtherUser, m.CreatedByUserId));
        Assert.Equal(count.Lines.First(l => l.VariantId == 10042 && l.Location == StockLocationCode.ShelfArea).Id, shortage.Reference.LineId);
        Assert.Equal(8001, shortage.Reference.Id);
        Assert.Equal((StockCountStatus.Approved, 2, OtherUser, Now), (count.Status, count.Revision, count.ClosedByUserId, count.ClosedAt));
        Assert.All(count.Lines, l => Assert.False(l.IsOpen));
    }

    [Fact]
    public void Approve_with_only_zero_differences_returns_no_movements_but_still_approves()
    {
        var count = Persisted(StockCount.Create([Line(10042, "5.000", "5.000")], User, Now).Value);

        var result = count.Approve(OtherUser, Now);

        Assert.Empty(result.Value);
        Assert.Equal(StockCountStatus.Approved, count.Status);
    }

    [Fact]
    public void Approve_by_the_counter_is_four_eyes_required_and_changes_nothing()
    {
        var count = Submitted();

        var result = count.Approve(User, Now);

        Assert.Equal(StockErrorCodes.FourEyesRequired, result.Error.Code);
        Assert.Equal((StockCountStatus.Submitted, 1), (count.Status, count.Revision));
        Assert.All(count.Lines, l => Assert.True(l.IsOpen));
    }

    [Fact]
    public void The_actor_check_comes_before_the_state_check()
    {
        var count = Submitted();
        Assert.True(count.Reject(OtherUser, Now).IsSuccess);

        Assert.Equal(StockErrorCodes.FourEyesRequired, count.Approve(User, Now).Error.Code);
        Assert.Equal(StockErrorCodes.InvalidStateTransition, count.Approve(OtherUser, Now).Error.Code);
    }

    [Fact]
    public void Approve_a_second_time_or_after_cancel_is_an_invalid_state_transition()
    {
        var approved = Submitted();
        Assert.True(approved.Approve(OtherUser, Now).IsSuccess);
        var cancelled = Submitted();
        Assert.True(cancelled.Cancel(User, Now).IsSuccess);

        Assert.Equal(StockErrorCodes.InvalidStateTransition, approved.Approve(OtherUser, Now).Error.Code);
        Assert.Equal(StockErrorCodes.InvalidStateTransition, cancelled.Approve(OtherUser, Now).Error.Code);
        Assert.Equal(2, approved.Revision); // the failed second attempt changed nothing
    }

    [Fact]
    public void Approve_of_an_unpersisted_count_is_a_programming_error()
    {
        var count = StockCount.Create([Line(1, "1.000", "2.000")], User, Now).Value;

        Assert.Throws<InvalidOperationException>(() => count.Approve(OtherUser, Now));
        Assert.Equal(StockCountStatus.Submitted, count.Status);
    }

    // ---------- reject and cancel ----------

    [Fact]
    public void Reject_by_someone_else_closes_the_count_without_movements()
    {
        var count = Submitted();

        var result = count.Reject(OtherUser, Now);

        Assert.True(result.IsSuccess);
        Assert.Equal((StockCountStatus.Rejected, OtherUser), (count.Status, count.ClosedByUserId));
        Assert.All(count.Lines, l => Assert.False(l.IsOpen)); // a rejected count frees the variant x location
    }

    [Fact]
    public void Reject_by_the_counter_is_four_eyes_required()
    {
        var count = Submitted();

        Assert.Equal(StockErrorCodes.FourEyesRequired, count.Reject(User, Now).Error.Code);
        Assert.Equal(StockCountStatus.Submitted, count.Status);
    }

    [Fact]
    public void Cancel_is_for_the_counter_only()
    {
        var other = Submitted();
        var own = Submitted();

        Assert.Equal(StockErrorCodes.NotTheCounter, other.Cancel(OtherUser, Now).Error.Code);
        Assert.Equal(StockCountStatus.Submitted, other.Status);
        Assert.True(own.Cancel(User, Now).IsSuccess);
        Assert.Equal((StockCountStatus.Cancelled, User), (own.Status, own.ClosedByUserId));
        Assert.All(own.Lines, l => Assert.False(l.IsOpen));
    }

    [Fact]
    public void A_closed_count_cannot_be_rejected_or_cancelled_again()
    {
        var count = Submitted();
        Assert.True(count.Cancel(User, Now).IsSuccess);

        Assert.Equal(StockErrorCodes.InvalidStateTransition, count.Cancel(User, Now).Error.Code);
        Assert.Equal(StockErrorCodes.InvalidStateTransition, count.Reject(OtherUser, Now).Error.Code);
    }

    [Fact]
    public void Non_utc_instants_and_empty_users_are_programming_errors()
    {
        var count = Submitted();

        Assert.Throws<ArgumentException>(() => count.Approve(OtherUser, new DateTimeOffset(2026, 11, 2, 8, 0, 0, TimeSpan.FromHours(3))));
        Assert.Throws<ArgumentException>(() => count.Reject(Guid.Empty, Now));
        Assert.Throws<ArgumentException>(() => StockCount.Create([Line(1, "1.000", "2.000")], Guid.Empty, Now));
    }

    // ---------- ADJUSTMENT movement rules ----------

    private static MovementReference CountRef(long? line = 15001) => new(MovementReferenceType.StockCount, 8001, line);

    [Theory]
    [InlineData(StockLocationCode.ShelfArea, true)]
    [InlineData(StockLocationCode.Warehouse, false)]
    public void Adjustment_factory_builds_surplus_into_and_shortage_out_of_the_location(StockLocationCode location, bool surplus)
    {
        var m = StockMovement.CreateAdjustment(10042, location, surplus, Q("2.000"), CountRef(), User, Now).Value;

        Assert.Equal(MovementType.Adjustment, m.Type);
        Assert.Equal(surplus ? (StockLocationCode.Adjustment, location) : (location, StockLocationCode.Adjustment), (m.From, m.To));
        var leg = Assert.Single(m.BalanceLegs()); // ADJUSTMENT holds no balance: one leg only
        Assert.Equal((location, surplus ? LegDirection.Incoming : LegDirection.Outgoing), (leg.Location, leg.Direction));
        Assert.Equal(("ADJUSTMENT", "STOCK_COUNT"), (MovementTypes.ToWire(m.Type), MovementReferenceTypes.ToWire(m.Reference.Type)));
    }

    [Fact]
    public void Adjustment_rules_reject_wrong_locations_reference_and_reversal()
    {
        DomainResult<StockMovement> Make(StockLocationCode from, StockLocationCode to, MovementReference reference, long? reversal = null) =>
            StockMovement.Create(MovementType.Adjustment, 10042, from, to, Q("1.000"), reference, User, Now, reversal);

        Assert.True(Make(StockLocationCode.Adjustment, StockLocationCode.Warehouse, CountRef()).IsSuccess);
        Assert.False(Make(StockLocationCode.ShelfArea, StockLocationCode.Warehouse, CountRef()).IsSuccess); // neither side is ADJUSTMENT
        Assert.False(Make(StockLocationCode.Adjustment, StockLocationCode.Transit, CountRef()).IsSuccess);
        Assert.False(Make(StockLocationCode.Customer, StockLocationCode.Adjustment, CountRef()).IsSuccess);
        Assert.False(Make(StockLocationCode.Adjustment, StockLocationCode.Warehouse, CountRef(line: null)).IsSuccess);
        Assert.False(Make(StockLocationCode.Adjustment, StockLocationCode.Warehouse, new(MovementReferenceType.Sale, 8001, 15001)).IsSuccess);
        Assert.False(Make(StockLocationCode.Adjustment, StockLocationCode.Warehouse, CountRef(), reversal: 5).IsSuccess);
        Assert.False(StockMovement.CreateAdjustment(10042, StockLocationCode.Adjustment, true, Q("1.000"), CountRef(), User, Now).IsSuccess);
        Assert.False(StockMovement.CreateAdjustment(10042, StockLocationCode.Warehouse, true, Q("0.000"), CountRef(), User, Now).IsSuccess);
        Assert.Equal(StockErrorCodes.InvalidMovement, Make(StockLocationCode.ShelfArea, StockLocationCode.Warehouse, CountRef()).Error.Code);
    }

    [Fact]
    public void Movement_wire_codes_grow_additively()
    {
        Assert.True(MovementTypes.TryParse("ADJUSTMENT", out var type) && type == MovementType.Adjustment);
        Assert.False(MovementTypes.TryParse("adjustment", out _));
        Assert.Equal("STOCK_COUNT", MovementReferenceTypes.ToWire(MovementReferenceType.StockCount));
    }

    // ---------- request validator ----------

    private static readonly IReadOnlySet<int> Existing = new HashSet<int> { 10042, 10043, 10120 };

    private static StockCountLineRequest Req(int variantId = 10042, string? location = "WAREHOUSE", string? counted = "3.000", string? reason = "COUNT", string? note = null) =>
        new(variantId, location, counted, reason, note);

    [Fact]
    public void Validator_maps_a_good_request_to_typed_lines_with_a_zero_system_quantity()
    {
        var result = StockCountLinesValidator.Validate([Req(note: " n "), Req(10120, "SHELF_AREA", "0.000", "OTHER", "why")], Existing);

        Assert.True(result.IsValid);
        Assert.Equal(("n", "0.000", StockCountReason.Count), (result.Lines[0].Note, result.Lines[1].CountedQuantity.ToString(), result.Lines[0].Reason));
        Assert.Equal(StockLocationCode.ShelfArea, result.Lines[1].Location);
        Assert.All(result.Lines, l => Assert.Equal(Quantity.Zero, l.SystemQuantity));
    }

    [Fact]
    public void Validator_reports_every_problem_under_its_contract_key()
    {
        var result = StockCountLinesValidator.Validate(
            [
                Req(99999),                                  // 0 unknown variant
                Req(101, location: "TRANSIT"),               // 1
                Req(102, location: null),                    // 2
                Req(103, counted: "1.5"),                    // 3 not canonical
                Req(104, counted: null),                     // 4
                Req(105, reason: "BROKEN"),                  // 5
                Req(106, reason: null),                      // 6
                Req(107, reason: "OTHER", note: " "),        // 7
                Req(108, "SHELF_AREA"),                      // 8 ok
                Req(108, "SHELF_AREA"),                      // 9 duplicate
                Req(0),                                      // 10
                null!,                                       // 11
            ], Enumerable.Range(101, 8).ToHashSet());

        Assert.False(result.IsValid);
        Assert.Empty(result.Lines);
        Assert.Equal(
            [
                "lines[0].variantId", "lines[1].location", "lines[2].location", "lines[3].countedQuantity", "lines[4].countedQuantity",
                "lines[5].reason", "lines[6].reason", "lines[7].note", "lines[10].variantId", "lines[11]", "lines[9].variantId", // duplicates come last
            ],
            result.Issues.Select(i => i.Path));
    }

    [Fact]
    public void Validator_checks_the_line_count_and_a_missing_lines_member()
    {
        Assert.Equal("lines", Assert.Single(StockCountLinesValidator.Validate(null, Existing).Issues).Path);
        Assert.Equal("lines", Assert.Single(StockCountLinesValidator.Validate([], Existing).Issues).Path);
        Assert.Equal("lines", Assert.Single(StockCountLinesValidator.Validate(Enumerable.Range(0, 101).Select(_ => Req()).ToList(), Existing).Issues).Path);
    }

    [Fact]
    public void Validator_accepts_a_fractional_count_of_an_integral_unit_because_that_is_a_409_under_the_lock()
    {
        Assert.True(StockCountLinesValidator.Validate([Req(10042, counted: "1.500")], Existing).IsValid);
    }

    // ---------- hash ----------

    [Fact]
    public void Create_hash_ignores_line_order_and_covers_quantity_reason_note_and_location()
    {
        StockCountLineInput L(int v, string counted, StockLocationCode loc = StockLocationCode.Warehouse, StockCountReason r = StockCountReason.Count, string? n = null) =>
            new(v, loc, Quantity.Zero, Q(counted), r, n);

        var a = RequestHash.ForStockCountCreate([L(1, "2.000"), L(2, "3.000")]);

        Assert.Equal(a, RequestHash.ForStockCountCreate([L(2, "3.000"), L(1, "2.000")]));
        Assert.NotEqual(a, RequestHash.ForStockCountCreate([L(1, "2.001"), L(2, "3.000")]));
        Assert.NotEqual(a, RequestHash.ForStockCountCreate([L(1, "2.000", StockLocationCode.ShelfArea), L(2, "3.000")]));
        Assert.NotEqual(a, RequestHash.ForStockCountCreate([L(1, "2.000", r: StockCountReason.Loss), L(2, "3.000")]));
        Assert.NotEqual(a, RequestHash.ForStockCountCreate([L(1, "2.000", n: "x"), L(2, "3.000")]));
        Assert.NotEqual(RequestHash.ForStockCountApprove(1), RequestHash.ForStockCountApprove(2));
        Assert.NotEqual(RequestHash.ForStockCountApprove(1), RequestHash.ForOpeningBalanceAction(StockOperations.PostOpeningBalance, 1));
    }
}
