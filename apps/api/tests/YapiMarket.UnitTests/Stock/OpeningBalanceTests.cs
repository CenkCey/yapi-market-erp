using YapiMarket.Domain.Stock;
using static YapiMarket.UnitTests.Stock.StockTestData;

namespace YapiMarket.UnitTests.Stock;

public class OpeningBalanceTests
{
    private static OpeningLineInput Line(int variant, StockLocationCode loc, string qty) => new(variant, loc, Q(qty));

    private static OpeningLineInput[] SampleLines() =>
    [
        Line(10120, StockLocationCode.Warehouse, "84.500"),
        Line(10042, StockLocationCode.Warehouse, "320.000"),
        Line(10042, StockLocationCode.ShelfArea, "40.000"),
    ];

    private static OpeningBalance Draft(params OpeningLineInput[] lines)
    {
        var result = OpeningBalance.CreateDraft(lines.Length == 0 ? SampleLines() : lines, Fractions, User, Now);
        Assert.True(result.IsSuccess, result.IsSuccess ? "" : string.Join(";", result.Error.Issues?.Select(i => i.Path) ?? []));
        return result.Value;
    }

    /// <summary>Simulates the persistence step that assigns database ids.</summary>
    private static OpeningBalance Persisted(OpeningBalance doc, long id = 501)
    {
        doc.Id = id;
        long next = 7000;
        foreach (var l in doc.Lines)
        {
            l.Id = ++next;
        }

        return doc;
    }

    // ---- creation ----

    [Fact]
    public void Draft_is_created_with_audit_fields_and_lines()
    {
        var doc = Draft();
        Assert.Equal(OpeningBalanceStatus.Draft, doc.Status);
        Assert.Equal(User, doc.CreatedByUserId);
        Assert.Equal(Now, doc.CreatedAt);
        Assert.Null(doc.PostedAt);
        Assert.Null(doc.PostedByUserId);
        Assert.Null(doc.CancelledAt);
        Assert.Null(doc.CancelledByUserId);
        Assert.Equal(3, doc.Lines.Count);
        Assert.Equal(1, doc.Revision);
    }

    [Fact]
    public void Draft_requires_a_user_and_a_utc_instant()
    {
        Assert.Throws<ArgumentException>(() => OpeningBalance.CreateDraft(SampleLines(), Fractions, Guid.Empty, Now));
        Assert.Throws<ArgumentException>(() =>
            OpeningBalance.CreateDraft(SampleLines(), Fractions, User, new DateTimeOffset(2026, 11, 2, 11, 0, 0, TimeSpan.FromHours(3))));
    }

    [Fact]
    public void Invalid_draft_returns_validation_issues_and_no_document()
    {
        var result = OpeningBalance.CreateDraft([Line(10042, StockLocationCode.Warehouse, "0.000")], Fractions, User, Now);
        Assert.False(result.IsSuccess);
        Assert.Equal(StockErrorCodes.ValidationFailed, result.Error.Code);
        Assert.Equal("lines[0].quantity", Assert.Single(result.Error.Issues!).Path);
    }

    // ---- state machine ----

    public static TheoryData<OpeningBalanceStatus, OpeningBalanceStatus, bool> Transitions => new()
    {
        { OpeningBalanceStatus.Draft, OpeningBalanceStatus.Draft, false },
        { OpeningBalanceStatus.Draft, OpeningBalanceStatus.Posted, true },
        { OpeningBalanceStatus.Draft, OpeningBalanceStatus.Cancelled, true },
        { OpeningBalanceStatus.Posted, OpeningBalanceStatus.Draft, false },
        { OpeningBalanceStatus.Posted, OpeningBalanceStatus.Posted, false },
        { OpeningBalanceStatus.Posted, OpeningBalanceStatus.Cancelled, false },
        { OpeningBalanceStatus.Cancelled, OpeningBalanceStatus.Draft, false },
        { OpeningBalanceStatus.Cancelled, OpeningBalanceStatus.Posted, false },
        { OpeningBalanceStatus.Cancelled, OpeningBalanceStatus.Cancelled, false },
    };

    [Theory]
    [MemberData(nameof(Transitions))]
    public void Transition_table(OpeningBalanceStatus from, OpeningBalanceStatus to, bool allowed) =>
        Assert.Equal(allowed, OpeningBalanceStatuses.CanTransition(from, to));

    [Fact]
    public void Post_from_draft_succeeds_and_records_audit()
    {
        var doc = Persisted(Draft());
        var later = Now.AddMinutes(5);
        var result = doc.Post(OtherUser, later);

        Assert.True(result.IsSuccess);
        Assert.Equal(OpeningBalanceStatus.Posted, doc.Status);
        Assert.Equal(OtherUser, doc.PostedByUserId);
        Assert.Equal(later, doc.PostedAt);
        Assert.Null(doc.CancelledAt);
        Assert.Equal(2, doc.Revision);
    }

    [Fact]
    public void Cancel_from_draft_succeeds_and_records_audit()
    {
        var doc = Draft();
        var later = Now.AddMinutes(1);
        Assert.True(doc.Cancel(OtherUser, later).IsSuccess);
        Assert.Equal(OpeningBalanceStatus.Cancelled, doc.Status);
        Assert.Equal(OtherUser, doc.CancelledByUserId);
        Assert.Equal(later, doc.CancelledAt);
        Assert.Null(doc.PostedAt);
        Assert.Equal(2, doc.Revision);
    }

    private static void AssertStateError(DomainError error)
    {
        Assert.Equal(StockErrorCodes.InvalidStateTransition, error.Code);
        Assert.Equal("INVALID_STATE_TRANSITION", error.Code);
    }

    [Fact]
    public void Posted_document_refuses_post_cancel_and_replace()
    {
        var doc = Persisted(Draft());
        doc.Post(User, Now);
        var revision = doc.Revision;

        AssertStateError(doc.Post(User, Now).Error);
        AssertStateError(doc.Cancel(User, Now).Error);
        AssertStateError(doc.ReplaceLines(SampleLines(), Fractions).Error);
        Assert.Equal(OpeningBalanceStatus.Posted, doc.Status);
        Assert.Equal(revision, doc.Revision);
        Assert.Null(doc.CancelledAt);
    }

    [Fact]
    public void Cancelled_document_refuses_post_cancel_and_replace()
    {
        var doc = Persisted(Draft());
        doc.Cancel(User, Now);
        var revision = doc.Revision;

        AssertStateError(doc.Post(User, Now).Error);
        AssertStateError(doc.Cancel(User, Now).Error);
        AssertStateError(doc.ReplaceLines(SampleLines(), Fractions).Error);
        Assert.Equal(OpeningBalanceStatus.Cancelled, doc.Status);
        Assert.Equal(revision, doc.Revision);
        Assert.Null(doc.PostedAt);
    }

    [Fact]
    public void Failed_post_leaves_the_document_untouched()
    {
        var doc = Persisted(Draft());
        doc.Cancel(User, Now);
        var postedBefore = doc.PostedAt;
        Assert.False(doc.Post(User, Now).IsSuccess);
        Assert.Equal(postedBefore, doc.PostedAt);
    }

    // ---- Post produces the ledger input ----

    [Fact]
    public void Post_returns_one_opening_movement_per_line_ordered_by_variant_then_location()
    {
        var doc = Persisted(Draft());
        var movements = doc.Post(User, Now).Value;

        Assert.Equal(3, movements.Count);
        Assert.Equal([(10042, StockLocationCode.ShelfArea), (10042, StockLocationCode.Warehouse), (10120, StockLocationCode.Warehouse)],
            movements.Select(m => (m.VariantId, m.To)));
        Assert.All(movements, m =>
        {
            Assert.Equal(MovementType.Opening, m.Type);
            Assert.Equal(StockLocationCode.ExternalOpening, m.From);
            Assert.Equal(User, m.CreatedByUserId);
            Assert.Equal(Now, m.OccurredAt);
            Assert.Equal(MovementReferenceType.OpeningBalance, m.Reference.Type);
            Assert.Equal(501, m.Reference.Id);
        });
    }

    [Fact]
    public void Movement_reference_points_to_the_matching_line_and_quantity()
    {
        var doc = Persisted(Draft());
        var movements = doc.Post(User, Now).Value;
        foreach (var m in movements)
        {
            var line = Assert.Single(doc.Lines, l => l.Id == m.Reference.LineId);
            Assert.Equal(line.VariantId, m.VariantId);
            Assert.Equal(line.Location, m.To);
            Assert.Equal(line.Quantity, m.Quantity);
        }
    }

    [Fact]
    public void Post_does_not_touch_balances_it_only_describes_legs()
    {
        var doc = Persisted(Draft());
        var legs = doc.Post(User, Now).Value.SelectMany(m => m.BalanceLegs()).ToList();
        Assert.Equal(3, legs.Count);
        Assert.All(legs, l => Assert.Equal(LegDirection.Incoming, l.Direction));

        // Applying them to zero balances produces exactly the line quantities.
        var warehouse10042 = StockBalance.Open(10042, StockLocationCode.Warehouse);
        foreach (var leg in legs.Where(l => l.VariantId == 10042 && l.Location == StockLocationCode.Warehouse))
        {
            Assert.True(warehouse10042.Apply(leg).IsSuccess);
        }

        Assert.Equal("320.000", warehouse10042.OnHand.ToString());
    }

    [Fact]
    public void Post_requires_persisted_ids()
    {
        var doc = Draft(); // Id = 0, line ids = 0
        Assert.Throws<InvalidOperationException>(() => doc.Post(User, Now));
        Assert.Equal(OpeningBalanceStatus.Draft, doc.Status);

        doc.Id = 501; // lines still unpersisted
        Assert.Throws<InvalidOperationException>(() => doc.Post(User, Now));
    }

    [Fact]
    public void Post_and_cancel_require_user_and_utc()
    {
        var doc = Persisted(Draft());
        Assert.Throws<ArgumentException>(() => doc.Post(Guid.Empty, Now));
        Assert.Throws<ArgumentException>(() => doc.Post(User, new DateTimeOffset(2026, 11, 2, 11, 0, 0, TimeSpan.FromHours(3))));
        Assert.Throws<ArgumentException>(() => doc.Cancel(Guid.Empty, Now));
        Assert.Equal(OpeningBalanceStatus.Draft, doc.Status);
    }

    // ---- replacing lines ----

    [Fact]
    public void Replace_lines_swaps_the_whole_set_and_bumps_the_revision()
    {
        var doc = Draft();
        var result = doc.ReplaceLines([Line(10043, StockLocationCode.ShelfArea, "7.000")], Fractions);

        Assert.True(result.IsSuccess);
        var line = Assert.Single(doc.Lines);
        Assert.Equal(10043, line.VariantId);
        Assert.Equal(0, line.Id); // new line, id assigned by the database
        Assert.Equal(2, doc.Revision);
    }

    [Fact]
    public void Replace_with_invalid_lines_keeps_the_old_ones()
    {
        var doc = Draft();
        var result = doc.ReplaceLines([Line(10042, StockLocationCode.Warehouse, "1.500")], Fractions); // 10042 is integral-only
        Assert.False(result.IsSuccess);
        Assert.Equal(StockErrorCodes.ValidationFailed, result.Error.Code);
        Assert.Equal(3, doc.Lines.Count);
        Assert.Equal(1, doc.Revision);
    }

    // ---- line rules ----

    [Fact]
    public void Line_count_limits()
    {
        Assert.Equal("lines", OpeningBalanceLineRules.ValidateCount(0)!.Path);
        Assert.Null(OpeningBalanceLineRules.ValidateCount(1));
        Assert.Null(OpeningBalanceLineRules.ValidateCount(1000));
        Assert.Equal("lines", OpeningBalanceLineRules.ValidateCount(1001)!.Path);
    }

    [Fact]
    public void Exactly_1000_lines_are_accepted_and_1001_rejected()
    {
        var fractions = Enumerable.Range(1, 1001).ToDictionary(v => v, _ => false);
        var thousand = Enumerable.Range(1, 1000).Select(v => Line(v, StockLocationCode.Warehouse, "1.000")).ToList();
        Assert.Empty(OpeningBalanceLineRules.Validate(thousand, fractions));

        thousand.Add(Line(1001, StockLocationCode.Warehouse, "1.000"));
        var issues = OpeningBalanceLineRules.Validate(thousand, fractions);
        Assert.Equal("lines", Assert.Single(issues).Path);
    }

    [Fact]
    public void Empty_lines_are_rejected()
    {
        var issues = OpeningBalanceLineRules.Validate([], Fractions);
        Assert.Equal("lines", Assert.Single(issues).Path);
        Assert.False(OpeningBalance.CreateDraft([], Fractions, User, Now).IsSuccess);
    }

    [Fact]
    public void Quantity_must_be_positive()
    {
        var issues = OpeningBalanceLineRules.Validate([Line(10042, StockLocationCode.Warehouse, "0.000")], Fractions);
        var issue = Assert.Single(issues);
        Assert.Equal("lines[0].quantity", issue.Path);
        Assert.Equal(ValidationIssueCodes.NotPositive, issue.Code);
    }

    [Fact]
    public void Quantity_bound_is_inclusive()
    {
        Assert.Empty(OpeningBalanceLineRules.Validate([Line(10120, StockLocationCode.Warehouse, "999999999.999")], Fractions));
        var issues = OpeningBalanceLineRules.Validate([Line(10120, StockLocationCode.Warehouse, "1000000000.000")], Fractions);
        var issue = Assert.Single(issues);
        Assert.Equal("lines[0].quantity", issue.Path);
        Assert.Equal(ValidationIssueCodes.ExceedsMaximum, issue.Code);
    }

    [Fact]
    public void Fraction_is_refused_for_integral_units_and_allowed_otherwise()
    {
        var bad = OpeningBalanceLineRules.Validate([Line(10042, StockLocationCode.Warehouse, "0.500")], Fractions);
        var issue = Assert.Single(bad);
        Assert.Equal("lines[0].quantity", issue.Path);
        Assert.Equal(ValidationIssueCodes.FractionNotAllowed, issue.Code);

        Assert.Empty(OpeningBalanceLineRules.Validate([Line(10120, StockLocationCode.Warehouse, "0.500")], Fractions));
        Assert.Empty(OpeningBalanceLineRules.Validate([Line(10042, StockLocationCode.Warehouse, "5.000")], Fractions));
    }

    [Fact]
    public void Unknown_variant_is_reported_on_variant_id()
    {
        var issues = OpeningBalanceLineRules.Validate([Line(999, StockLocationCode.Warehouse, "1.000")], Fractions);
        var issue = Assert.Single(issues);
        Assert.Equal("lines[0].variantId", issue.Path);
        Assert.Equal(ValidationIssueCodes.UnknownVariant, issue.Code);
    }

    [Theory]
    [InlineData(StockLocationCode.Transit)]
    [InlineData(StockLocationCode.ExternalOpening)]
    [InlineData(StockLocationCode.Loss)]
    public void Location_must_be_shelf_or_warehouse(StockLocationCode loc)
    {
        var issues = OpeningBalanceLineRules.Validate([Line(10042, loc, "1.000")], Fractions);
        Assert.Equal("lines[0].location", Assert.Single(issues).Path);
    }

    [Fact]
    public void Same_variant_and_location_twice_is_rejected_on_the_later_line()
    {
        var issues = OpeningBalanceLineRules.Validate(
        [
            Line(10042, StockLocationCode.Warehouse, "1.000"),
            Line(10043, StockLocationCode.Warehouse, "1.000"),
            Line(10042, StockLocationCode.Warehouse, "2.000"),
            Line(10042, StockLocationCode.Warehouse, "3.000"),
        ], Fractions);

        Assert.Equal(["lines[2].variantId", "lines[3].variantId"], issues.Select(i => i.Path));
        Assert.All(issues, i => Assert.Equal(ValidationIssueCodes.Duplicate, i.Code));
    }

    [Fact]
    public void Same_variant_in_two_locations_is_fine() =>
        Assert.Empty(OpeningBalanceLineRules.Validate(
        [
            Line(10042, StockLocationCode.Warehouse, "1.000"),
            Line(10042, StockLocationCode.ShelfArea, "1.000"),
        ], Fractions));

    [Fact]
    public void Multiple_problems_are_all_reported_with_zero_based_indexes()
    {
        var issues = OpeningBalanceLineRules.Validate(
        [
            Line(10042, StockLocationCode.Warehouse, "1.000"),
            Line(999, StockLocationCode.Transit, "0.000"),
        ], Fractions);
        Assert.Equal(
            ["lines[1].variantId", "lines[1].location", "lines[1].quantity"],
            issues.Select(i => i.Path));
    }

    [Fact]
    public void Inactive_variants_are_not_special_the_lookup_only_says_existence()
    {
        // ADR-041 D10: an inactive variant is still present in the lookup and therefore accepted.
        Assert.Empty(OpeningBalanceLineRules.Validate([Line(10042, StockLocationCode.Warehouse, "1.000")], Fractions));
    }

    [Fact]
    public void Status_wire_names()
    {
        Assert.Equal("DRAFT", OpeningBalanceStatuses.ToWire(OpeningBalanceStatus.Draft));
        Assert.True(OpeningBalanceStatuses.TryParse("POSTED", out var s));
        Assert.Equal(OpeningBalanceStatus.Posted, s);
        Assert.False(OpeningBalanceStatuses.TryParse("posted", out _));
        Assert.False(OpeningBalanceStatuses.TryParse("", out _));
        Assert.False(OpeningBalanceStatuses.TryParse(null, out _));
    }

    [Fact]
    public void Path_helpers_use_zero_based_invariant_indexes()
    {
        Assert.Equal("lines[12].variantId", OpeningBalancePaths.VariantId(12));
        Assert.Equal("lines[0].location", OpeningBalancePaths.Location(0));
        Assert.Equal("lines[999].quantity", OpeningBalancePaths.Quantity(999));
    }
}
