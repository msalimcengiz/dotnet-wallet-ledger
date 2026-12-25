using System.Diagnostics.Metrics;
using Ledger.Application;
using Ledger.Application.Transfers;
using Ledger.Domain;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ledger.UnitTests;

public class TransferFundsHandlerTests
{
    private static readonly Guid From = Guid.NewGuid(), To = Guid.NewGuid();
    private readonly FakeQueries _queries = new();
    private readonly FakeExecutor _executor = new();

    private TransferFundsHandler Handler(int maxAttempts = 5) => new(
        [_executor], _queries, new LedgerMetrics(new TestMeterFactory()),
        new TransferOptions { MaxAttempts = maxAttempts, BaseDelayMs = 0, MaxDelayMs = 0 },
        NullLogger<TransferFundsHandler>.Instance);

    private static TransferFunds Command(decimal amount = 10m, string actor = "alice", bool deposit = false) =>
        new(actor, From, To, amount, "key-1", null, TransferStrategy.Optimistic, deposit);

    public TransferFundsHandlerTests()
    {
        _queries.From = new AccountDto(From, "alice", "main", "TRY", 100m, false, DateTime.UtcNow);
        _queries.To = new AccountDto(To, "bob", "main", "TRY", 0m, false, DateTime.UtcNow);
    }

    [Fact]
    public async Task Executes_once_when_nothing_goes_wrong()
    {
        var outcome = await Handler().HandleAsync(Command(), default);

        Assert.False(outcome.Replayed);
        Assert.Equal(1, outcome.Attempts);
        Assert.Equal(1, _executor.Calls);
    }

    [Fact]
    public async Task Retries_lost_races_and_deadlocks_with_the_same_transfer_id()
    {
        _executor.Failures.Enqueue(new ConcurrencyConflictException(new Exception()));
        _executor.Failures.Enqueue(new TransientStoreException("deadlock", new Exception()));

        var outcome = await Handler().HandleAsync(Command(), default);

        Assert.Equal(3, outcome.Attempts);
        Assert.Single(_executor.TransferIds.Distinct());
    }

    [Fact]
    public async Task Gives_up_after_the_retry_budget()
    {
        for (var i = 0; i < 10; i++) _executor.Failures.Enqueue(new ConcurrencyConflictException(new Exception()));

        await Assert.ThrowsAsync<RetriesExhaustedException>(() => Handler(maxAttempts: 3).HandleAsync(Command(), default));

        Assert.Equal(3, _executor.Calls);
    }

    [Fact]
    public async Task Business_rule_failures_are_not_retried()
    {
        _executor.Failures.Enqueue(new InsufficientFundsException(From));

        await Assert.ThrowsAsync<InsufficientFundsException>(() => Handler().HandleAsync(Command(), default));

        Assert.Equal(1, _executor.Calls);
    }

    [Fact]
    public async Task A_repeated_request_returns_the_first_result_without_executing()
    {
        _queries.Existing = new TransferDto(Guid.NewGuid(), From, To, 10m, "TRY", "alice", "key-1", null, DateTime.UtcNow);

        var outcome = await Handler().HandleAsync(Command(), default);

        Assert.True(outcome.Replayed);
        Assert.Equal(_queries.Existing.Id, outcome.Transfer.Id);
        Assert.Equal(0, _executor.Calls);
    }

    [Fact]
    public async Task Losing_the_unique_index_race_returns_the_winner()
    {
        var winner = new TransferDto(Guid.NewGuid(), From, To, 10m, "TRY", "alice", "key-1", null, DateTime.UtcNow);
        _executor.Failures.Enqueue(new DuplicateIdempotencyKeyException(new Exception()));
        _queries.ByKey = winner;

        var outcome = await Handler().HandleAsync(Command(), default);

        Assert.True(outcome.Replayed);
        Assert.Equal(winner.Id, outcome.Transfer.Id);
    }

    [Fact]
    public async Task The_same_key_with_a_different_body_is_rejected()
    {
        _queries.Existing = new TransferDto(Guid.NewGuid(), From, To, 99m, "TRY", "alice", "key-1", null, DateTime.UtcNow);

        await Assert.ThrowsAsync<IdempotencyKeyReuseException>(() => Handler().HandleAsync(Command(amount: 10m), default));
    }

    [Fact]
    public async Task Only_the_owner_can_send_from_an_account()
    {
        await Assert.ThrowsAsync<ForbiddenException>(() => Handler().HandleAsync(Command(actor: "mallory"), default));
        Assert.Equal(0, _executor.Calls);
    }

    [Fact]
    public async Task A_deposit_must_come_from_a_system_account()
    {
        await Assert.ThrowsAsync<ForbiddenException>(() => Handler().HandleAsync(Command(actor: "teller", deposit: true), default));

        _queries.From = _queries.From! with { IsSystem = true, OwnerId = "system" };
        var outcome = await Handler().HandleAsync(Command(actor: "teller", deposit: true), default);
        Assert.False(outcome.Replayed);
    }

    [Fact]
    public async Task Customers_cannot_send_from_a_system_account()
    {
        _queries.From = _queries.From! with { IsSystem = true, OwnerId = "alice" };
        await Assert.ThrowsAsync<ForbiddenException>(() => Handler().HandleAsync(Command(), default));
    }

    [Fact]
    public async Task Unknown_accounts_are_reported()
    {
        _queries.To = null;
        await Assert.ThrowsAsync<NotFoundException>(() => Handler().HandleAsync(Command(), default));
    }

    [Theory]
    [InlineData("0", "key", false)]
    [InlineData("10.12345", "key", false)]
    [InlineData("10", "", false)]
    [InlineData("10.1234", "key", true)]
    [InlineData("10.10", "key", true)]
    public void Validator_checks_amount_and_key(string amount, string key, bool valid)
    {
        var command = Command(decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture)) with { IdempotencyKey = key };
        Assert.Equal(valid, new TransferFundsValidator().Validate(command).IsValid);
    }

    private sealed class FakeExecutor : ITransferExecutor
    {
        public Queue<Exception> Failures { get; } = new();
        public List<Guid> TransferIds { get; } = [];
        public int Calls => TransferIds.Count;
        public TransferStrategy Strategy => TransferStrategy.Optimistic;

        public Task<TransferDto> ExecuteAsync(TransferRequest r, CancellationToken ct)
        {
            TransferIds.Add(r.TransferId);
            if (Failures.TryDequeue(out var failure)) throw failure;
            return Task.FromResult(new TransferDto(r.TransferId, r.FromAccountId, r.ToAccountId, r.Amount, r.Currency, r.InitiatedBy, r.IdempotencyKey, r.Reference, DateTime.UtcNow));
        }
    }

    private sealed class FakeQueries : ILedgerQueries
    {
        public TransferDto? Existing, ByKey;
        public AccountDto? From, To;

        public Task<TransferPreflight> PreflightAsync(string initiatedBy, string idempotencyKey, Guid fromAccountId, Guid toAccountId, CancellationToken ct) =>
            Task.FromResult(new TransferPreflight(Existing, From, To));
        public Task<TransferDto?> FindTransferByKeyAsync(string initiatedBy, string idempotencyKey, CancellationToken ct) => Task.FromResult(ByKey);
        public Task<AccountDto?> GetAccountAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<AccountDto>> ListAccountsAsync(string ownerId, CancellationToken ct) => throw new NotSupportedException();
        public Task<TransferDto?> GetTransferAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<StatementPage> GetStatementAsync(Guid accountId, long? before, int limit, CancellationToken ct) => throw new NotSupportedException();
        public Task<TrialBalance> GetTrialBalanceAsync(CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class TestMeterFactory : IMeterFactory
    {
        public Meter Create(MeterOptions options) => new(options);
        public void Dispose() { }
    }
}
