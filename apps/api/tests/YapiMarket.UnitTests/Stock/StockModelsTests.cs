using YapiMarket.Application.Catalog;
using YapiMarket.Application.Stock;
using YapiMarket.Domain.Catalog;
using YapiMarket.Domain.Stock;
using static YapiMarket.UnitTests.Stock.StockTestData;

namespace YapiMarket.UnitTests.Stock;

public class CatalogUnitFractionTests
{
    [Fact]
    public void Unit_does_not_allow_fractions_by_default()
    {
        Assert.False(new YapiMarket.Domain.Catalog.Unit("PCS", "Adet").AllowsFractionalQuantity);
    }

    [Fact]
    public void Unit_can_allow_fractions_explicitly()
    {
        Assert.True(new YapiMarket.Domain.Catalog.Unit("M3", "Metreküp", allowsFractionalQuantity: true).AllowsFractionalQuantity);
    }
}

public class VariantStockTests
{
    private static LocationBalance Balance(string onHand, string reserved = "0.000")
    {
        var on = Q(onHand);
        var res = Q(reserved);
        return new LocationBalance(on, res, on - res);
    }

    [Fact]
    public void Total_is_shelf_plus_warehouse_plus_transit_on_hand()
    {
        var stock = VariantStock.Create(Balance("40.000"), Balance("320.000", "20.000"), Balance("5.500"));
        Assert.Equal("365.500", stock.Total.ToString());
        Assert.Equal("300.000", stock.Warehouse.Available.ToString());
    }

    [Fact]
    public void Total_overflow_is_not_silent()
    {
        var max = Balance(Quantity.MaxStorageValue.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
        Assert.Throws<OverflowException>(() => VariantStock.Create(max, Balance("0.001"), Balance("0.000")));
    }
}

public class StockQueryModelTests
{
    [Fact]
    public void Balance_query_defaults()
    {
        var q = new StockBalanceQuery();
        Assert.Equal(1, q.Page);
        Assert.Equal(25, q.PageSize);
        Assert.Equal(new StockBalanceSort(StockBalanceSortField.VariantId, SortDirection.Ascending), q.Sort);
        Assert.Null(q.CategoryId);
        Assert.Null(q.IsActive);
        Assert.Equal(0L, q.Offset);
    }

    [Fact]
    public void Balance_query_guards_paging()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new StockBalanceQuery(page: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StockBalanceQuery(pageSize: 101));
        Assert.Equal(2147483646L * 25, new StockBalanceQuery(page: int.MaxValue).Offset);
    }

    [Fact]
    public void Opening_list_defaults_to_newest_first()
    {
        var q = new OpeningBalanceListQuery();
        Assert.Equal(new OpeningBalanceSort(OpeningBalanceSortField.CreatedAt, SortDirection.Descending), q.Sort);
        Assert.Null(q.Status);
        Assert.Throws<ArgumentOutOfRangeException>(() => new OpeningBalanceListQuery(pageSize: 0));
    }

    [Fact]
    public void Movement_query_defaults_and_guards()
    {
        var q = new StockMovementQuery();
        Assert.Equal(25, q.PageSize);
        Assert.Null(q.BeforeMovementId);
        Assert.Equal(new StockMovementFilter(), q.Filter);

        Assert.Throws<ArgumentOutOfRangeException>(() => new StockMovementQuery(pageSize: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StockMovementQuery(pageSize: 101));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StockMovementQuery(beforeMovementId: 0));
        Assert.Equal(5L, new StockMovementQuery(pageSize: 100, beforeMovementId: 5).BeforeMovementId);
    }

    [Fact]
    public void Filter_equality_is_by_value() =>
        Assert.Equal(new StockMovementFilter(1, StockLocationCode.Warehouse), new StockMovementFilter(1, StockLocationCode.Warehouse));
}

public class LedgerResultTests
{
    [Fact]
    public void Result_kinds_are_distinguishable()
    {
        LedgerPostResult[] all =
        [
            new LedgerPostResult.Posted([1L, 2L]),
            new LedgerPostResult.OpeningAlreadyExists(10042, StockLocationCode.Warehouse),
            new LedgerPostResult.InsufficientStock(10042, StockLocationCode.Warehouse, Q("1.000")),
            new LedgerPostResult.Invalid(new DomainError(StockErrorCodes.InvalidMovement, "x")),
        ];
        Assert.Equal(4, all.Select(r => r.GetType()).Distinct().Count());
    }
}
