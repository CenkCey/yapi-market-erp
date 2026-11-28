using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YapiMarket.Api.Http;

/// <summary>
/// Serializes decimal as the contract MoneyAmount: a JSON string, invariant culture, exactly 2 fraction digits, non-negative,
/// at most 16 integer digits (e.g. "245.50", "0.00"). Application keeps plain decimal. Values that cannot be represented
/// canonically (negative, more than 2 decimals) are a server bug and throw instead of being silently rounded.
/// </summary>
public sealed class MoneyAmountConverter : JsonConverter<decimal>
{
    public override decimal Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String
            || !decimal.TryParse(reader.GetString(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value))
        {
            throw new JsonException("MoneyAmount must be a JSON string such as \"245.50\".");
        }

        return value;
    }

    public override void Write(Utf8JsonWriter writer, decimal value, JsonSerializerOptions options)
    {
        if (value < 0m || decimal.Round(value, 2) != value || value > 9999999999999999.99m)
        {
            throw new JsonException("Value is not a valid MoneyAmount (non-negative, at most 2 decimals, decimal(18,2)).");
        }

        writer.WriteStringValue(value.ToString("F2", CultureInfo.InvariantCulture));
    }
}
