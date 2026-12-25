namespace Ledger.Domain;

/// <summary>One side of a transfer. Negative amounts are debits, positive amounts are credits.</summary>
public sealed class LedgerEntry
{
    private LedgerEntry() { }

    internal LedgerEntry(Guid transferId, Guid accountId, decimal amount, decimal balanceAfter, DateTime createdAt)
    {
        TransferId = transferId;
        AccountId = accountId;
        Amount = amount;
        BalanceAfter = balanceAfter;
        CreatedAt = createdAt;
    }

    public long Id { get; private set; }
    public Guid TransferId { get; private set; }
    public Guid AccountId { get; private set; }
    public decimal Amount { get; private set; }
    public decimal BalanceAfter { get; private set; }
    public DateTime CreatedAt { get; private set; }
}
