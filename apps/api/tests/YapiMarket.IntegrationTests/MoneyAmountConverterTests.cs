using System.Text.Json;
using YapiMarket.Api.Http;

namespace YapiMarket.IntegrationTests;

public class MoneyAmountConverterTests
{
    private static readonly JsonSerializerOptions Options = new() { Converters = { new MoneyAmountConverter() } };

    private static string Serialize(decimal value) => JsonSerializer.Serialize(value, Options);

    [Theory]
    [InlineData("0", "\"0.00\"")]
    [InlineData("0.0", "\"0.00\"")]
    [InlineData("0.000", "\"0.00\"")]
    [InlineData("1", "\"1.00\"")]
    [InlineData("245.5", "\"245.50\"")]
    [InlineData("215.500", "\"215.50\"")]
    [InlineData("0.01", "\"0.01\"")]
    [InlineData("9999999999999999.99", "\"9999999999999999.99\"")]
    public void Canonical_values_are_serialized_as_two_decimal_strings(string value, string expected) =>
        Assert.Equal(expected, Serialize(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void Output_is_culture_independent()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("tr-TR");
            Assert.Equal("\"1234.50\"", Serialize(1234.5m));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData("-0.01")]
    [InlineData("-1")]
    [InlineData("0.001")]
    [InlineData("1.005")]
    [InlineData("10000000000000000.00")]
    public void Negative_over_precise_or_too_large_values_throw(string value) =>
        Assert.Throws<JsonException>(() => Serialize(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture)));

    [Fact]
    public void Reading_requires_a_string()
    {
        Assert.Equal(245.50m, JsonSerializer.Deserialize<decimal>("\"245.50\"", Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<decimal>("245.5", Options));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<decimal>("\"abc\"", Options));
    }
}
