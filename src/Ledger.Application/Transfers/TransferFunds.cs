using FluentValidation;
using Ledger.Domain;
using Microsoft.Extensions.Logging;

namespace Ledger.Application.Transfers;

/// <param name="ActorId">The authenticated user. Must own the source account unless <paramref name="IsDeposit"/>.</param>
/// <param name="IsDeposit">Deposits are transfers out of the treasury account; only tellers may create them.</param>
public sealed record TransferFunds(
    string ActorId, Guid FromAccountId, Guid ToAccountId, decimal Amount,
    string IdempotencyKey, string? Reference, TransferStrategy Strategy, bool IsDeposit = false);

public sealed record TransferOutcome(TransferDto Transfer, bool Replayed, int Attempts);

public sealed class TransferFundsValidator : AbstractValidator<TransferFunds>
{
    public TransferFundsValidator()
    {
        RuleFor(x => x.Amount).GreaterThan(0).PrecisionScale(16, 4, ignoreTrailingZeros: true);
        RuleFor(x => x.ToAccountId).NotEqual(x => x.FromAccountId).WithMessage("Source and destination accounts must differ.");
        RuleFor(x => x.IdempotencyKey).NotEmpty().MaximumLength(100);
        RuleFor(x => x.Reference).MaximumLength(140);
    }
}

public sealed class TransferOptions
{
    /// <summary>Attempts per request before giving up with 409. The client may retry with the same key.</summary>
    public int MaxAttempts { get; set; } = 8;
    public int BaseDelayMs { get; set; } = 4;
    public int MaxDelayMs { get; set; } = 200;
}

public sealed class TransferFundsHandler(
    IEnumerable<ITransferExecutor> executors,
    ILedgerQueries queries,
    LedgerMetrics metrics,
    TransferOptions options,
    ILogger<TransferFundsHandler> logger) : ICommandHandler<TransferFunds, TransferOutcome>
{
    private readonly Dictionary<TransferStrategy, ITransferExecutor> _executors = executors.ToDictionary(e => e.Strategy);

    public async Task<TransferOutcome> HandleAsync(TransferFunds command, CancellationToken ct)
    {
        var preflight = await queries.PreflightAsync(command.ActorId, command.IdempotencyKey, command.FromAccountId, command.ToAccountId, ct);

        // A retry of a request that already went through gets the original result, whatever the balance is now.
        if (preflight.Existing is { } existing)
        {
            EnsureSameRequest(existing, command);
            metrics.Transfer(command.Strategy, "replayed");
            return new TransferOutcome(existing, Replayed: true, Attempts: 0);
        }

        var from = preflight.From ?? throw new NotFoundException("Source account");
        if (command.IsDeposit ? !from.IsSystem : from.IsSystem || from.OwnerId != command.ActorId)
            throw new ForbiddenException("You can only transfer from your own accounts.");
        if (preflight.To is null) throw new NotFoundException("Destination account");

        var request = new TransferRequest(
            Guid.CreateVersion7(), command.FromAccountId, command.ToAccountId, command.Amount, from.Currency,
            command.ActorId, command.IdempotencyKey, command.Reference);
        var executor = _executors[command.Strategy];

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var written = await executor.ExecuteAsync(request, ct);
                metrics.Transfer(command.Strategy, "completed");
                return new TransferOutcome(written, Replayed: false, attempt);
            }
            catch (DuplicateIdempotencyKeyException)
            {
                // A concurrent request with the same key won. Its result is this request's result.
                var winner = await queries.FindTransferByKeyAsync(command.ActorId, command.IdempotencyKey, ct)
                             ?? throw new InvalidOperationException("Duplicate key reported but no transfer found.");
                EnsureSameRequest(winner, command);
                metrics.Transfer(command.Strategy, "replayed");
                return new TransferOutcome(winner, Replayed: true, attempt);
            }
            catch (DomainException e)
            {
                metrics.Transfer(command.Strategy, e.Code);
                throw;
            }
            catch (Exception e) when (e is ConcurrencyConflictException or TransientStoreException)
            {
                var reason = e is TransientStoreException t ? t.Reason : "rowversion";
                if (attempt >= options.MaxAttempts)
                {
                    metrics.Transfer(command.Strategy, "retries_exhausted");
                    logger.LogWarning("Transfer {TransferId} gave up after {Attempts} attempts ({Reason})", request.TransferId, attempt, reason);
                    throw new RetriesExhaustedException(attempt, e);
                }
                metrics.Retry(command.Strategy, reason);
                await Task.Delay(Backoff(attempt), ct);
            }
        }
    }

    private static void EnsureSameRequest(TransferDto existing, TransferFunds command)
    {
        if (existing.FromAccountId != command.FromAccountId || existing.ToAccountId != command.ToAccountId || existing.Amount != command.Amount)
            throw new IdempotencyKeyReuseException();
    }

    // Exponential backoff with full jitter, so requests that collided once do not collide again in step.
    private TimeSpan Backoff(int attempt)
    {
        var cap = Math.Min(options.MaxDelayMs, options.BaseDelayMs * (1 << Math.Min(attempt, 10)));
        return TimeSpan.FromMilliseconds(Random.Shared.Next(0, cap + 1));
    }
}
