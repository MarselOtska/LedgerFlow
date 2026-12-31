namespace LedgerFlow.Domain;

/// <summary>An ISO 4217 currency and the number of digits in its minor unit (EUR = 2, JPY = 0, KWD = 3).</summary>
public sealed record Currency
{
    public static readonly Currency Eur = new("EUR", 2);

    public Currency(string code, int minorUnitDigits)
    {
        if (code is not { Length: 3 } || !code.All(char.IsAsciiLetterUpper))
        {
            throw new ArgumentException($"\"{code}\" is not a three-letter ISO 4217 code.", nameof(code));
        }

        ArgumentOutOfRangeException.ThrowIfLessThan(minorUnitDigits, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(minorUnitDigits, 4);
        Code = code;
        MinorUnitDigits = minorUnitDigits;
    }

    public string Code { get; }

    public int MinorUnitDigits { get; }

    public override string ToString() => Code;
}

/// <summary>The currencies this deployment accepts. Anything not listed is rejected, never guessed.</summary>
public sealed class CurrencyCatalog
{
    private readonly Dictionary<string, Currency> _byCode;

    public CurrencyCatalog(IEnumerable<Currency> supported)
    {
        _byCode = supported.ToDictionary(c => c.Code, StringComparer.Ordinal);
        if (_byCode.Count == 0)
        {
            throw new ArgumentException("At least one currency must be supported.", nameof(supported));
        }
    }

    public IReadOnlyCollection<Currency> Supported => _byCode.Values;

    public Currency? Find(string? code) => code is null ? null : _byCode.GetValueOrDefault(code);
}
