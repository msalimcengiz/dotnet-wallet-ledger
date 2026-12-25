using Ledger.Application;
using Ledger.Domain;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Infrastructure.Persistence;

/// <summary>Turns SQL Server error numbers into the failures the application layer understands.</summary>
internal static class SqlErrors
{
    public const int CurrencyMismatch = 50001;
    public const int InsufficientFunds = 50002;
    public const int AccountNotFound = 50404;

    // Timeouts, dropped connections, server shutting down, failover in progress.
    private static readonly HashSet<int> Connection = [-2, -1, 2, 53, 64, 121, 233, 596, 6005, 10053, 10054, 10060, 10061, 10928, 10929, 17142, 40197, 40501, 40613];

    public static Exception Translate(Exception e, TransferRequest request)
    {
        if (e is DbUpdateConcurrencyException) return new ConcurrencyConflictException(e);

        // EF wraps the SqlException once (DbUpdateException) or twice ("likely due to a transient failure").
        SqlException? sql = null;
        for (var inner = e; inner is not null && sql is null; inner = inner.InnerException) sql = inner as SqlException;
        if (sql is null) return e;

        return sql.Number switch
        {
            1205 => new TransientStoreException("deadlock", e),
            2601 or 2627 when sql.Message.Contains("Transfers") => new DuplicateIdempotencyKeyException(e),
            CurrencyMismatch => new DomainException("currency_mismatch", "Cannot move money between accounts in different currencies."),
            InsufficientFunds => new InsufficientFundsException(request.FromAccountId),
            AccountNotFound => new NotFoundException("Account"),
            _ when Connection.Contains(sql.Number) || sql.Class >= 20 => new TransientStoreException("connection", e),
            _ => e,
        };
    }

    public static async Task<T> GuardAsync<T>(TransferRequest request, Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (Exception e) when (e is not (DomainException or NotFoundException or OperationCanceledException))
        {
            var translated = Translate(e, request);
            if (ReferenceEquals(translated, e)) throw;
            throw translated;
        }
    }
}
