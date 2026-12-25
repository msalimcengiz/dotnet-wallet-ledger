using Microsoft.AspNetCore.Identity;

namespace Ledger.Api.Auth;

public sealed record Credentials(string Email, string Password);

public sealed record TokenResponse(string AccessToken, string TokenType, int ExpiresIn);

public static class AuthEndpoints
{
    public static void MapAuth(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/auth").WithTags("Auth").AllowAnonymous();

        group.MapPost("/register", async (Credentials body, UserManager<IdentityUser> users) =>
        {
            var user = new IdentityUser { UserName = body.Email, Email = body.Email };
            var result = await users.CreateAsync(user, body.Password ?? "");
            return result.Succeeded
                ? Results.Created($"/users/{user.Id}", new { user.Id, user.Email })
                : Results.ValidationProblem(result.Errors.GroupBy(e => e.Code).ToDictionary(g => g.Key, g => g.Select(e => e.Description).ToArray()));
        }).WithSummary("Create a user");

        group.MapPost("/login", async (Credentials body, UserManager<IdentityUser> users, TokenIssuer tokens) =>
        {
            var user = await users.FindByEmailAsync(body.Email ?? "");
            if (user is null || await users.IsLockedOutAsync(user))
                return InvalidCredentials();
            if (!await users.CheckPasswordAsync(user, body.Password ?? ""))
            {
                await users.AccessFailedAsync(user); // locks the account for a while after repeated failures
                return InvalidCredentials();
            }
            await users.ResetAccessFailedCountAsync(user);
            var (token, expiresIn) = tokens.Issue(user, await users.GetRolesAsync(user));
            return Results.Ok(new TokenResponse(token, "Bearer", expiresIn));
        }).WithSummary("Exchange email and password for a JWT");
    }

    // Same answer for "no such user", "wrong password" and "locked out": do not reveal which emails exist.
    private static IResult InvalidCredentials() =>
        Results.Problem(statusCode: 401, title: "Invalid email or password.", extensions: new Dictionary<string, object?> { ["code"] = "invalid_credentials" });
}
