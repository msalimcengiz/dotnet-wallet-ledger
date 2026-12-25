namespace Ledger.Domain;

/// <summary>
/// A wallet. <see cref="Balance"/> is a cached sum of the account's ledger entries; every change
/// goes through <see cref="Post"/> so the two can never be written separately.
/// </summary>
public sealed class Account
{
    private Account() { }

    public Account(Guid id, string ownerId, string name, string currency, bool isSystem, DateTime createdAt)
    {
        Id = id;
        OwnerId = ownerId;
        Name = name;
        Currency = currency;
        IsSystem = isSystem;
        CreatedAt = createdAt;
    }

    public Guid Id { get; private set; }
    public string OwnerId { get; private set; } = "";
    public string Name { get; private set; } = "";
    public string Currency { get; private set; } = "";
    public decimal Balance { get; private set; }

    /// <summary>System accounts (the treasury) are the other side of deposits and may go negative.</summary>
    public bool IsSystem { get; private set; }
    public DateTime CreatedAt { get; private set; }

    /// <summary>SQL Server rowversion; the optimistic concurrency token.</summary>
    public byte[] RowVersion { get; private set; } = [];

    /// <summary>Applies a signed amount and returns the ledger entry that records it.</summary>
    internal LedgerEntry Post(Guid transferId, decimal signedAmount, DateTime at)
    {
        if (signedAmount < 0 && !IsSystem && Balance + signedAmount < 0)
            throw new InsufficientFundsException(Id);

        Balance += signedAmount;
        return new LedgerEntry(transferId, Id, signedAmount, Balance, at);
    }
}
