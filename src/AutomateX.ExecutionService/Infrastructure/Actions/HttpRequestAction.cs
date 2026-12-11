using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AutomateX.ExecutionService.Application;
using AutomateX.ExecutionService.Domain;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace AutomateX.ExecutionService.Infrastructure.Actions;

/// <summary>
/// Configuration: <c>url</c>, <c>method</c> (GET or POST), <c>body</c> (JSON, POST only),
/// <c>header.NAME</c>, and <c>idempotent</c> ("true" when the receiver honours Idempotency-Key, which
/// is what allows a POST to be retried).
/// </summary>
public sealed class HttpRequestAction(HttpClient http, DestinationPolicy policy) : IWorkflowAction
{
    private const string HeaderPrefix = "header.";
    private const int MaxResponseBytes = 64 * 1024;

    /// <summary>Covers all attempts and reading the response.</summary>
    private static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(30);

    private static readonly string[] ReservedHeaders =
    [
        "Host", "Connection", "Content-Length", "Transfer-Encoding", "Upgrade", "TE", "Trailer", "Expect",
        "Proxy-Authorization", "Proxy-Connection", "Idempotency-Key",
    ];

    public ActionType Type => ActionType.HttpRequest;

    public bool CanRepeat(StepExecution step) =>
        IsGet(step) || step.Configuration.GetValueOrDefault("idempotent") == "true";

    public async Task<string> ExecuteAsync(Execution execution, StepExecution step, CancellationToken ct)
    {
        using var request = CreateRequest(execution, step);
        var host = request.RequestUri!.Host;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TotalTimeout);

        try
        {
            policy.EnsureAllowed(request.RequestUri);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var attempts = HttpActionResilience.AttemptsOf(request);
            if (!response.IsSuccessStatusCode)
            {
                // Redirects end up here too: they are never followed.
                throw new ActionFailedException($"{host} responded with HTTP {(int)response.StatusCode} after {attempts} attempt(s).");
            }

            var body = await ReadBodyAsync(response, timeout.Token);
            return new JsonObject { ["statusCode"] = (int)response.StatusCode, ["attempts"] = attempts, ["body"] = body }.ToJsonString();
        }
        catch (Exception ex) when ((ex as BlockedDestinationException ?? ex.InnerException as BlockedDestinationException) is { } blocked)
        {
            throw new ActionFailedException(blocked.Message, ex);
        }
        catch (Exception ex) when (ex is TimeoutRejectedException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new ActionFailedException($"The request to {host} timed out after {HttpActionResilience.AttemptsOf(request)} attempt(s).", ex);
        }
        catch (BrokenCircuitException ex)
        {
            throw new ActionFailedException($"Calls to {host} are suspended because it has been failing.", ex);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new ActionFailedException($"The request to {host} failed after {HttpActionResilience.AttemptsOf(request)} attempt(s).", ex);
        }
    }

    private HttpRequestMessage CreateRequest(Execution execution, StepExecution step)
    {
        if (!Uri.TryCreate(step.Configuration.GetValueOrDefault("url"), UriKind.Absolute, out var uri))
        {
            throw new ActionFailedException("The step's URL is not valid.");
        }

        var request = new HttpRequestMessage(IsGet(step) ? HttpMethod.Get : HttpMethod.Post, uri);
        if (request.Method == HttpMethod.Post)
        {
            request.Content = new StringContent(step.Configuration.GetValueOrDefault("body", "{}"), Encoding.UTF8, "application/json");

            // The same for every attempt, including after a worker restart.
            request.Headers.Add("Idempotency-Key", $"{execution.Id:N}-{step.Order}");
        }

        foreach (var (key, value) in step.Configuration.Where(c => c.Key.StartsWith(HeaderPrefix, StringComparison.Ordinal)))
        {
            var name = key[HeaderPrefix.Length..];
            try
            {
                if (ReservedHeaders.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    throw new FormatException("Reserved header.");
                }

                request.Headers.Add(name, value);
            }
            catch (Exception ex) when (ex is FormatException or InvalidOperationException or ArgumentException)
            {
                throw new ActionFailedException($"The header '{name}' cannot be set.", ex);
            }
        }

        HttpActionResilience.Initialize(request, retryable: CanRepeat(step));
        return request;
    }

    private static async Task<JsonNode?> ReadBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[MaxResponseBytes + 1];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct);
        if (length > MaxResponseBytes)
        {
            throw new ActionFailedException($"The response is larger than {MaxResponseBytes / 1024} KB.");
        }

        var text = Encoding.UTF8.GetString(buffer, 0, length);
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return JsonValue.Create(text);
        }
    }

    private static bool IsGet(StepExecution step) => step.Configuration.GetValueOrDefault("method") == "GET";
}
