using YapiMarket.Application.Stock;
using YapiMarket.Domain.Stock;
using static YapiMarket.UnitTests.Stock.StockTestData;

namespace YapiMarket.UnitTests.Stock;

public class OpeningLinesValidatorTests
{
    private static OpeningLineRequest L(int variant, string? loc, string? qty) => new(variant, loc, qty);

    private static OpeningLinesValidation Validate(params OpeningLineRequest[] lines) => OpeningLinesValidator.Validate(lines, Fractions);

    private static string[] Paths(OpeningLinesValidation v) => v.Issues.Select(i => i.Path).ToArray();

    [Fact]
    public void Valid_request_is_converted_to_typed_lines()
    {
        var result = Validate(
            L(10042, "SHELF_AREA", "40.000"),
            L(10042, "WAREHOUSE", "320.000"),
            L(10120, "WAREHOUSE", "84.500"));

        Assert.True(result.IsValid);
        Assert.Equal(3, result.Lines.Count);
        Assert.Equal(new OpeningLineInput(10120, StockLocationCode.Warehouse, Q("84.500")), result.Lines[2]);
    }

    [Fact]
    public void Missing_lines_member_is_a_lines_error()
    {
        var result = OpeningLinesValidator.Validate(null, Fractions);
        Assert.Equal(["lines"], Paths(result));
    }

    [Fact]
    public void Empty_and_oversized_lists_report_only_the_lines_key()
    {
        Assert.Equal(["lines"], Paths(OpeningLinesValidator.Validate([], Fractions)));

        var many = Enumerable.Range(0, 1001).Select(_ => L(10042, "WAREHOUSE", "1.000")).ToArray();
        Assert.Equal(["lines"], Paths(OpeningLinesValidator.Validate(many, Fractions)));
    }

    [Fact]
    public void Exactly_1000_lines_pass_the_count_rule()
    {
        var fractions = Enumerable.Range(1, 1000).ToDictionary(v => v, _ => false);
        var thousand = Enumerable.Range(1, 1000).Select(v => L(v, "WAREHOUSE", "1.000")).ToArray();
        Assert.True(OpeningLinesValidator.Validate(thousand, fractions).IsValid);
    }

    [Fact]
    public void Missing_location_and_quantity_are_required_errors()
    {
        var result = Validate(L(10042, null, null));
        Assert.Equal(["lines[0].location", "lines[0].quantity"], Paths(result));
        Assert.All(result.Issues, i => Assert.Equal(ValidationIssueCodes.Required, i.Code));
    }

    [Theory]
    [InlineData("TRANSIT")]
    [InlineData("EXTERNAL_OPENING")]
    [InlineData("warehouse")]
    [InlineData("WAREHOUSE ")]
    [InlineData("")]
    [InlineData("MOON")]
    public void Location_must_be_exactly_shelf_area_or_warehouse(string loc) =>
        Assert.Equal(["lines[0].location"], Paths(Validate(L(10042, loc, "1.000"))));

    [Theory]
    [InlineData("1")]
    [InlineData("1.5")]
    [InlineData("1.0000")]
    [InlineData("1,000")]
    [InlineData("-1.000")]
    [InlineData("1e1")]
    [InlineData("")]
    [InlineData(" 1.000")]
    public void Quantity_must_be_canonical(string qty)
    {
        var result = Validate(L(10042, "WAREHOUSE", qty));
        Assert.Equal(["lines[0].quantity"], Paths(result));
        Assert.Equal(ValidationIssueCodes.InvalidFormat, result.Issues[0].Code);
    }

    [Fact]
    public void Zero_quantity_is_refused()
    {
        var result = Validate(L(10042, "WAREHOUSE", "0.000"));
        Assert.Equal(["lines[0].quantity"], Paths(result));
        Assert.Equal(ValidationIssueCodes.NotPositive, result.Issues[0].Code);
    }

    [Fact]
    public void Upper_bound_999999999_999_is_the_last_accepted_value()
    {
        Assert.True(Validate(L(10120, "WAREHOUSE", "999999999.999")).IsValid);
        var over = Validate(L(10120, "WAREHOUSE", "1000000000.000"));
        Assert.Equal(["lines[0].quantity"], Paths(over));
        Assert.Equal(ValidationIssueCodes.ExceedsMaximum, over.Issues[0].Code);
    }

    [Fact]
    public void Quantity_beyond_storage_is_a_format_error_not_a_crash()
    {
        var result = Validate(L(10120, "WAREHOUSE", "9999999999999999.000")); // 16 integer digits
        Assert.Equal(["lines[0].quantity"], Paths(result));
    }

    [Fact]
    public void Fractions_follow_the_unit_of_the_variant()
    {
        Assert.True(Validate(L(10120, "WAREHOUSE", "84.500")).IsValid);
        var result = Validate(L(10042, "WAREHOUSE", "84.500"));
        Assert.Equal(["lines[0].quantity"], Paths(result));
        Assert.Equal(ValidationIssueCodes.FractionNotAllowed, result.Issues[0].Code);
        Assert.True(Validate(L(10042, "WAREHOUSE", "84.000")).IsValid);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(404)]
    public void Non_positive_or_unknown_variant_is_reported_on_variant_id(int variant)
    {
        var result = Validate(L(variant, "WAREHOUSE", "1.000"));
        Assert.Equal(["lines[0].variantId"], Paths(result));
    }

    [Fact]
    public void Unknown_variant_does_not_also_trigger_the_fraction_rule()
    {
        Assert.Equal(["lines[0].variantId"], Paths(Validate(L(404, "WAREHOUSE", "1.500"))));
    }

    [Fact]
    public void Duplicates_are_reported_on_every_later_occurrence_by_index()
    {
        var result = Validate(
            L(10042, "WAREHOUSE", "1.000"),
            L(10042, "SHELF_AREA", "1.000"),
            L(10042, "WAREHOUSE", "2.000"));
        Assert.Equal(["lines[2].variantId"], Paths(result));
        Assert.Equal(ValidationIssueCodes.Duplicate, result.Issues[0].Code);
    }

    [Fact]
    public void Duplicates_are_found_even_when_the_quantity_of_a_line_is_bad()
    {
        var result = Validate(
            L(10042, "WAREHOUSE", "1.000"),
            L(10042, "WAREHOUSE", "abc"));
        Assert.Contains("lines[1].quantity", Paths(result));
        Assert.Contains("lines[1].variantId", Paths(result));
    }

    [Fact]
    public void A_null_line_is_reported_on_the_item()
    {
        var result = OpeningLinesValidator.Validate([L(10042, "WAREHOUSE", "1.000"), null!], Fractions);
        Assert.Equal(["lines[1]"], Paths(result));
    }

    [Fact]
    public void Lines_are_empty_when_invalid()
    {
        Assert.Empty(Validate(L(10042, "WAREHOUSE", "x"), L(10120, "WAREHOUSE", "1.000")).Lines);
    }

    [Fact]
    public void Valid_typed_lines_pass_the_aggregate()
    {
        var typed = Validate(L(10042, "WAREHOUSE", "5.000"), L(10120, "SHELF_AREA", "0.250")).Lines;
        Assert.True(OpeningBalance.CreateDraft(typed, Fractions, User, Now).IsSuccess);
    }

    [Fact]
    public void Variant_ids_to_look_up_are_distinct_positive_and_sorted()
    {
        var ids = OpeningLinesValidator.ExtractVariantIds([L(5, null, null), L(3, null, null), L(5, null, null), L(0, null, null), L(-2, null, null)]);
        Assert.Equal([3, 5], ids);
        Assert.Empty(OpeningLinesValidator.ExtractVariantIds(null));
        Assert.Empty(OpeningLinesValidator.ExtractVariantIds(Enumerable.Range(1, 1001).Select(v => L(v, null, null)).ToArray()));
    }
}
