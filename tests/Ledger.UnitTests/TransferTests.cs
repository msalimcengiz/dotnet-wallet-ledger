using Ledger.Domain;

namespace Ledger.UnitTests;

public class TransferTests
{
    private static readonly DateTime Now = new(2026, 12, 25, 10, 0, 0, DateTimeKind.Utc);

    private static Account Account(decimal balance, string currency = "TRY", bool system = false)
    {
        var account = new Account(Guid.NewGuid(), system ? "system" : "user-1", "test", currency, system, Now);
        if (balance > 0)
        {
            var treasury = new Account(Guid.NewGuid(), "system", "treasury", currency, true, Now);
            Transfer.Execute(Guid.NewGuid(), treasury, account, balance, "teller", "seed", null, Now);
        }
        return account;
    }

    private static Transfer Move(Account from, Account to, decimal amount) =>
        Transfer.Execute(Guid.NewGuid(), from, to, amount, "user-1", "key-1", "rent", Now);

    [Fact]
    public void Moves_money_and_writes_two_entries_that_sum_to_zero()
    {
        var (from, to) = (Account(100m), Account(5m));

        var transfer = Move(from, to, 30.25m);

        Assert.Equal(69.75m, from.Balance);
        Assert.Equal(35.25m, to.Balance);
        Assert.Equal(2, transfer.Entries.Count);
        Assert.Equal(0m, transfer.Entries.Sum(e => e.Amount));
        Assert.Equal((from.Id, -30.25m, 69.75m), (transfer.Entries[0].AccountId, transfer.Entries[0].Amount, transfer.Entries[0].BalanceAfter));
        Assert.Equal((to.Id, 30.25m, 35.25m), (transfer.Entries[1].AccountId, transfer.Entries[1].Amount, transfer.Entries[1].BalanceAfter));
        Assert.Equal("TRY", transfer.Currency);
    }

    [Fact]
    public void Can_spend_the_whole_balance_but_not_a_kurus_more()
    {
        var (from, to) = (Account(100m), Account(0m));

        Move(from, to, 100m);
        Assert.Equal(0m, from.Balance);

        var e = Assert.Throws<InsufficientFundsException>(() => Move(from, to, 0.0001m));
        Assert.Equal("insufficient_funds", e.Code);
    }

    [Fact]
    public void A_rejected_transfer_changes_nothing()
    {
        var (from, to) = (Account(10m), Account(0m));

        Assert.Throws<InsufficientFundsException>(() => Move(from, to, 11m));

        Assert.Equal(10m, from.Balance);
        Assert.Equal(0m, to.Balance);
    }

    [Fact]
    public void Treasury_account_may_go_negative()
    {
        var treasury = Account(0m, system: true);
        var customer = Account(0m);

        Move(treasury, customer, 500m);

        Assert.Equal(-500m, treasury.Balance);
        Assert.Equal(500m, customer.Balance);
    }

    [Fact]
    public void Rejects_transfers_between_currencies()
    {
        var e = Assert.Throws<CurrencyMismatchException>(() => Move(Account(100m, "TRY"), Account(0m, "USD"), 1m));
        Assert.Equal("currency_mismatch", e.Code);
    }

    [Fact]
    public void Rejects_a_transfer_to_the_same_account()
    {
        var account = Account(100m);
        Assert.Throws<SameAccountException>(() => Move(account, account, 1m));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("0.00001")]          // more than 4 decimal places
    [InlineData("1000000000000")]    // above the supported maximum
    public void Rejects_invalid_amounts(string amount) =>
        Assert.Throws<InvalidAmountException>(() => Move(Account(100m), Account(0m), decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)));
}
