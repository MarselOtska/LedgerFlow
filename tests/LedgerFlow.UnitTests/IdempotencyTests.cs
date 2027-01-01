using LedgerFlow.Application;

namespace LedgerFlow.UnitTests;

public class IdempotencyTests
{
    private static readonly Guid Source = Guid.Parse("0197a1f0-0000-7000-8000-000000000001");

    private static string Fingerprint(long amount, string operation = "transfer.create") =>
        RequestFingerprint.Compute(operation, new { source = Source, amount });

    /// <summary>
    /// Pins the canonical format. If this fails, keys stored by an earlier version would answer 409 to honest
    /// retries, so a changed format needs a new version prefix and a migration plan.
    /// </summary>
    [Fact]
    public void The_canonical_format_is_stable()
    {
        var expected = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            "v1\ntransfer.create\n{\"source\":\"0197a1f0-0000-7000-8000-000000000001\",\"amount\":250}"u8));

        Assert.Equal(expected, Fingerprint(250));
    }

    [Fact]
    public void A_different_payload_or_operation_changes_the_fingerprint()
    {
        Assert.Equal(Fingerprint(250), Fingerprint(250));
        Assert.NotEqual(Fingerprint(250), Fingerprint(251));
        Assert.NotEqual(Fingerprint(250), Fingerprint(250, "transfer.reverse"));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("has space", false)]
    [InlineData("tab\t", false)]
    [InlineData("umlaut-ä", false)]
    [InlineData("order-4711:attempt", true)]
    public void Keys_are_printable_ascii_without_spaces(string? key, bool valid) => Assert.Equal(valid, IdempotencyKeys.IsValid(key));

    [Fact]
    public void Keys_have_a_maximum_length()
    {
        Assert.True(IdempotencyKeys.IsValid(new string('k', IdempotencyKeys.MaxLength)));
        Assert.False(IdempotencyKeys.IsValid(new string('k', IdempotencyKeys.MaxLength + 1)));
    }
}
