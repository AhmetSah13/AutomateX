using Microsoft.Extensions.Http.Resilience;
using Polly;

namespace AutomateX.ExecutionService.Infrastructure.Actions;

/// <summary>Retries, circuit breaker and timeouts for the HTTP action. No other layer retries these requests.</summary>
public static class HttpActionResilience
{
    public const int MaxRetries = 2;

    private static readonly HttpRequestOptionsKey<State> StateKey = new("automatex.resilience");

    private sealed class State
    {
        public bool Retryable { get; init; }
        public int Attempts { get; set; } = 1;
    }

    public static void Initialize(HttpRequestMessage request, bool retryable) =>
        request.Options.Set(StateKey, new State { Retryable = retryable });

    public static int AttemptsOf(HttpRequestMessage request) =>
        request.Options.TryGetValue(StateKey, out var state) ? state.Attempts : 1;

    public static IHttpClientBuilder AddHttpActionResilience(this IHttpClientBuilder builder)
    {
        builder.AddResilienceHandler("http-action", pipeline => pipeline
            .AddRetry(new HttpRetryStrategyOptions
            {
                MaxRetryAttempts = MaxRetries,
                Delay = TimeSpan.FromMilliseconds(500),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                ShouldHandle = args => ValueTask.FromResult(
                    StateOf(args.Context) is { Retryable: true } && IsTransient(args.Outcome)),
                OnRetry = args =>
                {
                    if (StateOf(args.Context) is { } state)
                    {
                        state.Attempts++;
                    }

                    return ValueTask.CompletedTask;
                },
            })
            .AddCircuitBreaker(new HttpCircuitBreakerStrategyOptions
            {
                FailureRatio = 0.7,
                MinimumThroughput = 10,
                SamplingDuration = TimeSpan.FromSeconds(30),
                BreakDuration = TimeSpan.FromSeconds(15),
                ShouldHandle = args => ValueTask.FromResult(IsTransient(args.Outcome)),
            })
            .AddTimeout(TimeSpan.FromSeconds(8)))
            .SelectPipelineByAuthority(); // one circuit per destination
        return builder;
    }

    private static State? StateOf(ResilienceContext context) =>
        context.GetRequestMessage() is { } request && request.Options.TryGetValue(StateKey, out var state) ? state : null;

    private static bool IsTransient(Outcome<HttpResponseMessage> outcome) =>
        outcome.Exception?.InnerException is not BlockedDestinationException
        && HttpClientResiliencePredicates.IsTransient(outcome);
}
