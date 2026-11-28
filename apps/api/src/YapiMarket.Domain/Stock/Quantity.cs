using System.Globalization;

namespace YapiMarket.Domain.Stock;

public enum QuantityError
{
    None = 0,
    Negative = 1,
    TooManyDecimals = 2,
    TooLarge = 3,
}

/// <summary>
/// Exact non-negative stock quantity, decimal(18,3) (ADR-039 D1). Never double/float. The canonical wire form is a string with
/// exactly three decimals in invariant culture (<c>"12.000"</c>, ADR-040 D2). The default value is zero.
/// Whether fractions are allowed depends on the variant's unit and is checked by the caller (<see cref="IsIntegral"/>).
/// </summary>
public readonly struct Quantity : IEquatable<Quantity>, IComparable<Quantity>
{
    /// <summary>Fraction digits (decimal(18,3)).</summary>
    public const int Scale = 3;

    /// <summary>Largest integer part: 15 digits (18 total minus 3 fraction digits).</summary>
    public const int MaxIntegerDigits = 15;

    /// <summary>Largest storable value, decimal(18,3).</summary>
    public const decimal MaxStorageValue = 999_999_999_999_999.999m;

    private const int MinCanonicalLength = 1 + 1 + Scale; // "0.000"
    private const int MaxCanonicalLength = MaxIntegerDigits + 1 + Scale;

    private readonly decimal _value;

    private Quantity(decimal value) => _value = decimal.Round(value, Scale);

    public static Quantity Zero => default;

    public decimal Value => _value;

    public bool IsZero => _value == 0m;

    public bool IsPositive => _value > 0m;

    /// <summary>True when the quantity has no fractional part (required for units that do not allow fractions).</summary>
    public bool IsIntegral => _value == decimal.Truncate(_value);

    /// <summary>True when the quantity does not exceed <see cref="StockLimits.MaxOpeningLineQuantity"/>.</summary>
    public bool IsWithinSingleLineBound => _value <= StockLimits.MaxOpeningLineQuantity;

    public static QuantityError Validate(decimal value)
    {
        if (value < 0m)
        {
            return QuantityError.Negative;
        }

        if (value > MaxStorageValue)
        {
            return QuantityError.TooLarge;
        }

        if (decimal.Round(value, Scale) != value)
        {
            return QuantityError.TooManyDecimals;
        }

        return QuantityError.None;
    }

    public static bool TryCreate(decimal value, out Quantity quantity) => TryCreate(value, out quantity, out _);

    public static bool TryCreate(decimal value, out Quantity quantity, out QuantityError error)
    {
        error = Validate(value);
        quantity = error == QuantityError.None ? new Quantity(value) : default;
        return error == QuantityError.None;
    }

    /// <summary>Throws <see cref="ArgumentOutOfRangeException"/> for a value that is not a valid quantity (programming error).</summary>
    public static Quantity From(decimal value)
    {
        var error = Validate(value);
        return error == QuantityError.None
            ? new Quantity(value)
            : throw new ArgumentOutOfRangeException(nameof(value), value, $"Not a valid quantity: {error}.");
    }

    /// <summary>
    /// Strict canonical parse of the wire form <c>^(0|[1-9][0-9]{0,14})\.[0-9]{3}$</c> in invariant culture. Anything else
    /// (no fraction, 1-2 or 4+ decimals, sign, exponent, leading zeros, whitespace, thousands separators, comma) is rejected.
    /// </summary>
    public static bool TryParse(string? text, out Quantity quantity)
    {
        quantity = default;
        if (text is null || text.Length < MinCanonicalLength || text.Length > MaxCanonicalLength)
        {
            return false;
        }

        var dot = text.Length - Scale - 1;
        if (text[dot] != '.')
        {
            return false;
        }

        for (var i = 0; i < text.Length; i++)
        {
            if (i != dot && !char.IsAsciiDigit(text[i]))
            {
                return false;
            }
        }

        if (dot > 1 && text[0] == '0')
        {
            return false; // leading zeros
        }

        if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        quantity = new Quantity(parsed);
        return true;
    }

    /// <summary>Canonical wire form with exactly three decimals, invariant culture.</summary>
    public override string ToString() => _value.ToString("F3", CultureInfo.InvariantCulture);

    public bool TryAdd(Quantity other, out Quantity sum)
    {
        var total = _value + other._value;
        if (total > MaxStorageValue)
        {
            sum = default;
            return false;
        }

        sum = new Quantity(total);
        return true;
    }

    /// <summary>False when the result would be negative.</summary>
    public bool TrySubtract(Quantity other, out Quantity difference)
    {
        var result = _value - other._value;
        if (result < 0m)
        {
            difference = default;
            return false;
        }

        difference = new Quantity(result);
        return true;
    }

    /// <summary>Throws <see cref="OverflowException"/> when the sum exceeds decimal(18,3).</summary>
    public Quantity Add(Quantity other) =>
        TryAdd(other, out var sum) ? sum : throw new OverflowException("Quantity exceeds decimal(18,3).");

    /// <summary>Throws <see cref="OverflowException"/> when the result would be negative.</summary>
    public Quantity Subtract(Quantity other) =>
        TrySubtract(other, out var difference) ? difference : throw new OverflowException("Quantity would become negative.");

    public static Quantity operator +(Quantity left, Quantity right) => left.Add(right);

    public static Quantity operator -(Quantity left, Quantity right) => left.Subtract(right);

    public bool Equals(Quantity other) => _value == other._value;

    public override bool Equals(object? obj) => obj is Quantity other && Equals(other);

    public override int GetHashCode() => _value.GetHashCode();

    public int CompareTo(Quantity other) => _value.CompareTo(other._value);

    public static bool operator ==(Quantity left, Quantity right) => left.Equals(right);

    public static bool operator !=(Quantity left, Quantity right) => !left.Equals(right);

    public static bool operator <(Quantity left, Quantity right) => left._value < right._value;

    public static bool operator >(Quantity left, Quantity right) => left._value > right._value;

    public static bool operator <=(Quantity left, Quantity right) => left._value <= right._value;

    public static bool operator >=(Quantity left, Quantity right) => left._value >= right._value;
}
