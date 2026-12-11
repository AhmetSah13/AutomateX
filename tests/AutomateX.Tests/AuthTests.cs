using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using AutomateX.Common;
using AutomateX.ExecutionService.Controllers;
using AutomateX.WorkflowService.Controllers;
using AutomateX.WorkflowService.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AutomateX.Tests;

/// <summary>
/// Runs the real HTTP pipelines. Every case is decided before database access: permitted
/// callers are recognised by reaching request validation (400).
/// </summary>
public class AuthTests
{
    private const string Issuer = "automatex";
    private const string Audience = "automatex-api";
    private const string SigningKey = "test-only-signing-key-that-is-long-enough";
    private const string Password = "test-only-password";

    [Fact]
    public async Task Anonymous_request_is_unauthorized()
    {
        await using var app = WorkflowApp();
        var response = await Post(app, token: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Theory]
    [InlineData("other-issuer", Audience, SigningKey, 5)]
    [InlineData(Issuer, "other-audience", SigningKey, 5)]
    [InlineData(Issuer, Audience, "a-different-signing-key-of-sufficient-size", 5)]
    [InlineData(Issuer, Audience, SigningKey, -5)] // expired
    public async Task Invalid_token_is_unauthorized(string issuer, string audience, string key, int expiresInMinutes)
    {
        await using var app = WorkflowApp();
        var response = await Post(app, Token(Roles.Admin, issuer, audience, key, expiresInMinutes));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData(Roles.Operator, HttpStatusCode.Forbidden)]
    [InlineData("Unknown", HttpStatusCode.Forbidden)]
    [InlineData(Roles.Admin, HttpStatusCode.BadRequest)]
    public async Task Only_admin_may_create_workflows(string role, HttpStatusCode expected)
    {
        await using var app = WorkflowApp();

        Assert.Equal(expected, (await Post(app, Token(role))).StatusCode);
    }

    [Theory]
    [InlineData(Roles.Operator, "/api/executions?page=0", HttpStatusCode.BadRequest)]
    [InlineData("Unknown", "/api/executions?page=0", HttpStatusCode.Forbidden)]
    public async Task Execution_history_requires_a_known_role(string role, string url, HttpStatusCode expected)
    {
        await using var app = Configure(new WebApplicationFactory<ExecutionsController>(), "Development");
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(role));

        Assert.Equal(expected, (await client.GetAsync(url, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Development_token_is_issued_for_correct_password_and_accepted()
    {
        await using var app = WorkflowApp();
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(HttpStatusCode.Unauthorized, (await RequestToken(app, "wrong")).StatusCode);
        var token = await (await RequestToken(app, Password)).Content.ReadFromJsonAsync<IssuedToken>(ct);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(app, token!.AccessToken)).StatusCode);
    }

    [Fact]
    public async Task Token_issuance_is_disabled_outside_development()
    {
        await using var app = WorkflowApp("Production");

        Assert.Equal(HttpStatusCode.NotFound, (await RequestToken(app, Password)).StatusCode);
    }

    [Fact]
    public async Task Internal_api_accepts_only_service_tokens_on_the_internal_port()
    {
        const string TestServerPort = "0";
        var service = InternalAuth.CreateToken(
            new JwtOptions { Issuer = Issuer, Audience = Audience, SigningKey = SigningKey }, "test", DateTimeOffset.UtcNow);
        await using var app = WorkflowApp();
        await using var internalApp = app.WithWebHostBuilder(host => host.UseSetting("InternalApi:Port", TestServerPort));

        Assert.Equal(HttpStatusCode.NotFound, (await CallInternalApi(app, service)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await CallInternalApi(internalApp, Token(Roles.Admin))).StatusCode);

        var accepted = await CallInternalApi(internalApp, service);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("3", Assert.Single(accepted.Headers.Concat(accepted.TrailingHeaders), h => h.Key == "grpc-status").Value.Single()); // InvalidArgument

        // And the reverse: a service token opens no public endpoint.
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post(app, service)).StatusCode);
    }

    private static async Task<HttpResponseMessage> CallInternalApi(WebApplicationFactory<WorkflowsController> app, string token)
    {
        var emptyMessage = new ByteArrayContent(new byte[5]);
        emptyMessage.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
        var request = new HttpRequestMessage(HttpMethod.Post, "/automatex.internal.v1.WorkflowSnapshots/GetExecutionSnapshot")
        {
            Version = HttpVersion.Version20,
            Content = emptyMessage,
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
        };
        return await app.CreateClient().SendAsync(request, TestContext.Current.CancellationToken);
    }

    private static WebApplicationFactory<WorkflowsController> WorkflowApp(string environment = "Development") =>
        Configure(new WebApplicationFactory<WorkflowsController>(), environment);

    private static WebApplicationFactory<T> Configure<T>(WebApplicationFactory<T> factory, string environment)
        where T : class =>
        factory.WithWebHostBuilder(host => host
            .UseEnvironment(environment)
            .ConfigureTestServices(RemoveBackgroundServices)
            .UseSetting("ConnectionStrings:Database", "Server=unused;Database=unused")
            .UseSetting("Jwt:SigningKey", SigningKey)
            .UseSetting("DevAuth:Users:0:Username", "admin")
            .UseSetting("DevAuth:Users:0:Role", Roles.Admin)
            .UseSetting("DevAuth:Users:0:PasswordHash", new PasswordHasher<object>().HashPassword(new object(), Password)));

    /// <summary>The tests have no database or broker for these to work with.</summary>
    private static void RemoveBackgroundServices(IServiceCollection services)
    {
        var ours = services.Where(s => s.ServiceType == typeof(IHostedService)
            && s.ImplementationType?.Namespace?.StartsWith("AutomateX", StringComparison.Ordinal) == true).ToList();
        ours.ForEach(s => services.Remove(s));
    }

    private static async Task<HttpResponseMessage> Post(WebApplicationFactory<WorkflowsController> app, string? token)
    {
        var client = app.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.PostAsJsonAsync("/api/workflows", new { }, TestContext.Current.CancellationToken);
    }

    private static Task<HttpResponseMessage> RequestToken(WebApplicationFactory<WorkflowsController> app, string password) =>
        app.CreateClient().PostAsJsonAsync(
            "/api/dev/token", new TokenRequest("admin", password), TestContext.Current.CancellationToken);

    private static string Token(
        string role, string issuer = Issuer, string audience = Audience, string key = SigningKey, int expiresInMinutes = 5)
    {
        var expires = DateTime.UtcNow.AddMinutes(expiresInMinutes);
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = issuer,
            Audience = audience,
            NotBefore = expires.AddMinutes(-10),
            IssuedAt = expires.AddMinutes(-10),
            Expires = expires,
            Claims = new Dictionary<string, object> { [JwtClaims.Subject] = "tester", [JwtClaims.Role] = role },
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256),
        });
    }
}
