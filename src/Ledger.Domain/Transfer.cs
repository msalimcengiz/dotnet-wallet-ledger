namespace Ledger.Domain;

/// <summary>
/// A movement of money between two accounts, recorded as two ledger entries that sum to zero
/// (double-entry bookkeeping). Transfers are immutable once written.
/// </summary>
public sealed class Transfer
{
    private readonly List<LedgerEntry> _entries = [];

    private Transfer() { }

    public Guid Id { get; private set; }
    public Guid FromAccountId { get; private set; }
    public Guid ToAccountId { get; private set; }
    public decimal Amount { get; private set; }
    public string Currency { get; private set; } = "";
    public string InitiatedBy { get; private set; } = "";
    public string IdempotencyKey { get; private set; } = "";
    public string? Reference { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public IReadOnlyList<LedgerEntry> Entries => _entries;

    public static Transfer Execute(
        Guid id, Account from, Account to, decimal amount,
        string initiatedBy, string idempotencyKey, string? reference, DateTime at)
    {
        EnsureValidAmount(amount);
        if (from.Id == to.Id) throw new SameAccountException();
        if (from.Currency != to.Currency) throw new CurrencyMismatchException(from.Currency, to.Currency);

        var transfer = new Transfer
        {
            Id = id,
            FromAccountId = from.Id,
            ToAccountId = to.Id,
            Amount = amount,
            Currency = from.Currency,
            InitiatedBy = initiatedBy,
            IdempotencyKey = idempotencyKey,
            Reference = reference,
            CreatedAt = at,
        };
        transfer._entries.Add(from.Post(id, -amount, at));
        transfer._entries.Add(to.Post(id, amount, at));
        return transfer;
    }

    public static void EnsureValidAmount(decimal amount)
    {
        if (amount <= 0 || decimal.Round(amount, 4) != amount || amount > 999_999_999_999m)
            throw new InvalidAmountException();
    }
}
