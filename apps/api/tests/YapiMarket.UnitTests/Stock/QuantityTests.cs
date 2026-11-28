using System.Globalization;
using YapiMarket.Domain.Stock;

namespace YapiMarket.UnitTests.Stock;

public class QuantityTests
{
    [Theory]
    [InlineData("0.000", "0.000")]
    [InlineData("12.000", "12.000")]
    [InlineData("84.500", "84.500")]
    [InlineData("0.001", "0.001")]
    [InlineData("999999999.999", "999999999.999")]
    [InlineData("999999999999999.999", "999999999999999.999")]
    public void Canonical_string_round_trips(string text, string expected)
    {
        Assert.True(Quantity.TryParse(text, out var q));
        Assert.Equal(expected, q.ToString());
    }

    [Theory]
    [InlineData(12, "12.000")]
    [InlineData(12.5, "12.500")]
    [InlineData(0, "0.000")]
    public void Format_always_has_three_decimals(double raw, string expected)
    {
        Assert.True(Quantity.TryCreate((decimal)raw, out var q));
        Assert.Equal(expected, q.ToString());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12")]
    [InlineData("12.")]
    [InlineData("12.5")]
    [InlineData("12.50")]
    [InlineData("12.5000")]       // scale 4 rejected
    [InlineData("1.2340")]
    [InlineData("12,500")]        // comma
    [InlineData("1,234.500")]     // thousands separator
    [InlineData("-1.000")]        // negative
    [InlineData("+1.000")]
    [InlineData("-0.000")]
    [InlineData("1e3")]
    [InlineData("1.000e0")]
    [InlineData("012.000")]       // leading zero
    [InlineData("00.000")]
    [InlineData(" 12.000")]
    [InlineData("12.000 ")]
    [InlineData("12.000\n")]
    [InlineData(".500")]
    [InlineData("١٢.٠٠٠")]       // non-ASCII digits
    [InlineData("1234567890123456.000")] // 16 integer digits
    [InlineData("NaN")]
    public void Non_canonical_strings_are_rejected(string? text)
    {
        Assert.False(Quantity.TryParse(text, out var q));
        Assert.Equal(Quantity.Zero, q);
    }

    [Fact]
    public void Scale_four_decimal_is_rejected()
    {
        Assert.False(Quantity.TryCreate(1.2345m, out _, out var error));
        Assert.Equal(QuantityError.TooManyDecimals, error);
    }

    [Fact]
    public void Trailing_zero_scale_is_numerically_fine()
    {
        Assert.True(Quantity.TryCreate(1.2340m, out var q));
        Assert.Equal("1.234", q.ToString());
    }

    [Fact]
    public void Negative_is_rejected()
    {
        Assert.False(Quantity.TryCreate(-0.001m, out _, out var error));
        Assert.Equal(QuantityError.Negative, error);
        Assert.Throws<ArgumentOutOfRangeException>(() => Quantity.From(-1m));
    }

    [Fact]
    public void Storage_maximum_is_decimal_18_3()
    {
        Assert.True(Quantity.TryCreate(Quantity.MaxStorageValue, out _));
        Assert.False(Quantity.TryCreate(Quantity.MaxStorageValue + 0.001m, out _, out var error));
        Assert.Equal(QuantityError.TooLarge, error);
    }

    [Fact]
    public void Single_line_bound_is_a_named_constant_and_inclusive()
    {
        Assert.Equal(999_999_999.999m, StockLimits.MaxOpeningLineQuantity);
        Assert.True(Quantity.From(StockLimits.MaxOpeningLineQuantity).IsWithinSingleLineBound);
        Assert.False(Quantity.From(StockLimits.MaxOpeningLineQuantity + 0.001m).IsWithinSingleLineBound);
    }

    [Fact]
    public void Default_is_zero()
    {
        Quantity q = default;
        Assert.True(q.IsZero);
        Assert.False(q.IsPositive);
        Assert.Equal("0.000", q.ToString());
    }

    [Theory]
    [InlineData("1.000", true)]
    [InlineData("0.000", true)]
    [InlineData("1.500", false)]
    [InlineData("0.001", false)]
    public void Integral_detection(string text, bool integral)
    {
        Assert.True(Quantity.TryParse(text, out var q));
        Assert.Equal(integral, q.IsIntegral);
    }

    [Fact]
    public void Add_and_subtract_are_exact()
    {
        // 0.1 + 0.2 must be exactly 0.3 (no binary floating point).
        var sum = Quantity.From(0.1m) + Quantity.From(0.2m);
        Assert.Equal("0.300", sum.ToString());
        Assert.Equal("0.100", (sum - Quantity.From(0.2m)).ToString());
    }

    [Fact]
    public void Add_overflow_is_guarded()
    {
        var max = Quantity.From(Quantity.MaxStorageValue);
        Assert.False(max.TryAdd(Quantity.From(0.001m), out var sum));
        Assert.Equal(Quantity.Zero, sum);
        Assert.Throws<OverflowException>(() => max + Quantity.From(0.001m));
        Assert.True(Quantity.From(Quantity.MaxStorageValue - 1m).TryAdd(Quantity.From(1m), out var exact));
        Assert.Equal(max, exact);
    }

    [Fact]
    public void Subtract_below_zero_is_guarded()
    {
        Assert.False(Quantity.From(1m).TrySubtract(Quantity.From(1.001m), out _));
        Assert.Throws<OverflowException>(() => Quantity.From(1m) - Quantity.From(1.001m));
        Assert.True(Quantity.From(1m).TrySubtract(Quantity.From(1m), out var zero));
        Assert.True(zero.IsZero);
    }

    [Fact]
    public void Equality_and_ordering_ignore_scale()
    {
        Assert.Equal(Quantity.From(12m), Quantity.From(12.000m));
        Assert.Equal(Quantity.From(12m).GetHashCode(), Quantity.From(12.000m).GetHashCode());
        Assert.True(Quantity.From(1m) < Quantity.From(1.001m));
        Assert.True(Quantity.From(2m) >= Quantity.From(2m));
        Assert.Equal(0, Quantity.From(5m).CompareTo(Quantity.From(5.000m)));
    }

    [Theory]
    [InlineData("tr-TR")]
    [InlineData("de-DE")]
    [InlineData("fr-FR")]
    [InlineData("ar-SA")]
    public void Parse_and_format_are_culture_invariant(string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        var previousUi = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo(culture);
            CultureInfo.CurrentUICulture = new CultureInfo(culture);

            Assert.True(Quantity.TryParse("1234.567", out var q));
            Assert.Equal(1234.567m, q.Value);
            Assert.Equal("1234.567", q.ToString());
            Assert.False(Quantity.TryParse("1234,567", out _));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            CultureInfo.CurrentUICulture = previousUi;
        }
    }
}
