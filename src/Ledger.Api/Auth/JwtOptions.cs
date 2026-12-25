using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Ledger.Api.Auth;

public sealed class JwtOptions
{
    public string Issuer { get; set; } = "wallet-ledger";
    public string Audience { get; set; } = "wallet-ledger";
    public string SigningKey { get; set; } = "";
    public int LifetimeMinutes { get; set; } = 60;

    public SymmetricSecurityKey Key()
    {
        if (Encoding.UTF8.GetByteCount(SigningKey) < 32)
            throw new InvalidOperationException("Jwt:SigningKey must be set to at least 32 bytes (environment variable Jwt__SigningKey).");
        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey));
    }
}

public static class Roles
{
    /// <summary>May create deposits and read any account and the trial balance.</summary>
    public const string Teller = "teller";
}

public sealed class TokenIssuer(JwtOptions options, TimeProvider time)
{
    private readonly SigningCredentials _credentials = new(options.Key(), SecurityAlgorithms.HmacSha256);

    public (string Token, int ExpiresIn) Issue(IdentityUser user, IEnumerable<string> roles)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var claims = new List<Claim> { new("sub", user.Id), new("email", user.Email ?? "") };
        claims.AddRange(roles.Select(r => new Claim("role", r)));

        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = options.Issuer,
            Audience = options.Audience,
            Subject = new ClaimsIdentity(claims),
            IssuedAt = now,
            NotBefore = now,
            Expires = now.AddMinutes(options.LifetimeMinutes),
            SigningCredentials = _credentials,
        });
        return (token, options.LifetimeMinutes * 60);
    }
}
