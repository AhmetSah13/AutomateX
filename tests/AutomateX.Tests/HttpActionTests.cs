using System.Net;
using AutomateX.ExecutionService.Application;
using AutomateX.ExecutionService.Domain;
using AutomateX.ExecutionService.Infrastructure.Actions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AutomateX.Tests;

public class DestinationPolicyTests
{
    [Theory]
    [InlineData("http://allowed.example/")] // public hosts require HTTPS
    [InlineData("https://other.example/")]
    [InlineData("https://user:pass@allowed.example/")]
    [InlineData("file:///etc/passwd")]
    [InlineData("http://mock-http:9999/")] // the exception is for one port only
    [InlineData("http://sqlserver:1433/")]
    [InlineData("http://2130706433/")] // 127.0.0.1 as an integer
    [InlineData("http://169.254.169.254/latest/meta-data")]
    public void Unlisted_destinations_are_blocked(string url) =>
        Assert.Throws<BlockedDestinationException>(() => Policy("Development").EnsureAllowed(new Uri(url)));

    [Fact]
    public void Listed_destinations_are_allowed()
    {
        Policy("Production").EnsureAllowed(new Uri("https://allowed.example/path"));
        Policy("Development").EnsureAllowed(new Uri("http://mock-http:8080/"));
    }

    [Fact]
    public void Development_exception_is_ignored_in_production()
    {
        var policy = Policy("Production");

        Assert.Throws<BlockedDestinationException>(() => policy.EnsureAllowed(new Uri("http://mock-http:8080/")));
        Assert.False(policy.IsAddressAllowed("mock-http", 8080, IPAddress.Parse("172.20.0.5")));
    }

    [Theory]
    [InlineData("allowed.example", "93.184.216.34", true)]
    [InlineData("allowed.example", "2606:4700:4700::1111", true)]
    [InlineData("allowed.example", "127.0.0.1", false)]
    [InlineData("allowed.example", "10.1.2.3", false)]
    [InlineData("allowed.example", "172.31.255.255", false)]
    [InlineData("allowed.example", "192.168.0.1", false)]
    [InlineData("allowed.example", "169.254.169.254", false)]
    [InlineData("allowed.example", "100.100.100.200", false)]
    [InlineData("allowed.example", "168.63.129.16", false)]
    [InlineData("allowed.example", "0.0.0.0", false)]
    [InlineData("allowed.example", "::1", false)]
    [InlineData("allowed.example", "fe80::1", false)]
    [InlineData("allowed.example", "fd00:ec2::254", false)]
    [InlineData("allowed.example", "::ffff:10.0.0.1", false)]
    [InlineData("allowed.example", "64:ff9b::a00:1", false)]
    [InlineData("allowed.example", "2002:a00:1::", false)]
    [InlineData("mock-http", "172.20.0.5", true)]
    [InlineData("mock-http", "127.0.0.1", false)]
    [InlineData("mock-http", "169.254.169.254", false)]
    public void Resolved_addresses_are_checked(string host, string address, bool expected) =>
        Assert.Equal(expected, Policy("Development").IsAddressAllowed(host, 8080, IPAddress.Parse(address)));

    internal static DestinationPolicy Policy(string environment) => new(
        Options.Create(new HttpActionOptions { AllowedHosts = ["allowed.example"], DevelopmentPrivateHosts = ["mock-http:8080"] }),
        new TestEnvironment { EnvironmentName = environment });

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "";
        public string ApplicationName { get; set; } = "";
        public string ContentRootPath { get; set; } = "";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

/// <summary>Runs the real resilience pipeline against a stubbed network.</summary>
public class HttpActionRetryTests
{
    [Theory]
    [InlineData("GET", null, 503, 3)]
    [InlineData("POST", "true", 503, 3)]
    [InlineData("POST", null, 503, 1)] // the receiver has not promised idempotency
    [InlineData("GET", null, 404, 1)] // not transient
    [InlineData("GET", null, 302, 1)] // redirects are not followed
    public async Task Retries_are_bounded_and_only_for_safe_requests(string method, string? idempotent, int status, int expectedCalls)
    {
        var network = new StubNetwork(_ => (HttpStatusCode)status);

        var error = await Assert.ThrowsAsync<ActionFailedException>(() => Run(network, method, idempotent));

        Assert.Equal(expectedCalls, network.Keys.Count);
        Assert.Contains($"HTTP {status} after {expectedCalls} attempt(s)", error.Message);
    }

    [Fact]
    public async Task Retried_post_keeps_its_idempotency_key()
    {
        var network = new StubNetwork(call => call == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);

        var output = await Run(network, "POST", "true");

        Assert.Contains("\"attempts\":2", output);
        Assert.NotNull(Assert.Single(network.Keys.Distinct()));
    }

    private static async Task<string> Run(StubNetwork network, string method, string? idempotent)
    {
        var services = new ServiceCollection();
        services.AddSingleton(DestinationPolicyTests.Policy("Development"));
        services.AddHttpClient<HttpRequestAction>().ConfigurePrimaryHttpMessageHandler(() => network).AddHttpActionResilience();
        await using var provider = services.BuildServiceProvider();

        var configuration = new Dictionary<string, string> { ["url"] = "https://allowed.example/", ["method"] = method };
        if (idempotent is not null)
        {
            configuration["idempotent"] = idempotent;
        }

        var execution = ExecutionSamples.Execution(new StepSnapshot("call", ActionType.HttpRequest, configuration));
        return await provider.GetRequiredService<HttpRequestAction>()
            .ExecuteAsync(execution, execution.Steps[0], TestContext.Current.CancellationToken);
    }

    private sealed class StubNetwork(Func<int, HttpStatusCode> respond) : HttpMessageHandler
    {
        public List<string?> Keys { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Keys.Add(request.Headers.TryGetValues("Idempotency-Key", out var values) ? values.Single() : null);
            return Task.FromResult(new HttpResponseMessage(respond(Keys.Count)) { Content = new StringContent("{}") });
        }
    }
}
