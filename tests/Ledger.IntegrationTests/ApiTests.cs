using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Ledger.Application;

namespace Ledger.IntegrationTests;

[Collection(LedgerCollection.Name)]
public class ApiTests(LedgerApi api)
{
    public static TheoryData<TransferStrategy> Strategies => new(Enum.GetValues<TransferStrategy>());

    [Fact]
    public async Task Requests_without_a_token_are_rejected()
    {
        var response = await api.Anonymous().GetAsync("/accounts");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Login_fails_the_same_way_for_a_wrong_password_and_an_unknown_user()
    {
        var wrongPassword = await api.Anonymous().PostAsJsonAsync("/auth/login", new { email = LedgerApi.TellerEmail, password = "not-the-password" });
        var unknownUser = await api.Anonymous().PostAsJsonAsync("/auth/login", new { email = "nobody@ledger.test", password = "not-the-password" });

        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknownUser.StatusCode);
        var (a, b) = (await wrongPassword.Content.ReadFromJsonAsync<JsonElement>(), await unknownUser.Content.ReadFromJsonAsync<JsonElement>());
        Assert.Equal("invalid_credentials", a.GetProperty("code").GetString());
        Assert.Equal(a.GetProperty("title").GetString(), b.GetProperty("title").GetString());
        Assert.Equal(a.GetProperty("code").GetString(), b.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Weak_passwords_are_refused_at_registration()
    {
        var response = await api.Anonymous().PostAsJsonAsync("/auth/register", new { email = $"{Guid.NewGuid():N}@ledger.test", password = "short" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Only_tellers_can_deposit_or_read_the_trial_balance()
    {
        var user = await api.NewUserAsync();
        var account = await api.OpenAccountAsync(user);

        var deposit = await user.SendAsync(LedgerApi.Post("/deposits", new { accountId = account.Id, amount = 100 }, "k"));
        var trialBalance = await user.GetAsync("/admin/trial-balance");

        Assert.Equal(HttpStatusCode.Forbidden, deposit.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, trialBalance.StatusCode);
    }

    [Theory, MemberData(nameof(Strategies))]
    public async Task A_transfer_moves_money_and_shows_up_on_both_statements(TransferStrategy strategy)
    {
        var (alice, bob) = (await api.NewUserAsync(), await api.NewUserAsync());
        var (from, to) = (await api.OpenAccountAsync(alice, 100m), await api.OpenAccountAsync(bob));

        var response = await alice.SendAsync(LedgerApi.Transfer(from.Id, to.Id, 40.5m, strategy: strategy));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var transfer = (await response.Content.ReadFromJsonAsync<TransferDto>(LedgerApi.Json))!;
        Assert.Equal(("TRY", 40.5m), (transfer.Currency, transfer.Amount));
        Assert.Equal(59.5m, await LedgerApi.BalanceAsync(alice, from.Id));
        Assert.Equal(40.5m, await LedgerApi.BalanceAsync(bob, to.Id));

        var sent = (await alice.GetFromJsonAsync<StatementPage>($"/accounts/{from.Id}/statement", LedgerApi.Json))!.Items[0];
        var received = (await bob.GetFromJsonAsync<StatementPage>($"/accounts/{to.Id}/statement", LedgerApi.Json))!.Items[0];
        Assert.Equal((transfer.Id, -40.5m, 59.5m), (sent.TransferId, sent.Amount, sent.BalanceAfter));
        Assert.Equal((transfer.Id, 40.5m, 40.5m), (received.TransferId, received.Amount, received.BalanceAfter));

        // Both parties can read the transfer; a stranger cannot.
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync($"/transfers/{transfer.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await (await api.NewUserAsync()).GetAsync($"/transfers/{transfer.Id}")).StatusCode);
    }

    [Theory, MemberData(nameof(Strategies))]
    public async Task Repeating_a_request_with_the_same_key_does_not_move_money_twice(TransferStrategy strategy)
    {
        var user = await api.NewUserAsync();
        var (from, to) = (await api.OpenAccountAsync(user, 100m), await api.OpenAccountAsync(user));
        var key = Guid.NewGuid().ToString();

        var first = await user.SendAsync(LedgerApi.Transfer(from.Id, to.Id, 30m, key, strategy));
        var second = await user.SendAsync(LedgerApi.Transfer(from.Id, to.Id, 30m, key, strategy));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.Equal("true", second.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal(70m, await LedgerApi.BalanceAsync(user, from.Id));
    }

    [Fact]
    public async Task A_replay_returns_the_original_result_even_after_the_balance_is_gone()
    {
        var user = await api.NewUserAsync();
        var (from, to) = (await api.OpenAccountAsync(user, 100m), await api.OpenAccountAsync(user));
        var key = Guid.NewGuid().ToString();

        await user.SendAsync(LedgerApi.Transfer(from.Id, to.Id, 100m, key));
        var replay = await user.SendAsync(LedgerApi.Transfer(from.Id, to.Id, 100m, key));

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
    }

    [Fact]
    public async Task Reusing_a_key_for_a_different_transfer_is_a_conflict()
    {
        var user = await api.NewUserAsync();
        var (from, to) = (await api.OpenAccountAsync(user, 100m), await api.OpenAccountAsync(user));
        var key = Guid.NewGuid().ToString();

        await user.SendAsync(LedgerApi.Transfer(from.Id, to.Id, 10m, key));
        var response = await user.SendAsync(LedgerApi.Transfer(from.Id, to.Id, 11m, key));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("idempotency_key_reused", await LedgerApi.CodeAsync(response));
        Assert.Equal(90m, await LedgerApi.BalanceAsync(user, from.Id));
    }

    [Theory, MemberData(nameof(Strategies))]
    public async Task Business_rules_are_enforced_by_every_strategy(TransferStrategy strategy)
    {
        var user = await api.NewUserAsync();
        var (lira, lira2, dollars) = (await api.OpenAccountAsync(user, 50m), await api.OpenAccountAsync(user), await api.OpenAccountAsync(user, currency: "USD"));

        var overdraw = await user.SendAsync(LedgerApi.Transfer(lira.Id, lira2.Id, 50.01m, strategy: strategy));
        var crossCurrency = await user.SendAsync(LedgerApi.Transfer(lira.Id, dollars.Id, 1m, strategy: strategy));
        var unknown = await user.SendAsync(LedgerApi.Transfer(lira.Id, Guid.NewGuid(), 1m, strategy: strategy));

        Assert.Equal((HttpStatusCode.UnprocessableEntity, "insufficient_funds"), (overdraw.StatusCode, await LedgerApi.CodeAsync(overdraw)));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "currency_mismatch"), (crossCurrency.StatusCode, await LedgerApi.CodeAsync(crossCurrency)));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(50m, await LedgerApi.BalanceAsync(user, lira.Id));
    }

    [Fact]
    public async Task Invalid_requests_list_every_problem()
    {
        var user = await api.NewUserAsync();
        var account = await api.OpenAccountAsync(user, 10m);

        var response = await user.SendAsync(LedgerApi.Post("/transfers", new { fromAccountId = account.Id, toAccountId = account.Id, amount = 0 }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors");
        Assert.True(errors.TryGetProperty("Amount", out _));
        Assert.True(errors.TryGetProperty("ToAccountId", out _));
        Assert.True(errors.TryGetProperty("IdempotencyKey", out _));
    }

    [Fact]
    public async Task Nobody_can_spend_from_or_look_into_someone_elses_account()
    {
        var (alice, mallory) = (await api.NewUserAsync(), await api.NewUserAsync());
        var (victim, own) = (await api.OpenAccountAsync(alice, 100m), await api.OpenAccountAsync(mallory));

        var steal = await mallory.SendAsync(LedgerApi.Transfer(victim.Id, own.Id, 100m));
        var peek = await mallory.GetAsync($"/accounts/{victim.Id}");
        var statement = await mallory.GetAsync($"/accounts/{victim.Id}/statement");

        Assert.Equal(HttpStatusCode.Forbidden, steal.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, peek.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, statement.StatusCode);
        Assert.Equal(100m, await LedgerApi.BalanceAsync(alice, victim.Id));
    }

    [Fact]
    public async Task Statement_pages_do_not_overlap_or_skip()
    {
        var user = await api.NewUserAsync();
        var (from, to) = (await api.OpenAccountAsync(user, 100m), await api.OpenAccountAsync(user));
        for (var i = 1; i <= 7; i++)
            (await user.SendAsync(LedgerApi.Transfer(from.Id, to.Id, i))).EnsureSuccessStatusCode();

        var seen = new List<StatementLine>();
        long? before = null;
        do
        {
            var page = (await user.GetFromJsonAsync<StatementPage>($"/accounts/{from.Id}/statement?limit=3{(before is null ? "" : $"&before={before}")}", LedgerApi.Json))!;
            Assert.InRange(page.Items.Count, 1, 3);
            seen.AddRange(page.Items);
            before = page.NextBefore;
        } while (before is not null);

        Assert.Equal(8, seen.Count); // the deposit + 7 transfers
        Assert.Equal(seen.OrderByDescending(l => l.EntryId).Select(l => l.EntryId), seen.Select(l => l.EntryId));
        Assert.Equal(new decimal[] { -7, -6, -5, -4, -3, -2, -1, 100 }, seen.Select(l => l.Amount));
        Assert.Equal(72m, seen[0].BalanceAfter);
    }
}
