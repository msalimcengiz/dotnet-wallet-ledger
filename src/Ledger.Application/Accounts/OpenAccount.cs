using FluentValidation;
using Ledger.Domain;

namespace Ledger.Application.Accounts;

public sealed record OpenAccount(string OwnerId, string Name, string Currency);

public sealed class OpenAccountValidator : AbstractValidator<OpenAccount>
{
    public static readonly string[] Currencies = ["TRY", "USD", "EUR"];

    public OpenAccountValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(80);
        RuleFor(x => x.Currency).Must(c => Currencies.Contains(c)).WithMessage("Currency must be one of TRY, USD, EUR.");
    }
}

public sealed class OpenAccountHandler(IAccountWriter accounts, IClock clock) : ICommandHandler<OpenAccount, AccountDto>
{
    public async Task<AccountDto> HandleAsync(OpenAccount command, CancellationToken ct)
    {
        var account = new Account(Guid.CreateVersion7(), command.OwnerId, command.Name.Trim(), command.Currency, isSystem: false, clock.UtcNow);
        await accounts.AddAsync(account, ct);
        return new AccountDto(account.Id, account.OwnerId, account.Name, account.Currency, account.Balance, account.IsSystem, account.CreatedAt);
    }
}
