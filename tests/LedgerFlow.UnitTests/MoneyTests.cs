using LedgerFlow.Domain;

namespace LedgerFlow.UnitTests;

public class MoneyTests
{
    private static readonly Currency Yen = new("JPY", 0);

    private static Money Eur(long minor) => new(minor, Currency.Eur);

    [Fact]
    public void Addition_that_overflows_throws_instead_of_wrapping() =>
        Assert.Throws<OverflowException>(() => Eur(long.MaxValue) + Eur(1));

    [Fact]
    public void Subtraction_that_overflows_throws_instead_of_wrapping() =>
        Assert.Throws<OverflowException>(() => Eur(long.MinValue) - Eur(1));

    [Fact]
    public void Mixing_currencies_throws_for_arithmetic_and_comparison()
    {
        Assert.Throws<CurrencyMismatchException>(() => Eur(1) + new Money(1, Yen));
        Assert.Throws<CurrencyMismatchException>(() => Eur(1) - new Money(1, Yen));
        Assert.Throws<CurrencyMismatchException>(() => Eur(1) < new Money(1, Yen));
    }

    [Theory]
    [InlineData(0, "0.00 EUR")]
    [InlineData(5, "0.05 EUR")]
    [InlineData(-5, "-0.05 EUR")]
    [InlineData(100_000, "1000.00 EUR")]
    [InlineData(long.MaxValue, "92233720368547758.07 EUR")]
    [InlineData(long.MinValue, "-92233720368547758.08 EUR")]
    public void Formatting_is_exact(long minor, string expected) => Assert.Equal(expected, Eur(minor).ToString());

    [Fact]
    public void A_currency_without_minor_units_has_no_decimal_point() => Assert.Equal("250 JPY", new Money(250, Yen).ToString());

    [Theory]
    [InlineData("eur", 2)]
    [InlineData("EURO", 2)]
    [InlineData("", 2)]
    public void A_malformed_currency_code_is_rejected(string code, int digits) =>
        Assert.Throws<ArgumentException>(() => new Currency(code, digits));

    [Theory]
    [InlineData(-1)]
    [InlineData(5)]
    public void Minor_unit_digits_outside_zero_to_four_are_rejected(int digits) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new Currency("EUR", digits));

    [Fact]
    public void The_catalog_finds_only_exact_supported_codes()
    {
        var catalog = new CurrencyCatalog([Currency.Eur]);

        Assert.Equal(Currency.Eur, catalog.Find("EUR"));
        Assert.Null(catalog.Find("eur"));
        Assert.Null(catalog.Find("USD"));
        Assert.Null(catalog.Find(null));
        Assert.Throws<ArgumentException>(() => new CurrencyCatalog([]));
    }
}
