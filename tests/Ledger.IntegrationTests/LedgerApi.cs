using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ledger.Api.Auth;
using Ledger.Application;
using Ledger.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.MsSql;

namespace Ledger.IntegrationTests;

/// <summary>
/// One real SQL Server (Testcontainers) and one in-process API for the whole test run.
/// Tests create their own users and accounts, so they do not see each other's data.
/// </summary>
public sealed class LedgerApi : IAsyncLifetime
{
    public const string TellerEmail = "teller@ledger.test";
    public static readonly string TellerPassword = $"Teller-{Guid.NewGuid():N}";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly MsSqlContainer _sql = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2025-latest").Build();
    private WebApplicationFactory<Program> _factory = null!;

    public async Task InitializeAsync()
    {
        await _sql.StartAsync();
        var connection = _sql.GetConnectionString().Replace("Database=master", "Database=LedgerTests") + ";Max Pool Size=200";

        // Program reads its configuration before the test host can override it, so use the environment.
        Environment.SetEnvironmentVariable("ConnectionStrings__Ledger", connection);
        Environment.SetEnvironmentVariable("Jwt__SigningKey", $"{Guid.NewGuid():N}{Guid.NewGuid():N}");
        Environment.SetEnvironmentVariable("Ledger__AllowStrategyOverride", "true");
        Environment.SetEnvironmentVariable("Seed__TellerEmail", TellerEmail);
        Environment.SetEnvironmentVariable("Seed__TellerPassword", TellerPassword);

        _factory = new WebApplicationFactory<Program>();
        await using (var db = await _factory.Services.GetRequiredService<IDbContextFactory<LedgerDbContext>>().CreateDbContextAsync())
            await db.Database.MigrateAsync();
        await _factory.Services.GetRequiredService<TellerSeeder>().RunAsync();
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _sql.DisposeAsync();
    }

    public HttpClient Anonymous() => _factory.CreateClient();

    public async Task<HttpClient> LoginAsync(string email, string password)
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsJsonAsync("/auth/login", new { email, password });
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<TokenResponse>(Json))!;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
        return client;
    }

    public Task<HttpClient> TellerAsync() => LoginAsync(TellerEmail, TellerPassword);

    /// <summary>Registers a fresh user and returns a client that sends its token.</summary>
    public async Task<HttpClient> NewUserAsync()
    {
        var (email, password) = ($"user-{Guid.NewGuid():N}@ledger.test", $"Pw-{Guid.NewGuid():N}");
        (await Anonymous().PostAsJsonAsync("/auth/register", new { email, password })).EnsureSuccessStatusCode();
        return await LoginAsync(email, password);
    }

    /// <summary>Opens an account for <paramref name="user"/> and, if asked, has the teller deposit into it.</summary>
    public async Task<AccountDto> OpenAccountAsync(HttpClient user, decimal balance = 0, string currency = "TRY")
    {
        var response = await user.PostAsJsonAsync("/accounts", new { name = "test", currency });
        response.EnsureSuccessStatusCode();
        var account = (await response.Content.ReadFromJsonAsync<AccountDto>(Json))!;
        if (balance > 0)
        {
            var teller = await TellerAsync();
            (await teller.SendAsync(Post("/deposits", new { accountId = account.Id, amount = balance }, Guid.NewGuid().ToString()))).EnsureSuccessStatusCode();
        }
        return account;
    }

    public static HttpRequestMessage Post(string url, object body, string? idempotencyKey = null, TransferStrategy? strategy = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        if (idempotencyKey is not null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (strategy is not null) request.Headers.Add("X-Ledger-Strategy", strategy.ToString());
        return request;
    }

    public static HttpRequestMessage Transfer(Guid from, Guid to, decimal amount, string? key = null, TransferStrategy? strategy = null) =>
        Post("/transfers", new { fromAccountId = from, toAccountId = to, amount }, key ?? Guid.NewGuid().ToString(), strategy);

    public static async Task<decimal> BalanceAsync(HttpClient user, Guid accountId) =>
        (await user.GetFromJsonAsync<AccountDto>($"/accounts/{accountId}", Json))!.Balance;

    public static async Task<string?> CodeAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();
}

[CollectionDefinition(Name)]
public sealed class LedgerCollection : ICollectionFixture<LedgerApi>
{
    public const string Name = "ledger";
}
