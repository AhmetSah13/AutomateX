using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AutomateX.Common;

/// <summary>
/// Service-to-service authentication: short-lived JWTs with their own audience, so user tokens are
/// rejected by internal endpoints and service tokens are rejected by public ones.
/// </summary>
public static class InternalAuth
{
    public const string Scheme = "Internal";
    public const string ServiceRole = "InternalService";
    private const string Audience = "automatex-internal";
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(1);

    public static void AddInternalAuthentication(this IServiceCollection services)
    {
        services.AddAuthentication().AddJwtBearer(Scheme);
        services.AddOptions<JwtBearerOptions>(Scheme)
            .Configure<IOptions<JwtOptions>>((bearer, jwt) => bearer.ValidateWith(jwt.Value, Audience));
    }

    public static string CreateToken(JwtOptions jwt, string serviceName, DateTimeOffset now) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = jwt.Issuer,
            Audience = Audience,
            IssuedAt = now.UtcDateTime,
            NotBefore = now.UtcDateTime,
            Expires = now.Add(TokenLifetime).UtcDateTime,
            Claims = new Dictionary<string, object>
            {
                [JwtClaims.Subject] = serviceName,
                [JwtClaims.Role] = ServiceRole,
            },
            SigningCredentials = new SigningCredentials(jwt.CreateSecurityKey(), SecurityAlgorithms.HmacSha256),
        });

    /// <summary>Serves internal endpoints only on InternalApi:Port, and nothing else on that port.</summary>
    public static void UseInternalPortIsolation(this WebApplication app)
    {
        var internalPort = app.Configuration.GetValue("InternalApi:Port", -1);
        app.Use((context, next) =>
        {
            // The local port comes from the connection, so unlike the Host header it cannot be spoofed.
            var arrivedInternally = context.Connection.LocalPort == internalPort;
            var isInternal = context.GetEndpoint()?.Metadata.GetMetadata<InternalEndpointAttribute>() is not null;
            if (arrivedInternally == isInternal)
            {
                return next(context);
            }

            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        });
    }

    internal static void ValidateWith(this JwtBearerOptions bearer, JwtOptions jwt, string audience)
    {
        bearer.MapInboundClaims = false;
        bearer.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = jwt.Issuer,
            ValidAudience = audience,
            IssuerSigningKey = jwt.CreateSecurityKey(),
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
            ValidateIssuerSigningKey = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = JwtClaims.Subject,
            RoleClaimType = JwtClaims.Role,
        };
    }
}

/// <summary>Marks an endpoint as reachable only through the internal port.</summary>
[AttributeUsage(AttributeTargets.Class)]
public sealed class InternalEndpointAttribute : Attribute;
