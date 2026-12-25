using Ledger.Domain;

namespace Ledger.Application;

public interface ICommandHandler<in TCommand, TResult>
{
    Task<TResult> HandleAsync(TCommand command, CancellationToken ct);
}

public interface IClock
{
    DateTime UtcNow { get; }
}

public sealed class SystemClock : IClock
{
    public DateTime UtcNow => DateTime.UtcNow;
}

/// <summary>How a transfer takes its locks. All three produce the same rows.</summary>
public enum TransferStrategy
{
    /// <summary>EF Core, rowversion check on save; a lost race is retried.</summary>
    Optimistic,
    /// <summary>EF Core inside a transaction that takes UPDLOCK row locks in a fixed order first.</summary>
    Pessimistic,
    /// <summary>One round trip to the dbo.usp_Transfer stored procedure.</summary>
    StoredProcedure,
}

public sealed record TransferRequest(
    Guid TransferId, Guid FromAccountId, Guid ToAccountId, decimal Amount, string Currency,
    string InitiatedBy, string IdempotencyKey, string? Reference);

/// <summary>Writes one transfer atomically. Implementations live in the infrastructure layer.</summary>
public interface ITransferExecutor
{
    TransferStrategy Strategy { get; }
    Task<TransferDto> ExecuteAsync(TransferRequest request, CancellationToken ct);
}

public sealed record AccountDto(Guid Id, string OwnerId, string Name, string Currency, decimal Balance, bool IsSystem, DateTime CreatedAt);

public sealed record TransferDto(
    Guid Id, Guid FromAccountId, Guid ToAccountId, decimal Amount, string Currency,
    string InitiatedBy, string IdempotencyKey, string? Reference, DateTime CreatedAt);

/// <summary>Everything a transfer needs to know before it starts, read in one round trip.</summary>
public sealed record TransferPreflight(TransferDto? Existing, AccountDto? From, AccountDto? To);

public sealed record StatementLine(long EntryId, Guid TransferId, decimal Amount, decimal BalanceAfter, string? Reference, DateTime CreatedAt);

public sealed record StatementPage(IReadOnlyList<StatementLine> Items, long? NextBefore);

public sealed record TrialBalance(
    decimal EntriesSum, decimal BalancesSum, int UnbalancedTransfers, int AccountsOutOfSync, int NegativeAccounts, long Transfers, long Entries);

/// <summary>Read side. Implemented with Dapper against the same database.</summary>
public interface ILedgerQueries
{
    Task<AccountDto?> GetAccountAsync(Guid id, CancellationToken ct);
    Task<IReadOnlyList<AccountDto>> ListAccountsAsync(string ownerId, CancellationToken ct);
    Task<TransferDto?> GetTransferAsync(Guid id, CancellationToken ct);
    Task<TransferPreflight> PreflightAsync(string initiatedBy, string idempotencyKey, Guid fromAccountId, Guid toAccountId, CancellationToken ct);
    Task<TransferDto?> FindTransferByKeyAsync(string initiatedBy, string idempotencyKey, CancellationToken ct);
    Task<StatementPage> GetStatementAsync(Guid accountId, long? before, int limit, CancellationToken ct);
    Task<TrialBalance> GetTrialBalanceAsync(CancellationToken ct);
}

public interface IAccountWriter
{
    Task AddAsync(Account account, CancellationToken ct);
}

// Failures the infrastructure layer translates database errors into.

/// <summary>Another transaction changed an account between read and write (rowversion mismatch).</summary>
public sealed class ConcurrencyConflictException(Exception inner) : Exception("Concurrent update detected.", inner);

/// <summary>The database chose this transaction as a deadlock victim, or the connection dropped mid-flight.</summary>
public sealed class TransientStoreException(string reason, Exception inner) : Exception(reason, inner)
{
    public string Reason { get; } = reason;
}

/// <summary>The unique index on (InitiatedBy, IdempotencyKey) rejected a second write of the same request.</summary>
public sealed class DuplicateIdempotencyKeyException(Exception inner) : Exception("Idempotency key already used.", inner);

public sealed class NotFoundException(string what) : Exception($"{what} was not found.");

public sealed class ForbiddenException(string message) : Exception(message);

/// <summary>The same idempotency key was reused with a different request body.</summary>
public sealed class IdempotencyKeyReuseException() : Exception("This Idempotency-Key was already used with a different request.");

/// <summary>The transfer kept losing races and the retry budget ran out. Safe to retry with the same key.</summary>
public sealed class RetriesExhaustedException(int attempts, Exception inner)
    : Exception($"Transfer did not succeed after {attempts} attempts.", inner);
