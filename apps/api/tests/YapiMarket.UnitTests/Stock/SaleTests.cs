using YapiMarket.Domain.Stock;
using static YapiMarket.UnitTests.Stock.StockTestData;

namespace YapiMarket.UnitTests.Stock;

/// <summary>Sale aggregate, line rules and the SALE / SALE_REVERSAL movement rules (ADR-023, ADR-048 D1/D2).</summary>
public class SaleTests
{
    private static SaleLineInput Line(int variantId, string qty, decimal price = 10.00m) => new(variantId, Q(qty), price);

    private static Sale Persisted(Sale sale, long id = 9001)
    {
        sale.Id = id;
        long next = 12000;
        foreach (var line in sale.Lines)
        {
            line.Id = ++next;
        }

        return sale;
    }

    private static Sale Completed() =>
        Persisted(Sale.Create([Line(10120, "1.500", 20.50m), Line(10042, "2.000", 245.50m)], User, Now).Value);

    private static IReadOnlyDictionary<long, long> MovementIds(Sale sale) =>
        sale.Lines.ToDictionary(l => l.Id, l => l.Id + 100000);

    // ---------- create ----------

    [Fact]
    public void Create_stores_a_completed_sale_with_a_price_copy_per_line()
    {
        var result = Sale.Create([Line(10042, "2.000", 245.50m)], User, Now);

        Assert.True(result.IsSuccess);
        var sale = result.Value;
        Assert.Equal(SaleStatus.Completed, sale.Status);
        Assert.Equal(1, sale.Revision);
        Assert.Equal(User, sale.CreatedByUserId);
        var line = Assert.Single(sale.Lines);
        Assert.Equal((10042, 245.50m), (line.VariantId, line.UnitPrice));
        Assert.Null(sale.CancelledAt);
    }

    [Fact]
    public void Create_rejects_zero_and_over_100_lines_with_the_lines_key()
    {
        var none = Sale.Create([], User, Now);
        var many = Sale.Create(Enumerable.Range(1, 101).Select(i => Line(i, "1.000")).ToList(), User, Now);

        Assert.Equal(StockErrorCodes.ValidationFailed, none.Error.Code);
        Assert.Equal("lines", Assert.Single(none.Error.Issues!).Path);
        Assert.Equal(ValidationIssueCodes.OutOfRange, Assert.Single(many.Error.Issues!).Code);
        Assert.True(Sale.Create(Enumerable.Range(1, 100).Select(i => Line(i, "1.000")).ToList(), User, Now).IsSuccess);
    }

    [Fact]
    public void Create_rejects_non_positive_quantity_over_the_bound_and_duplicate_variants_with_indexed_keys()
    {
        var result = Sale.Create([Line(10042, "0.000"), Line(10043, "1000000000.000"), Line(10042, "1.000")], User, Now);

        var paths = result.Error.Issues!.Select(i => (i.Path, i.Code)).ToArray();
        Assert.Contains(("lines[0].quantity", ValidationIssueCodes.NotPositive), paths);
        Assert.Contains(("lines[1].quantity", ValidationIssueCodes.ExceedsMaximum), paths);
        Assert.Contains(("lines[2].variantId", ValidationIssueCodes.Duplicate), paths);
    }

    [Fact]
    public void Create_does_not_check_fractions_that_is_the_409_of_the_handler()
    {
        Assert.True(Sale.Create([Line(10042, "1.500")], User, Now).IsSuccess);
    }

    [Fact]
    public void Create_throws_for_an_empty_user_or_a_non_utc_instant()
    {
        Assert.Throws<ArgumentException>(() => Sale.Create([Line(10042, "1.000")], Guid.Empty, Now));
        Assert.Throws<ArgumentException>(() => Sale.Create([Line(10042, "1.000")], User, new DateTimeOffset(2026, 11, 2, 8, 0, 0, TimeSpan.FromHours(3))));
    }

    // ---------- SALE movements ----------

    [Fact]
    public void Sale_movements_go_shelf_to_customer_in_ascending_variant_order_and_reference_the_lines()
    {
        var sale = Completed();

        var movements = sale.BuildSaleMovements(OtherUser, Now).Value;

        Assert.Equal([10042, 10120], movements.Select(m => m.VariantId));
        Assert.All(movements, m =>
        {
            Assert.Equal(MovementType.Sale, m.Type);
            Assert.Equal((StockLocationCode.ShelfArea, StockLocationCode.Customer), (m.From, m.To));
            Assert.Equal(MovementReferenceType.Sale, m.Reference.Type);
            Assert.Equal(9001, m.Reference.Id);
            Assert.Null(m.ReversalOfMovementId);
            Assert.Equal(OtherUser, m.CreatedByUserId);
        });
        Assert.Equal(sale.Lines.Single(l => l.VariantId == 10042).Id, movements[0].Reference.LineId);
    }

    [Fact]
    public void A_sale_movement_touches_only_the_shelf_leg()
    {
        var movement = Completed().BuildSaleMovements(User, Now).Value[0];

        var leg = Assert.Single(movement.BalanceLegs());
        Assert.Equal((StockLocationCode.ShelfArea, LegDirection.Outgoing), (leg.Location, leg.Direction));
    }

    [Fact]
    public void Sale_movements_of_an_unpersisted_sale_are_a_programming_error()
    {
        var sale = Sale.Create([Line(10042, "1.000")], User, Now).Value;

        Assert.Throws<InvalidOperationException>(() => sale.BuildSaleMovements(User, Now));
    }

    // ---------- movement type rules ----------

    [Fact]
    public void Sale_movement_rules_reject_wrong_locations_reference_and_a_reversal_id()
    {
        var reference = new MovementReference(MovementReferenceType.Sale, 9001, 12001);

        Assert.Contains(StockMovement.Create(MovementType.Sale, 10042, StockLocationCode.Warehouse, StockLocationCode.Customer, Q("1.000"), reference, User, Now).Error.Issues!, i => i.Path == "from");
        Assert.Contains(StockMovement.Create(MovementType.Sale, 10042, StockLocationCode.ShelfArea, StockLocationCode.Loss, Q("1.000"), reference, User, Now).Error.Issues!, i => i.Path == "to");
        Assert.Contains(StockMovement.Create(MovementType.Sale, 10042, StockLocationCode.ShelfArea, StockLocationCode.Customer, Q("1.000"), LineReference(), User, Now).Error.Issues!, i => i.Path == "reference");
        Assert.Contains(StockMovement.Create(MovementType.Sale, 10042, StockLocationCode.ShelfArea, StockLocationCode.Customer, Q("1.000"), new MovementReference(MovementReferenceType.Sale, 9001, null), User, Now).Error.Issues!, i => i.Path == "reference");
        Assert.Contains(StockMovement.Create(MovementType.Sale, 10042, StockLocationCode.ShelfArea, StockLocationCode.Customer, Q("1.000"), reference, User, Now, reversalOfMovementId: 5).Error.Issues!, i => i.Path == "reversalOfMovementId");
    }

    [Fact]
    public void Sale_reversal_comes_from_customer_to_shelf_and_requires_the_reversed_movement_id()
    {
        var reference = new MovementReference(MovementReferenceType.Sale, 9001, 12001);

        var ok = StockMovement.CreateSaleReversal(10042, Q("2.000"), reference, 777, User, Now);
        var missingId = StockMovement.Create(MovementType.SaleReversal, 10042, StockLocationCode.Customer, StockLocationCode.ShelfArea, Q("2.000"), reference, User, Now);
        var wrongWay = StockMovement.Create(MovementType.SaleReversal, 10042, StockLocationCode.ShelfArea, StockLocationCode.Customer, Q("2.000"), reference, User, Now, 777);

        Assert.True(ok.IsSuccess);
        Assert.Equal(777, ok.Value.ReversalOfMovementId);
        var leg = Assert.Single(ok.Value.BalanceLegs());
        Assert.Equal((StockLocationCode.ShelfArea, LegDirection.Incoming), (leg.Location, leg.Direction));
        Assert.Contains(missingId.Error.Issues!, i => i.Path == "reversalOfMovementId");
        Assert.Contains(wrongWay.Error.Issues!, i => i.Path == "from");
    }

    [Fact]
    public void New_movement_types_have_wire_codes_that_round_trip_exactly()
    {
        foreach (var (type, wire) in new[] { (MovementType.Sale, "SALE"), (MovementType.SaleReversal, "SALE_REVERSAL") })
        {
            Assert.Equal(wire, MovementTypes.ToWire(type));
            Assert.True(MovementTypes.TryParse(wire, out var parsed));
            Assert.Equal(type, parsed);
            Assert.False(MovementTypes.TryParse(wire.ToLowerInvariant(), out _));
        }

        Assert.Equal("SALE", MovementReferenceTypes.ToWire(MovementReferenceType.Sale));
    }

    // ---------- cancel ----------

    [Fact]
    public void Cancel_builds_one_reversal_per_line_pointing_at_the_original_movement_and_completes_the_state_change()
    {
        var sale = Completed();
        var originals = MovementIds(sale);

        var result = sale.Cancel(OtherUser, "  Customer changed mind  ", Now.AddHours(1), originals);

        Assert.True(result.IsSuccess);
        Assert.Equal(SaleStatus.Cancelled, sale.Status);
        Assert.Equal("Customer changed mind", sale.CancelReason);
        Assert.Equal((OtherUser, Now.AddHours(1), 2), (sale.CancelledByUserId, sale.CancelledAt, sale.Revision));
        Assert.Equal([10042, 10120], result.Value.Select(m => m.VariantId));
        foreach (var movement in result.Value)
        {
            var line = sale.Lines.Single(l => l.Id == movement.Reference.LineId);
            Assert.Equal(MovementType.SaleReversal, movement.Type);
            Assert.Equal(originals[line.Id], movement.ReversalOfMovementId);
            Assert.Equal(line.Quantity, movement.Quantity);
        }
    }

    [Fact]
    public void A_second_cancel_is_an_invalid_state_transition_and_changes_nothing()
    {
        var sale = Completed();
        Assert.True(sale.Cancel(User, "first", Now, MovementIds(sale)).IsSuccess);

        var again = sale.Cancel(OtherUser, "second", Now.AddHours(1), MovementIds(sale));

        Assert.Equal(StockErrorCodes.InvalidStateTransition, again.Error.Code);
        Assert.Equal(("first", User, 2), (sale.CancelReason, sale.CancelledByUserId, sale.Revision));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Cancel_without_a_reason_is_a_validation_failure_on_the_reason_key_and_changes_nothing(string? reason)
    {
        var sale = Completed();

        var result = sale.Cancel(User, reason, Now, MovementIds(sale));

        Assert.Equal(StockErrorCodes.ValidationFailed, result.Error.Code);
        Assert.Equal("reason", Assert.Single(result.Error.Issues!).Path);
        Assert.Equal(SaleStatus.Completed, sale.Status);
    }

    [Fact]
    public void Cancel_reason_is_limited_to_500_characters_after_trimming()
    {
        var sale = Completed();

        Assert.Equal(StockErrorCodes.ValidationFailed, sale.Cancel(User, new string('x', 501), Now, MovementIds(sale)).Error.Code);
        Assert.True(sale.Cancel(User, " " + new string('x', 500) + " ", Now, MovementIds(sale)).IsSuccess);
    }

    [Fact]
    public void Cancel_with_a_missing_original_movement_fails_and_leaves_the_sale_completed()
    {
        var sale = Completed();
        var incomplete = MovementIds(sale).Skip(1).ToDictionary(p => p.Key, p => p.Value);

        var result = sale.Cancel(User, "reason", Now, incomplete);

        Assert.Equal(StockErrorCodes.InvalidMovement, result.Error.Code);
        Assert.Equal(SaleStatus.Completed, sale.Status);
    }

    [Fact]
    public void Status_wire_codes_and_the_state_machine_allow_only_completed_to_cancelled()
    {
        Assert.Equal("COMPLETED", SaleStatuses.ToWire(SaleStatus.Completed));
        Assert.True(SaleStatuses.TryParse("CANCELLED", out var parsed) && parsed == SaleStatus.Cancelled);
        Assert.False(SaleStatuses.TryParse("cancelled", out _));
        Assert.True(SaleStatuses.CanTransition(SaleStatus.Completed, SaleStatus.Cancelled));
        Assert.False(SaleStatuses.CanTransition(SaleStatus.Cancelled, SaleStatus.Cancelled));
        Assert.False(SaleStatuses.CanTransition(SaleStatus.Cancelled, SaleStatus.Completed));
        Assert.False(SaleStatuses.CanTransition(SaleStatus.Completed, SaleStatus.Completed));
    }
}
