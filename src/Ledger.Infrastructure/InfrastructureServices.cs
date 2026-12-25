using Ledger.Application;
using Ledger.Domain;
using Ledger.Infrastructure.Persistence;
using Ledger.Infrastructure.Queries;
using Ledger.Infrastructure.Transfers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Infrastructure;

public static class InfrastructureServices
{
    public static IServiceCollection AddLedgerInfrastructure(this IServiceCollection services, string connectionString)
    {
        services.AddPooledDbContextFactory<LedgerDbContext>(o => o.UseSqlServer(connectionString));
        // Identity and the health check want a scoped context; hand them one from the same pool.
        services.AddScoped(sp => sp.GetRequiredService<IDbContextFactory<LedgerDbContext>>().CreateDbContext());

        services.AddSingleton(new SqlConnectionFactory(connectionString));
        services.AddSingleton<ILedgerQueries, DapperLedgerQueries>();
        services.AddSingleton<ITransferExecutor, OptimisticTransferExecutor>();
        services.AddSingleton<ITransferExecutor, PessimisticTransferExecutor>();
        services.AddSingleton<ITransferExecutor, StoredProcedureTransferExecutor>();
        services.AddScoped<IAccountWriter, AccountWriter>();
        return services;
    }
}

internal sealed class AccountWriter(LedgerDbContext db) : IAccountWriter
{
    public async Task AddAsync(Account account, CancellationToken ct)
    {
        db.Accounts.Add(account);
        await db.SaveChangesAsync(ct);
    }
}
