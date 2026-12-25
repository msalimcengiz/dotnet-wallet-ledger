using System.Security.Claims;
using Ledger.Api.Auth;
using Ledger.Application;
using Ledger.Application.Accounts;
using Ledger.Application.Transfers;
using Ledger.Domain;
using Microsoft.AspNetCore.Mvc;

namespace Ledger.Api.Endpoints;

public sealed record OpenAccountBody(string Name, string Currency);

public sealed record TransferBody(Guid FromAccountId, Guid ToAccountId, decimal Amount, string? Reference);

public sealed record DepositBody(Guid AccountId, decimal Amount, string? Reference);

public sealed class LedgerOptions
{
    public TransferStrategy DefaultStrategy { get; set; } = TransferStrategy.Pessimistic;

    /// <summary>Lets a request pick its strategy with the X-Ledger-Strategy header. For benchmarks and demos.</summary>
    public bool AllowStrategyOverride { get; set; }
    public int MaxAttempts { get; set; } = 8;
}

public static class LedgerEndpoints
{
    public const string StrategyHeader = "X-Ledger-Strategy";

    public static void MapLedger(this IEndpointRouteBuilder app)
    {
        var accounts = app.MapGroup("/accounts").WithTags("Accounts").RequireAuthorization();

        accounts.MapPost("/", async (OpenAccountBody body, ClaimsPrincipal user, CommandDispatcher dispatcher, CancellationToken ct) =>
        {
            var account = await dispatcher.SendAsync<OpenAccount, AccountDto>(new OpenAccount(user.Id(), body.Name ?? "", body.Currency ?? ""), ct);
            return Results.Created($"/accounts/{account.Id}", account);
        }).WithSummary("Open an account in TRY, USD or EUR");

        accounts.MapGet("/", (ClaimsPrincipal user, ILedgerQueries queries, CancellationToken ct) =>
            queries.ListAccountsAsync(user.Id(), ct)).WithSummary("List your accounts");

        accounts.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, ILedgerQueries queries, CancellationToken ct) =>
            Results.Ok(await ReadableAccountAsync(id, user, queries, ct))).WithSummary("Get one account with its balance");

        accounts.MapGet("/{id:guid}/statement", async (
            Guid id, long? before, int? limit, ClaimsPrincipal user, ILedgerQueries queries, CancellationToken ct) =>
        {
            await ReadableAccountAsync(id, user, queries, ct);
            return Results.Ok(await queries.GetStatementAsync(id, before, Math.Clamp(limit ?? 50, 1, 200), ct));
        }).WithSummary("Ledger entries of an account, newest first; pass nextBefore as before to get the next page");

        var transfers = app.MapGroup("/transfers").WithTags("Transfers").RequireAuthorization();

        transfers.MapPost("/", async (
            TransferBody body, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            HttpContext http, CommandDispatcher dispatcher, LedgerOptions options, CancellationToken ct) =>
        {
            var command = new TransferFunds(http.User.Id(), body.FromAccountId, body.ToAccountId, body.Amount,
                idempotencyKey ?? "", body.Reference, Strategy(http, options));
            return ToResult(http, await dispatcher.SendAsync<TransferFunds, TransferOutcome>(command, ct));
        }).WithSummary("Move money between two accounts. Requires an Idempotency-Key header; retrying with the same key is safe.");

        transfers.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, ILedgerQueries queries, CancellationToken ct) =>
        {
            var transfer = await queries.GetTransferAsync(id, ct) ?? throw new NotFoundException("Transfer");
            if (transfer.InitiatedBy != user.Id() && !user.IsInRole(Roles.Teller))
            {
                var mine = await queries.ListAccountsAsync(user.Id(), ct);
                if (!mine.Any(a => a.Id == transfer.FromAccountId || a.Id == transfer.ToAccountId))
                    throw new NotFoundException("Transfer");
            }
            return Results.Ok(transfer);
        }).WithSummary("Get one transfer");

        app.MapPost("/deposits", async (
            DepositBody body, [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
            HttpContext http, CommandDispatcher dispatcher, ILedgerQueries queries, LedgerOptions options, CancellationToken ct) =>
        {
            var account = await queries.GetAccountAsync(body.AccountId, ct) ?? throw new NotFoundException("Account");
            var command = new TransferFunds(http.User.Id(), TreasuryAccounts.ByCurrency[account.Currency], body.AccountId, body.Amount,
                idempotencyKey ?? "", body.Reference, Strategy(http, options), IsDeposit: true);
            return ToResult(http, await dispatcher.SendAsync<TransferFunds, TransferOutcome>(command, ct));
        }).WithTags("Transfers").RequireAuthorization(Roles.Teller)
          .WithSummary("Teller only: put money into an account (a transfer out of the currency's treasury account)");

        app.MapGet("/admin/trial-balance", (ILedgerQueries queries, CancellationToken ct) => queries.GetTrialBalanceAsync(ct))
            .WithTags("Admin").RequireAuthorization(Roles.Teller)
            .WithSummary("Teller only: checks that the books balance (all sums and counts except transfers/entries must be 0)");
    }

    private static string Id(this ClaimsPrincipal user) => user.FindFirstValue("sub") ?? throw new ForbiddenException("Token has no subject.");

    // Someone else's account answers 404, not 403, so account ids cannot be probed.
    private static async Task<AccountDto> ReadableAccountAsync(Guid id, ClaimsPrincipal user, ILedgerQueries queries, CancellationToken ct)
    {
        var account = await queries.GetAccountAsync(id, ct);
        if (account is null || (account.OwnerId != user.Id() && !user.IsInRole(Roles.Teller)))
            throw new NotFoundException("Account");
        return account;
    }

    private static TransferStrategy Strategy(HttpContext http, LedgerOptions options) =>
        options.AllowStrategyOverride
        && http.Request.Headers.TryGetValue(StrategyHeader, out var value)
        && Enum.TryParse<TransferStrategy>(value, ignoreCase: true, out var strategy)
        && Enum.IsDefined(strategy)
            ? strategy
            : options.DefaultStrategy;

    private static IResult ToResult(HttpContext http, TransferOutcome outcome)
    {
        http.Response.Headers["X-Attempts"] = outcome.Attempts.ToString();
        if (!outcome.Replayed) return Results.Created($"/transfers/{outcome.Transfer.Id}", outcome.Transfer);
        http.Response.Headers["Idempotent-Replayed"] = "true";
        return Results.Ok(outcome.Transfer);
    }
}
