using YapiMarket.Domain.Stock;

namespace YapiMarket.UnitTests.Stock;

internal static class StockTestData
{
    public static readonly Guid User = Guid.Parse("5a1c9e20-84d7-4f0b-b2a3-6c0f1d7e3b42");
    public static readonly Guid OtherUser = Guid.Parse("0b8f3c11-2d4e-4a55-9a60-1f7c2e8d9a01");
    public static readonly DateTimeOffset Now = new(2026, 11, 2, 8, 15, 42, TimeSpan.Zero);

    public static Quantity Q(string text) => Quantity.TryParse(text, out var q) ? q : throw new FormatException(text);

    public static MovementReference LineReference(long doc = 501, long line = 7001) =>
        new(MovementReferenceType.OpeningBalance, doc, line);

    /// <summary>Variants 10042 and 10043 take integral quantities only; 10120 allows fractions.</summary>
    public static IReadOnlyDictionary<int, bool> Fractions { get; } =
        new Dictionary<int, bool> { [10042] = false, [10043] = false, [10120] = true };
}

public class StockMovementTests
{
    private static DomainResult<StockMovement> Opening(
        int variantId = 10042,
        StockLocationCode to = StockLocationCode.Warehouse,
        string qty = "5.000",
        MovementReference? reference = null,
        Guid? user = null,
        DateTimeOffset? at = null) =>
        StockMovement.CreateOpening(
            variantId, to, StockTestData.Q(qty), reference ?? StockTestData.LineReference(), user ?? StockTestData.User, at ?? StockTestData.Now);

    [Theory]
    [InlineData(StockLocationCode.ShelfArea)]
    [InlineData(StockLocationCode.Warehouse)]
    public void Opening_factory_builds_a_valid_movement(StockLocationCode to)
    {
        var result = Opening(to: to);
        Assert.True(result.IsSuccess);
        var m = result.Value;
        Assert.Equal(0, m.Id); // database-generated
        Assert.Equal(MovementType.Opening, m.Type);
        Assert.Equal(StockLocationCode.ExternalOpening, m.From);
        Assert.Equal(to, m.To);
        Assert.Equal(10042, m.VariantId);
        Assert.Equal("5.000", m.Quantity.ToString());
        Assert.Equal(new MovementReference(MovementReferenceType.OpeningBalance, 501, 7001), m.Reference);
        Assert.Null(m.ReversalOfMovementId);
        Assert.Equal(StockTestData.User, m.CreatedByUserId);
        Assert.Equal(StockTestData.Now, m.OccurredAt);
    }

    [Theory]
    [InlineData(StockLocationCode.Transit)]
    [InlineData(StockLocationCode.ExternalOpening)]
    [InlineData(StockLocationCode.Supplier)]
    [InlineData(StockLocationCode.Customer)]
    [InlineData(StockLocationCode.Loss)]
    [InlineData(StockLocationCode.Adjustment)]
    public void Opening_target_must_be_shelf_or_warehouse(StockLocationCode to)
    {
        var result = Opening(to: to);
        Assert.False(result.IsSuccess);
        Assert.Equal(StockErrorCodes.InvalidMovement, result.Error.Code);
        Assert.Contains(result.Error.Issues!, i => i.Path == "to");
    }

    [Theory]
    [InlineData(StockLocationCode.ShelfArea)]
    [InlineData(StockLocationCode.Warehouse)]
    [InlineData(StockLocationCode.Supplier)]
    public void Opening_source_must_be_external_opening(StockLocationCode from)
    {
        var result = StockMovement.Create(
            MovementType.Opening, 10042, from, StockLocationCode.Warehouse, StockTestData.Q("1.000"),
            StockTestData.LineReference(), StockTestData.User, StockTestData.Now);
        Assert.False(result.IsSuccess);
        Assert.Contains(result.Error.Issues!, i => i.Path == "from");
    }

    [Fact]
    public void From_and_to_must_differ()
    {
        var result = StockMovement.Create(
            MovementType.Opening, 10042, StockLocationCode.Warehouse, StockLocationCode.Warehouse, StockTestData.Q("1.000"),
            StockTestData.LineReference(), StockTestData.User, StockTestData.Now);
        Assert.False(result.IsSuccess);
        Assert.Contains(result.Error.Issues!, i => i.Path == "to" && i.Message.Contains("differ"));
    }

    [Fact]
    public void Zero_quantity_is_rejected()
    {
        var result = Opening(qty: "0.000");
        Assert.False(result.IsSuccess);
        Assert.Contains(result.Error.Issues!, i => i.Path == "quantity");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public void Variant_id_must_be_positive(int variantId) =>
        Assert.Contains(Opening(variantId: variantId).Error.Issues!, i => i.Path == "variantId");

    [Fact]
    public void Creator_is_required() =>
        Assert.Contains(Opening(user: Guid.Empty).Error.Issues!, i => i.Path == "createdBy");

    [Fact]
    public void Occurred_at_must_be_utc() =>
        Assert.Contains(
            Opening(at: new DateTimeOffset(2026, 11, 2, 11, 15, 42, TimeSpan.FromHours(3))).Error.Issues!,
            i => i.Path == "occurredAt");

    [Fact]
    public void Opening_needs_an_opening_balance_reference_with_a_line()
    {
        Assert.Contains(Opening(reference: new(MovementReferenceType.OpeningBalance, 501, null)).Error.Issues!, i => i.Path == "reference");
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(9_007_199_254_740_992L)]
    public void Reference_ids_must_be_in_range(long id)
    {
        Assert.Contains(Opening(reference: new(MovementReferenceType.OpeningBalance, id, 7001)).Error.Issues!, i => i.Path == "reference");
        Assert.Contains(Opening(reference: new(MovementReferenceType.OpeningBalance, 501, id)).Error.Issues!, i => i.Path == "reference");
    }

    [Fact]
    public void Opening_cannot_be_a_reversal()
    {
        var result = StockMovement.Create(
            MovementType.Opening, 10042, StockLocationCode.ExternalOpening, StockLocationCode.Warehouse, StockTestData.Q("1.000"),
            StockTestData.LineReference(), StockTestData.User, StockTestData.Now, reversalOfMovementId: 9001);
        Assert.False(result.IsSuccess);
        Assert.Contains(result.Error.Issues!, i => i.Path == "reversalOfMovementId");
    }

    [Fact]
    public void Reversal_id_must_be_in_range_when_present()
    {
        var result = StockMovement.Create(
            MovementType.Opening, 10042, StockLocationCode.ExternalOpening, StockLocationCode.Warehouse, StockTestData.Q("1.000"),
            StockTestData.LineReference(), StockTestData.User, StockTestData.Now, reversalOfMovementId: 0);
        Assert.Contains(result.Error.Issues!, i => i.Path == "reversalOfMovementId");
    }

    [Fact]
    public void Several_broken_rules_are_all_reported()
    {
        var result = StockMovement.Create(
            MovementType.Opening, 0, StockLocationCode.Warehouse, StockLocationCode.Warehouse, Quantity.Zero,
            StockTestData.LineReference(), Guid.Empty, StockTestData.Now);
        var paths = result.Error.Issues!.Select(i => i.Path).ToHashSet();
        Assert.Superset(new HashSet<string> { "variantId", "from", "to", "quantity", "createdBy" }, paths);
    }

    [Fact]
    public void Unknown_movement_type_is_rejected()
    {
        var result = StockMovement.Create(
            (MovementType)99, 10042, StockLocationCode.ExternalOpening, StockLocationCode.Warehouse, StockTestData.Q("1.000"),
            StockTestData.LineReference(), StockTestData.User, StockTestData.Now);
        Assert.False(result.IsSuccess);
        Assert.Contains(result.Error.Issues!, i => i.Path == "movementType");
    }

    [Fact]
    public void Opening_has_only_an_incoming_leg_because_the_source_holds_no_balance()
    {
        var leg = Assert.Single(Opening(to: StockLocationCode.ShelfArea, qty: "40.000").Value.BalanceLegs());
        Assert.Equal(new MovementLeg(10042, StockLocationCode.ShelfArea, LegDirection.Incoming, StockTestData.Q("40.000")), leg);
    }

    [Fact]
    public void Wire_names()
    {
        Assert.Equal("OPENING", MovementTypes.ToWire(MovementType.Opening));
        Assert.True(MovementTypes.TryParse("OPENING", out _));
        Assert.False(MovementTypes.TryParse("opening", out _));
        Assert.False(MovementTypes.TryParse(null, out _));
        Assert.Equal("OPENING_BALANCE", MovementReferenceTypes.ToWire(MovementReferenceType.OpeningBalance));
    }

    [Fact]
    public void Movement_has_no_public_setters_or_public_constructor()
    {
        var type = typeof(StockMovement);
        Assert.Empty(type.GetConstructors());
        Assert.All(type.GetProperties(), p => Assert.True(p.SetMethod is null || !p.SetMethod.IsPublic, p.Name));
    }
}
