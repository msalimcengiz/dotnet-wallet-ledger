using System.Data;
using System.Data.SqlTypes;
using Ledger.Application;
using Ledger.Domain;
using Ledger.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ledger.Infrastructure.Transfers;

internal static class TransferMapping
{
    public static TransferDto ToDto(this Transfer t) => new(
        t.Id, t.FromAccountId, t.ToAccountId, t.Amount, t.Currency, t.InitiatedBy, t.IdempotencyKey, t.Reference, t.CreatedAt);

    public static Transfer Apply(TransferRequest r, Account? from, Account? to, DateTime now)
    {
        if (from is null || to is null) throw new NotFoundException("Account");
        return Transfer.Execute(r.TransferId, from, to, r.Amount, r.InitiatedBy, r.IdempotencyKey, r.Reference, now);
    }
}

/// <summary>
/// Reads both accounts without locks and lets SaveChanges compare each row's rowversion:
/// <c>UPDATE ... WHERE Id = @id AND RowVersion = @read</c>. If another transfer got there first,
/// zero rows match, EF throws, nothing is written and the handler retries with fresh data.
/// </summary>
/// <remarks>
/// The balances are saved before the transfer rows, in two steps of one transaction. In a single
/// SaveChanges EF sends the UPDATEs and INSERTs as one batch and only looks at the row counts
/// afterwards, so a request that had already lost the race went on to INSERT, and that INSERT's
/// foreign-key check waited on the winner's row lock while the winner waited on the loser's index
/// key: a deadlock, which SQL Server may take up to 5 seconds to notice. Saving the balances first
/// means a loser finds out and rolls back before it holds anything another transfer needs.
/// </remarks>
internal sealed class OptimisticTransferExecutor(IDbContextFactory<LedgerDbContext> factory, IClock clock) : ITransferExecutor
{
    public TransferStrategy Strategy => TransferStrategy.Optimistic;

    public Task<TransferDto> ExecuteAsync(TransferRequest request, CancellationToken ct) => SqlErrors.GuardAsync(request, async () =>
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var accounts = await db.Accounts
            .Where(a => a.Id == request.FromAccountId || a.Id == request.ToAccountId)
            .ToListAsync(ct);

        var transfer = TransferMapping.Apply(request,
            accounts.Find(a => a.Id == request.FromAccountId), accounts.Find(a => a.Id == request.ToAccountId), clock.UtcNow);

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await db.SaveChangesAsync(ct);   // 2 UPDATEs guarded by rowversion
        db.Transfers.Add(transfer);
        await db.SaveChangesAsync(ct);   // the transfer and its 2 entries
        await tx.CommitAsync(ct);
        return transfer.ToDto();
    });
}

/// <summary>
/// Takes an update lock on both account rows before reading them, always in the same order
/// (smaller id first) so two opposite transfers queue up instead of deadlocking.
/// </summary>
internal sealed class PessimisticTransferExecutor(IDbContextFactory<LedgerDbContext> factory, IClock clock) : ITransferExecutor
{
    public TransferStrategy Strategy => TransferStrategy.Pessimistic;

    public Task<TransferDto> ExecuteAsync(TransferRequest request, CancellationToken ct) => SqlErrors.GuardAsync(request, async () =>
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);

        // SqlGuid compares the way SQL Server does (not the way Guid does), so this is the same
        // order usp_Transfer uses and the two strategies can run side by side.
        var (first, second) = new SqlGuid(request.FromAccountId).CompareTo(new SqlGuid(request.ToAccountId)) < 0
            ? (request.FromAccountId, request.ToAccountId)
            : (request.ToAccountId, request.FromAccountId);
        var a = await LockAsync(db, first, ct);
        var b = await LockAsync(db, second, ct);

        var transfer = TransferMapping.Apply(request,
            a?.Id == request.FromAccountId ? a : b, a?.Id == request.ToAccountId ? a : b, clock.UtcNow);
        db.Transfers.Add(transfer);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return transfer.ToDto();
    });

    private static Task<Account?> LockAsync(LedgerDbContext db, Guid id, CancellationToken ct) =>
        db.Accounts.FromSqlInterpolated($"SELECT * FROM Accounts WITH (UPDLOCK, ROWLOCK) WHERE Id = {id}").SingleOrDefaultAsync(ct);
}
