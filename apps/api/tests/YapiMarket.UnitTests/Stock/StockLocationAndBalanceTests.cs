using YapiMarket.Domain.Stock;

namespace YapiMarket.UnitTests.Stock;

public class StockLocationTests
{
    [Theory]
    [InlineData(StockLocationCode.ShelfArea, "SHELF_AREA", StockLocationKind.Physical, true, false)]
    [InlineData(StockLocationCode.Warehouse, "WAREHOUSE", StockLocationKind.Physical, true, true)]
    [InlineData(StockLocationCode.Transit, "TRANSIT", StockLocationKind.VirtualWithBalance, true, false)]
    [InlineData(StockLocationCode.ExternalOpening, "EXTERNAL_OPENING", StockLocationKind.VirtualWithoutBalance, false, false)]
    [InlineData(StockLocationCode.Supplier, "SUPPLIER", StockLocationKind.VirtualWithoutBalance, false, false)]
    [InlineData(StockLocationCode.Customer, "CUSTOMER", StockLocationKind.VirtualWithoutBalance, false, false)]
    [InlineData(StockLocationCode.Loss, "LOSS", StockLocationKind.VirtualWithoutBalance, false, false)]
    [InlineData(StockLocationCode.Adjustment, "ADJUSTMENT", StockLocationKind.VirtualWithoutBalance, false, false)]
    public void Rule_table(StockLocationCode code, string wire, StockLocationKind kind, bool hasBalance, bool canHoldReserved)
    {
        var location = StockLocations.Get(code);
        Assert.Equal(wire, location.WireCode);
        Assert.Equal(kind, location.Kind);
        Assert.Equal(hasBalance, location.HasBalance);
        Assert.Equal(canHoldReserved, location.CanHoldReserved);
    }

    [Fact]
    public void Table_covers_every_enum_value_once()
    {
        var codes = Enum.GetValues<StockLocationCode>();
        Assert.Equal(codes.Length, StockLocations.All.Count);
        Assert.All(codes, c => Assert.Single(StockLocations.All, l => l.Code == c));
        Assert.Equal(codes.Length, StockLocations.All.Select(l => l.WireCode).Distinct().Count());
    }

    [Fact]
    public void Only_the_warehouse_can_hold_reserved() =>
        Assert.Equal([StockLocationCode.Warehouse], StockLocations.All.Where(l => l.CanHoldReserved).Select(l => l.Code));

    [Fact]
    public void Wire_round_trip_is_exact_and_case_sensitive()
    {
        foreach (var l in StockLocations.All)
        {
            Assert.True(StockLocations.TryParse(l.WireCode, out var parsed));
            Assert.Equal(l.Code, parsed);
        }

        Assert.False(StockLocations.TryParse("warehouse", out _));
        Assert.False(StockLocations.TryParse("WAREHOUSE ", out _));
        Assert.False(StockLocations.TryParse("", out _));
        Assert.False(StockLocations.TryParse(null, out _));
        Assert.False(StockLocations.TryParse("MOON", out _));
    }

    [Fact]
    public void Opening_targets_are_shelf_and_warehouse_only()
    {
        Assert.Equal(
            [StockLocationCode.ShelfArea, StockLocationCode.Warehouse],
            Enum.GetValues<StockLocationCode>().Where(StockLocations.IsOpeningTarget));
    }

    [Fact]
    public void Undefined_enum_value_is_rejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => StockLocations.Get(default));
}

public class StockBalanceTests
{
    private static Quantity Q(string text) => Quantity.TryParse(text, out var q) ? q : throw new FormatException(text);

    private static MovementLeg In(StockLocationCode loc, string qty, int variant = 7) => new(variant, loc, LegDirection.Incoming, Q(qty));

    private static MovementLeg Out(StockLocationCode loc, string qty, int variant = 7) => new(variant, loc, LegDirection.Outgoing, Q(qty));

    private static StockBalance Restored(StockLocationCode loc, string onHand, string reserved) =>
        StockBalance.Restore(7, loc, Q(onHand), Q(reserved)).Value;

    [Theory]
    [InlineData(StockLocationCode.ShelfArea)]
    [InlineData(StockLocationCode.Warehouse)]
    [InlineData(StockLocationCode.Transit)]
    public void Open_creates_a_zero_balance(StockLocationCode loc)
    {
        var b = StockBalance.Open(7, loc);
        Assert.Equal(7, b.VariantId);
        Assert.True(b.OnHand.IsZero);
        Assert.True(b.Reserved.IsZero);
        Assert.True(b.Available.IsZero);
    }

    [Theory]
    [InlineData(StockLocationCode.ExternalOpening)]
    [InlineData(StockLocationCode.Supplier)]
    [InlineData(StockLocationCode.Customer)]
    [InlineData(StockLocationCode.Loss)]
    [InlineData(StockLocationCode.Adjustment)]
    public void Locations_without_balance_cannot_be_opened_or_restored(StockLocationCode loc)
    {
        Assert.Throws<ArgumentException>(() => StockBalance.Open(7, loc));
        var result = StockBalance.Restore(7, loc, Quantity.Zero, Quantity.Zero);
        Assert.False(result.IsSuccess);
        Assert.Equal(StockErrorCodes.BalanceInvariantViolation, result.Error.Code);
    }

    [Fact]
    public void Open_rejects_non_positive_variant() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => StockBalance.Open(0, StockLocationCode.Warehouse));

    [Fact]
    public void Incoming_increases_on_hand_and_available()
    {
        var b = StockBalance.Open(7, StockLocationCode.Warehouse);
        Assert.True(b.Apply(In(StockLocationCode.Warehouse, "320.000")).IsSuccess);
        Assert.Equal("320.000", b.OnHand.ToString());
        Assert.Equal("320.000", b.Available.ToString());
    }

    [Fact]
    public void Outgoing_decreases_on_hand()
    {
        var b = Restored(StockLocationCode.Warehouse, "10.000", "0.000");
        Assert.True(b.Apply(Out(StockLocationCode.Warehouse, "4.500")).IsSuccess);
        Assert.Equal("5.500", b.OnHand.ToString());
    }

    [Fact]
    public void Outgoing_to_exactly_zero_is_allowed()
    {
        var b = Restored(StockLocationCode.ShelfArea, "3.000", "0.000");
        Assert.True(b.Apply(Out(StockLocationCode.ShelfArea, "3.000")).IsSuccess);
        Assert.True(b.OnHand.IsZero);
    }

    [Fact]
    public void Outgoing_beyond_on_hand_is_refused_and_leaves_the_balance_unchanged()
    {
        var b = Restored(StockLocationCode.Warehouse, "3.000", "0.000");
        var result = b.Apply(Out(StockLocationCode.Warehouse, "3.001"));
        Assert.False(result.IsSuccess);
        Assert.Equal(StockErrorCodes.InsufficientStock, result.Error.Code);
        Assert.Equal("3.000", b.OnHand.ToString());
    }

    [Fact]
    public void Outgoing_cannot_use_reserved_quantity()
    {
        // OnHand 10, Reserved 8: only 2 are available, so Reserved <= OnHand would break with a larger decrement.
        var b = Restored(StockLocationCode.Warehouse, "10.000", "8.000");
        Assert.Equal("2.000", b.Available.ToString());

        var refused = b.Apply(Out(StockLocationCode.Warehouse, "2.001"));
        Assert.False(refused.IsSuccess);
        Assert.Equal(StockErrorCodes.InsufficientStock, refused.Error.Code);
        Assert.Equal("10.000", b.OnHand.ToString());

        Assert.True(b.Apply(Out(StockLocationCode.Warehouse, "2.000")).IsSuccess);
        Assert.Equal("8.000", b.OnHand.ToString());
        Assert.Equal("8.000", b.Reserved.ToString());
        Assert.True(b.Available.IsZero);
    }

    [Fact]
    public void Incoming_overflow_is_refused()
    {
        var b = Restored(StockLocationCode.Warehouse, Quantity.MaxStorageValue.ToString("F3", System.Globalization.CultureInfo.InvariantCulture), "0.000");
        var result = b.Apply(In(StockLocationCode.Warehouse, "0.001"));
        Assert.False(result.IsSuccess);
        Assert.Equal(StockErrorCodes.QuantityOverflow, result.Error.Code);
        Assert.Equal(Quantity.MaxStorageValue, b.OnHand.Value);
    }

    [Fact]
    public void Zero_quantity_leg_is_refused()
    {
        var b = StockBalance.Open(7, StockLocationCode.Warehouse);
        var result = b.Apply(In(StockLocationCode.Warehouse, "0.000"));
        Assert.Equal(StockErrorCodes.InvalidMovement, result.Error.Code);
    }

    [Fact]
    public void Leg_for_another_balance_is_refused()
    {
        var b = StockBalance.Open(7, StockLocationCode.Warehouse);
        Assert.Equal(StockErrorCodes.InvalidMovement, b.Apply(In(StockLocationCode.ShelfArea, "1.000")).Error.Code);
        Assert.Equal(StockErrorCodes.InvalidMovement, b.Apply(In(StockLocationCode.Warehouse, "1.000", variant: 8)).Error.Code);
        Assert.True(b.OnHand.IsZero);
    }

    // ---- Reserved rules (restore from storage) ----

    [Fact]
    public void Reserved_may_equal_on_hand_at_the_warehouse()
    {
        var b = Restored(StockLocationCode.Warehouse, "5.000", "5.000");
        Assert.True(b.Available.IsZero);
    }

    [Fact]
    public void Reserved_above_on_hand_is_a_violation()
    {
        var result = StockBalance.Restore(7, StockLocationCode.Warehouse, Q("5.000"), Q("5.001"));
        Assert.False(result.IsSuccess);
        Assert.Equal(StockErrorCodes.BalanceInvariantViolation, result.Error.Code);
    }

    [Theory]
    [InlineData(StockLocationCode.ShelfArea)]
    [InlineData(StockLocationCode.Transit)]
    public void Reserved_must_be_zero_outside_the_warehouse(StockLocationCode loc)
    {
        var result = StockBalance.Restore(7, loc, Q("5.000"), Q("0.001"));
        Assert.False(result.IsSuccess);
        Assert.Equal(StockErrorCodes.BalanceInvariantViolation, result.Error.Code);
        Assert.True(StockBalance.Restore(7, loc, Q("5.000"), Q("0.000")).IsSuccess);
    }

    [Fact]
    public void Restore_rejects_invalid_variant()
    {
        Assert.False(StockBalance.Restore(0, StockLocationCode.Warehouse, Quantity.Zero, Quantity.Zero).IsSuccess);
    }

    [Fact]
    public void Apply_never_changes_reserved()
    {
        var b = Restored(StockLocationCode.Warehouse, "10.000", "4.000");
        b.Apply(In(StockLocationCode.Warehouse, "5.000"));
        b.Apply(Out(StockLocationCode.Warehouse, "3.000"));
        Assert.Equal("4.000", b.Reserved.ToString());
        Assert.Equal("12.000", b.OnHand.ToString());
    }

    [Fact]
    public void Failed_result_exposes_no_value_and_success_no_error()
    {
        var ok = DomainResult.Success();
        Assert.Throws<InvalidOperationException>(() => ok.Error);
        var bad = StockBalance.Restore(0, StockLocationCode.Warehouse, Quantity.Zero, Quantity.Zero);
        Assert.Throws<InvalidOperationException>(() => bad.Value);
    }
}
