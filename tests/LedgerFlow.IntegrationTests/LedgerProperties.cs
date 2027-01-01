using FsCheck;
using FsCheck.Fluent;
using FsCheck.Xunit;
using LedgerFlow.Tests;

namespace LedgerFlow.IntegrationTests;

/// <summary>Random histories on the real database, compared with a plain in-memory model.</summary>
public class LedgerProperties(PostgresFixture postgres)
{
    public abstract record Step;

    public sealed record Send(int From, int To, int Amount) : Step;

    /// <summary>Sends the n-th earlier command again with its original key.</summary>
    public sealed record Repeat(int Index) : Step;

    public sealed record Reverse(int Index) : Step;

    public static class Histories
    {
        public static Arbitrary<Step[]> Steps()
        {
            var send = from a in Gen.Choose(0, 3) from b in Gen.Choose(0, 3) where a != b from amount in Gen.Choose(1, 700) select (Step)new Send(a, b, amount);
            var repeat = Gen.Choose(0, 20).Select(i => (Step)new Repeat(i));
            var reverse = Gen.Choose(0, 20).Select(i => (Step)new Reverse(i));
            return Gen.Frequency((6, send), (2, repeat), (2, reverse)).ArrayOf().Resize(25).ToArbitrary();
        }
    }

    private sealed record Sent(string Key, Send Step, Application.CommandResult Result);

    [Property(MaxTest = 25, Arbitrary = [typeof(Histories)])]
    public async Task Any_history_conserves_money_and_matches_the_model(Step[] steps)
    {
        await using var ledger = new LedgerHarness(postgres);
        var accounts = new Guid[4];
        var model = new long[] { 1_000, 500, 0, 250 };
        for (var i = 0; i < accounts.Length; i++)
        {
            accounts[i] = await ledger.OpenAccountAsync(model[i]);
        }

        var history = new List<Sent>();
        var reversed = new HashSet<int>();
        foreach (var step in steps)
        {
            switch (step)
            {
                case Send send:
                    var key = LedgerHarness.NewKey();
                    var result = await ledger.TransferAsync(accounts[send.From], accounts[send.To], send.Amount, key);
                    Assert.Equal(model[send.From] >= send.Amount, result.IsSuccess);
                    Move(result.IsSuccess, send.From, send.To, send.Amount);
                    history.Add(new Sent(key, send, result));
                    break;

                case Repeat { Index: var index } when index < history.Count:
                    var (originalKey, original, first) = history[index];
                    var again = await ledger.TransferAsync(accounts[original.From], accounts[original.To], original.Amount, originalKey);
                    Assert.Equal((true, first.Body), (again.Replayed, again.Body));
                    break;

                case Reverse { Index: var index } when index < history.Count:
                    var target = history[index];
                    var expected = target.Result.IsSuccess && !reversed.Contains(index) && model[target.Step.To] >= target.Step.Amount;
                    var reversal = await ledger.ReverseAsync(target.Result.ResourceId!.Value);
                    Assert.Equal(expected, reversal.IsSuccess);
                    Move(expected, target.Step.To, target.Step.From, target.Step.Amount);
                    if (expected)
                    {
                        reversed.Add(index);
                    }

                    break;
            }
        }

        for (var i = 0; i < accounts.Length; i++)
        {
            Assert.Equal(model[i], await ledger.BalanceAsync(accounts[i]));
        }

        Assert.Equal(1_750, model.Sum());
        await ledger.AssertLedgerIsSoundAsync();

        void Move(bool accepted, int from, int to, long amount)
        {
            if (accepted)
            {
                model[from] -= amount;
                model[to] += amount;
            }
        }
    }
}
