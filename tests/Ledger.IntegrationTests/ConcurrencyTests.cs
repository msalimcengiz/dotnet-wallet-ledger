using System.Net;
using System.Net.Http.Json;
using Ledger.Application;

namespace Ledger.IntegrationTests;

/// <summary>The reason this project exists: the books must stay right when requests race.</summary>
[Collection(LedgerCollection.Name)]
public class ConcurrencyTests(LedgerApi api)
{
    public static TheoryData<TransferStrategy> Strategies => new(Enum.GetValues<TransferStrategy>());

    [Theory, MemberData(nameof(Strategies))]
    public async Task Racing_withdrawals_never_overdraw_an_account(TransferStrategy strategy)
    {
        var user = await api.NewUserAsync();
        var (from, to) = (await api.OpenAccountAsync(user, 100m), await api.OpenAccountAsync(user));

        // 30 requests of 10 against a balance of 100: exactly 10 may succeed.
        var statuses = await Task.WhenAll(Enumerable.Range(0, 30).Select(_ => SendUntilSettledAsync(user, from.Id, to.Id, 10m, strategy)));

        Assert.Equal(10, statuses.Count(s => s == HttpStatusCode.Created));
        Assert.Equal(20, statuses.Count(s => s == HttpStatusCode.UnprocessableEntity));
        Assert.Equal(0m, await LedgerApi.BalanceAsync(user, from.Id));
        Assert.Equal(100m, await LedgerApi.BalanceAsync(user, to.Id));
    }

    [Theory, MemberData(nameof(Strategies))]
    public async Task The_same_request_sent_many_times_at_once_is_applied_once(TransferStrategy strategy)
    {
        var user = await api.NewUserAsync();
        var (from, to) = (await api.OpenAccountAsync(user, 100m), await api.OpenAccountAsync(user));
        var key = Guid.NewGuid().ToString();

        var responses = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => user.SendAsync(LedgerApi.Transfer(from.Id, to.Id, 25m, key, strategy))));

        Assert.All(responses, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.OK }));
        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        var ids = await Task.WhenAll(responses.Select(async r => (await r.Content.ReadFromJsonAsync<TransferDto>(LedgerApi.Json))!.Id));
        Assert.Single(ids.Distinct());
        Assert.Equal(75m, await LedgerApi.BalanceAsync(user, from.Id));
    }

    [Theory, MemberData(nameof(Strategies))]
    public async Task Transfers_in_both_directions_between_the_same_accounts_keep_the_books_balanced(TransferStrategy strategy)
    {
        var user = await api.NewUserAsync();
        var accounts = new List<AccountDto>();
        for (var i = 0; i < 6; i++) accounts.Add(await api.OpenAccountAsync(user, 1000m));
        var random = new Random(42);

        // Opposite pairs on few accounts: the classic recipe for deadlocks and lost updates.
        var work = Enumerable.Range(0, 300).Select(_ =>
        {
            var from = random.Next(accounts.Count);
            var to = (from + 1 + random.Next(accounts.Count - 1)) % accounts.Count;
            return (From: accounts[from].Id, To: accounts[to].Id, Amount: (decimal)random.Next(1, 400));
        }).ToList();
        using var clients = new SemaphoreSlim(24); // 24 requests in flight at any moment
        var statuses = await Task.WhenAll(work.Select(async w =>
        {
            await clients.WaitAsync();
            try { return await SendUntilSettledAsync(user, w.From, w.To, w.Amount, strategy); }
            finally { clients.Release(); }
        }));

        Assert.All(statuses, s => Assert.Contains(s, new[] { HttpStatusCode.Created, HttpStatusCode.UnprocessableEntity }));
        var balances = (await user.GetFromJsonAsync<List<AccountDto>>("/accounts", LedgerApi.Json))!;
        Assert.Equal(6000m, balances.Sum(a => a.Balance));
        Assert.All(balances, a => Assert.True(a.Balance >= 0));

        // Each account's balance equals its own statement, entry by entry.
        foreach (var account in balances)
        {
            var statement = (await user.GetFromJsonAsync<StatementPage>($"/accounts/{account.Id}/statement?limit=200", LedgerApi.Json))!;
            Assert.Equal(account.Balance, statement.Items[0].BalanceAfter);
        }

        var teller = await api.TellerAsync();
        var trial = (await teller.GetFromJsonAsync<TrialBalance>("/admin/trial-balance", LedgerApi.Json))!;
        Assert.Equal((0m, 0m, 0, 0, 0), (trial.EntriesSum, trial.BalancesSum, trial.UnbalancedTransfers, trial.AccountsOutOfSync, trial.NegativeAccounts));
    }

    /// <summary>Behaves like a well-written client: on 503 it sends the same request again with the same key.</summary>
    private static async Task<HttpStatusCode> SendUntilSettledAsync(HttpClient user, Guid from, Guid to, decimal amount, TransferStrategy strategy)
    {
        var key = Guid.NewGuid().ToString();
        for (var attempt = 0; attempt < 50; attempt++)
        {
            var response = await user.SendAsync(LedgerApi.Transfer(from, to, amount, key, strategy));
            if (response.StatusCode == HttpStatusCode.OK) return HttpStatusCode.Created; // a retry found its own earlier success
            if (response.StatusCode != HttpStatusCode.ServiceUnavailable) return response.StatusCode;
            await Task.Delay(Random.Shared.Next(5, 50));
        }
        return HttpStatusCode.ServiceUnavailable;
    }
}
