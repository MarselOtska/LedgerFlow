using System.Globalization;

namespace LedgerFlow.Domain;

/// <summary>
/// An amount in integer minor units. All arithmetic is checked: an overflow throws instead of wrapping,
/// and mixing currencies throws instead of converting.
/// </summary>
public readonly record struct Money(long MinorUnits, Currency Currency) : IComparable<Money>
{
    public static Money Zero(Currency currency) => new(0, currency);

    public bool IsPositive => MinorUnits > 0;

    public static Money operator +(Money left, Money right)
    {
        EnsureSameCurrency(left, right);
        return left with { MinorUnits = checked(left.MinorUnits + right.MinorUnits) };
    }

    public static Money operator -(Money left, Money right)
    {
        EnsureSameCurrency(left, right);
        return left with { MinorUnits = checked(left.MinorUnits - right.MinorUnits) };
    }

    public static bool operator <(Money left, Money right) => left.CompareTo(right) < 0;

    public static bool operator >(Money left, Money right) => left.CompareTo(right) > 0;

    public static bool operator <=(Money left, Money right) => left.CompareTo(right) <= 0;

    public static bool operator >=(Money left, Money right) => left.CompareTo(right) >= 0;

    public static Money Add(Money left, Money right) => left + right;

    public static Money Subtract(Money left, Money right) => left - right;

    public int CompareTo(Money other)
    {
        EnsureSameCurrency(this, other);
        return MinorUnits.CompareTo(other.MinorUnits);
    }

    /// <summary>Formats without ever converting to floating point.</summary>
    public override string ToString()
    {
        if (Currency.MinorUnitDigits == 0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{MinorUnits} {Currency.Code}");
        }

        // decimal holds every long exactly, so this cannot round. Math.Abs(long.MinValue) would overflow.
        var digits = decimal.Abs(MinorUnits).ToString(CultureInfo.InvariantCulture).PadLeft(Currency.MinorUnitDigits + 1, '0');
        var split = digits.Length - Currency.MinorUnitDigits;
        return $"{(MinorUnits < 0 ? "-" : "")}{digits[..split]}.{digits[split..]} {Currency.Code}";
    }

    private static void EnsureSameCurrency(Money left, Money right)
    {
        if (left.Currency != right.Currency)
        {
            throw new CurrencyMismatchException(left.Currency, right.Currency);
        }
    }
}
