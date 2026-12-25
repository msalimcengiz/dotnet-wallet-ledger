using FluentValidation;
using Microsoft.Extensions.DependencyInjection;

namespace Ledger.Application;

/// <summary>Validates a command (when a validator is registered) and hands it to its handler.</summary>
public sealed class CommandDispatcher(IServiceProvider services)
{
    public async Task<TResult> SendAsync<TCommand, TResult>(TCommand command, CancellationToken ct)
    {
        if (services.GetService<IValidator<TCommand>>() is { } validator)
            await validator.ValidateAndThrowAsync(command, ct);
        return await services.GetRequiredService<ICommandHandler<TCommand, TResult>>().HandleAsync(command, ct);
    }
}

public static class ApplicationServices
{
    public static IServiceCollection AddLedgerApplication(this IServiceCollection services)
    {
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<LedgerMetrics>();
        services.AddScoped<CommandDispatcher>();
        services.AddScoped<ICommandHandler<Transfers.TransferFunds, Transfers.TransferOutcome>, Transfers.TransferFundsHandler>();
        services.AddScoped<ICommandHandler<Accounts.OpenAccount, AccountDto>, Accounts.OpenAccountHandler>();
        services.AddSingleton<IValidator<Transfers.TransferFunds>, Transfers.TransferFundsValidator>();
        services.AddSingleton<IValidator<Accounts.OpenAccount>, Accounts.OpenAccountValidator>();
        return services;
    }
}
