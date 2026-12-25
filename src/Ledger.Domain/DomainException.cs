namespace Ledger.Domain;

/// <summary>A business rule was violated. <see cref="Code"/> is stable and part of the API contract.</summary>
public class DomainException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class InsufficientFundsException(Guid accountId)
    : DomainException("insufficient_funds", $"Account {accountId} does not have enough funds.");

public sealed class CurrencyMismatchException(string from, string to)
    : DomainException("currency_mismatch", $"Cannot move money between {from} and {to} accounts.");

public sealed class SameAccountException()
    : DomainException("same_account", "Source and destination accounts must differ.");

public sealed class InvalidAmountException()
    : DomainException("invalid_amount", "Amount must be positive and have at most 4 decimal places.");
