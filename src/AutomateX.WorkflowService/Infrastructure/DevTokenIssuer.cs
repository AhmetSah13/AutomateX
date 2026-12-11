using AutomateX.Common;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AutomateX.WorkflowService.Infrastructure;

public sealed class DevAuthOptions
{
    public const string Section = "DevAuth";

    public List<DevUser> Users { get; init; } = [];
}

public sealed class DevUser
{
    public string Username { get; init; } = "";
    public string PasswordHash { get; init; } = "";
    public string Role { get; init; } = "";
}

public sealed record IssuedToken(string AccessToken, DateTimeOffset ExpiresAt);

/// <summary>Issues JWTs for locally configured users. Exposed only through a development-only endpoint.</summary>
public sealed class DevTokenIssuer(IOptions<JwtOptions> jwt, IOptions<DevAuthOptions> devAuth, TimeProvider clock)
{
    private readonly PasswordHasher<DevUser> _hasher = new();

    public IssuedToken? TryIssue(string username, string password)
    {
        var user = devAuth.Value.Users.SingleOrDefault(u => u.Username == username && u.PasswordHash.Length > 0);
        if (user is null
            || _hasher.VerifyHashedPassword(user, user.PasswordHash, password) == PasswordVerificationResult.Failed)
        {
            return null;
        }

        var now = clock.GetUtcNow();
        var expires = now.AddMinutes(jwt.Value.ExpiryMinutes);
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = jwt.Value.Issuer,
            Audience = jwt.Value.Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = expires.UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                [JwtClaims.Subject] = user.Username,
                [JwtClaims.Role] = user.Role,
            },
            SigningCredentials = new SigningCredentials(jwt.Value.CreateSecurityKey(), SecurityAlgorithms.HmacSha256),
        });

        return new IssuedToken(token, expires);
    }
}
