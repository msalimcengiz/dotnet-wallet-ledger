using Dapper;
using Ledger.Application;
using Microsoft.Data.SqlClient;

namespace Ledger.Infrastructure.Queries;

public sealed class SqlConnectionFactory(string connectionString)
{
    public SqlConnection Create() => new(connectionString);
}

/// <summary>Read side: hand-written SQL through Dapper, straight into DTOs. No change tracking, no entities.</summary>
internal sealed class DapperLedgerQueries(SqlConnectionFactory connections) : ILedgerQueries
{
    private const string AccountColumns = "Id, OwnerId, Name, Currency, Balance, IsSystem, CreatedAt";
    private const string TransferColumns = "Id, FromAccountId, ToAccountId, Amount, Currency, InitiatedBy, IdempotencyKey, Reference, CreatedAt";

    public async Task<AccountDto?> GetAccountAsync(Guid id, CancellationToken ct)
    {
        await using var conn = connections.Create();
        return await conn.QuerySingleOrDefaultAsync<AccountDto>(Cmd($"SELECT {AccountColumns} FROM Accounts WHERE Id = @id", new { id }, ct));
    }

    public async Task<IReadOnlyList<AccountDto>> ListAccountsAsync(string ownerId, CancellationToken ct)
    {
        await using var conn = connections.Create();
        return (await conn.QueryAsync<AccountDto>(Cmd(
            $"SELECT {AccountColumns} FROM Accounts WHERE OwnerId = @ownerId ORDER BY CreatedAt, Id", new { ownerId }, ct))).AsList();
    }

    public async Task<TransferDto?> GetTransferAsync(Guid id, CancellationToken ct)
    {
        await using var conn = connections.Create();
        return await conn.QuerySingleOrDefaultAsync<TransferDto>(Cmd($"SELECT {TransferColumns} FROM Transfers WHERE Id = @id", new { id }, ct));
    }

    public async Task<TransferDto?> FindTransferByKeyAsync(string initiatedBy, string idempotencyKey, CancellationToken ct)
    {
        await using var conn = connections.Create();
        return await conn.QuerySingleOrDefaultAsync<TransferDto>(Cmd(
            $"SELECT {TransferColumns} FROM Transfers WHERE InitiatedBy = @initiatedBy AND IdempotencyKey = @idempotencyKey",
            new { initiatedBy, idempotencyKey }, ct));
    }

    public async Task<TransferPreflight> PreflightAsync(string initiatedBy, string idempotencyKey, Guid fromAccountId, Guid toAccountId, CancellationToken ct)
    {
        await using var conn = connections.Create();
        await using var grid = await conn.QueryMultipleAsync(Cmd(
            $"""
             SELECT {TransferColumns} FROM Transfers WHERE InitiatedBy = @initiatedBy AND IdempotencyKey = @idempotencyKey;
             SELECT {AccountColumns} FROM Accounts WHERE Id IN (@fromAccountId, @toAccountId);
             """,
            new { initiatedBy, idempotencyKey, fromAccountId, toAccountId }, ct));
        var existing = await grid.ReadSingleOrDefaultAsync<TransferDto>();
        var accounts = (await grid.ReadAsync<AccountDto>()).AsList();
        return new TransferPreflight(existing, accounts.Find(a => a.Id == fromAccountId), accounts.Find(a => a.Id == toAccountId));
    }

    public async Task<StatementPage> GetStatementAsync(Guid accountId, long? before, int limit, CancellationToken ct)
    {
        await using var conn = connections.Create();
        // Keyset pagination: "entries older than the last one you saw". Cost does not grow with page number.
        var rows = (await conn.QueryAsync<StatementLine>(Cmd(
            """
            SELECT TOP (@take) e.Id AS EntryId, e.TransferId, e.Amount, e.BalanceAfter, t.Reference, e.CreatedAt
            FROM LedgerEntries e
            JOIN Transfers t ON t.Id = e.TransferId
            WHERE e.AccountId = @accountId AND (@before IS NULL OR e.Id < @before)
            ORDER BY e.Id DESC
            """,
            new { accountId, before, take = limit + 1 }, ct))).AsList();

        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(limit);
        return new StatementPage(rows, hasMore ? rows[^1].EntryId : null);
    }

    public async Task<TrialBalance> GetTrialBalanceAsync(CancellationToken ct)
    {
        await using var conn = connections.Create();
        return await conn.QuerySingleAsync<TrialBalance>(Cmd(
            """
            SELECT
              (SELECT COALESCE(SUM(Amount), 0) FROM LedgerEntries) AS EntriesSum,
              (SELECT COALESCE(SUM(Balance), 0) FROM Accounts) AS BalancesSum,
              (SELECT COUNT(*) FROM (SELECT TransferId FROM LedgerEntries GROUP BY TransferId
                                     HAVING SUM(Amount) <> 0 OR COUNT(*) <> 2) x) AS UnbalancedTransfers,
              (SELECT COUNT(*) FROM Accounts a
                WHERE a.Balance <> COALESCE((SELECT SUM(e.Amount) FROM LedgerEntries e WHERE e.AccountId = a.Id), 0)) AS AccountsOutOfSync,
              (SELECT COUNT(*) FROM Accounts WHERE IsSystem = 0 AND Balance < 0) AS NegativeAccounts,
              (SELECT COUNT_BIG(*) FROM Transfers) AS Transfers,
              (SELECT COUNT_BIG(*) FROM LedgerEntries) AS Entries
            """, null, ct, timeout: 120));
    }

    private static CommandDefinition Cmd(string sql, object? args, CancellationToken ct, int? timeout = null) =>
        new(sql, args, commandTimeout: timeout, cancellationToken: ct);
}
