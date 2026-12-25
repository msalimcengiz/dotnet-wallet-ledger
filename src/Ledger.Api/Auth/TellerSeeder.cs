using Microsoft.AspNetCore.Identity;

namespace Ledger.Api.Auth;

/// <summary>
/// Creates the teller role and, when Seed:TellerEmail and Seed:TellerPassword are set, one teller user.
/// Meant for local demos; in a real deployment tellers would come from an identity provider.
/// </summary>
public sealed class TellerSeeder(IServiceProvider services, IConfiguration config, ILogger<TellerSeeder> logger)
{
    public async Task RunAsync()
    {
        using var scope = services.CreateScope();
        var roles = scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        if (!await roles.RoleExistsAsync(Roles.Teller))
            await roles.CreateAsync(new IdentityRole(Roles.Teller));

        var (email, password) = (config["Seed:TellerEmail"], config["Seed:TellerPassword"]);
        if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password)) return;

        var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        if (await users.FindByEmailAsync(email) is not null) return;

        var user = new IdentityUser { UserName = email, Email = email };
        var created = await users.CreateAsync(user, password);
        if (!created.Succeeded)
            throw new InvalidOperationException("Could not seed teller: " + string.Join("; ", created.Errors.Select(e => e.Description)));
        await users.AddToRoleAsync(user, Roles.Teller);
        logger.LogInformation("Seeded teller user {Email}", email);
    }
}
