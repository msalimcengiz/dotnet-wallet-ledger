using System.Data;
using Dapper;
using Ledger.Application;
using Ledger.Domain;
using Ledger.Infrastructure.Persistence;
using Ledger.Infrastructure.Queries;
using Microsoft.Data.SqlClient;

namespace Ledger.Infrastructure.Transfers;

/// <summary>
/// The whole transfer in one round trip: dbo.usp_Transfer locks both rows in id order, checks the
/// rules, updates the balances and writes the transfer with its two entries. See the migration
/// AddTransferProcedure for the T-SQL.
/// </summary>
internal sealed class StoredProcedureTransferExecutor(SqlConnectionFactory connections, IClock clock) : ITransferExecutor
{
    public TransferStrategy Strategy => TransferStrategy.StoredProcedure;

    public Task<TransferDto> ExecuteAsync(TransferRequest r, CancellationToken ct) => SqlErrors.GuardAsync(r, async () =>
    {
        Transfer.EnsureValidAmount(r.Amount);
        if (r.FromAccountId == r.ToAccountId) throw new SameAccountException();

        var now = clock.UtcNow;
        await using SqlConnection conn = connections.Create();
        var args = new DynamicParameters(new
        {
            r.TransferId, r.FromAccountId, r.ToAccountId, r.Amount,
            r.InitiatedBy, r.IdempotencyKey, r.Reference,
        });
        // Dapper sends DateTime as the legacy datetime type (3.33 ms steps) unless told otherwise.
        args.Add("Now", now, DbType.DateTime2);
        var currency = await conn.ExecuteScalarAsync<string>(new CommandDefinition(
            "dbo.usp_Transfer", args, commandType: CommandType.StoredProcedure, cancellationToken: ct));

        return new TransferDto(r.TransferId, r.FromAccountId, r.ToAccountId, r.Amount, currency!, r.InitiatedBy, r.IdempotencyKey, r.Reference, now);
    });
}
