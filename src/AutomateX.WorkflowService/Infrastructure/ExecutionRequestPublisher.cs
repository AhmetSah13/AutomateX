using System.ComponentModel.DataAnnotations;
using Azure.Messaging.ServiceBus;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AutomateX.WorkflowService.Infrastructure;

public sealed class OutboxOptions
{
    public const string Section = "Outbox";

    [Required]
    public string Queue { get; init; } = "";

    [Range(1, 3600)]
    public int PollSeconds { get; init; } = 1;

    /// <summary>Unconfirmed requests are sent again after this long, in case the broker lost the message.</summary>
    [Range(10, 86_400)]
    public int RepublishAfterSeconds { get; init; } = 300;
}

public sealed record ExecutionRequestedMessage(Guid ExecutionId, Guid WorkflowId);

/// <summary>
/// Publishes accepted execution requests. A crash between sending and recording the send publishes
/// twice, so delivery is at least once and the consumer deduplicates by execution id.
/// </summary>
internal sealed class ExecutionRequestPublisher(
    ServiceBusClient client,
    IServiceScopeFactory scopes,
    IOptions<OutboxOptions> options,
    TimeProvider clock,
    ILogger<ExecutionRequestPublisher> logger) : BackgroundService
{
    private const int BatchSize = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var sender = client.CreateSender(options.Value.Queue);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.PollSeconds), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await PublishPendingAsync(sender, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // Unpublished requests stay in the table and are retried on the next tick.
                logger.LogWarning(ex, "Publishing execution requests failed; they will be retried");
            }
        }
    }

    private async Task PublishPendingAsync(ServiceBusSender sender, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var republishBefore = clock.GetUtcNow().AddSeconds(-options.Value.RepublishAfterSeconds);

        var pending = await db.ExecutionRequests
            .Where(r => r.ConfirmedAt == null && r.Snapshot != null
                && (r.PublishedAt == null || r.PublishedAt < republishBefore))
            .OrderBy(r => r.RequestedAt)
            .Take(BatchSize)
            .Select(r => new ExecutionRequestedMessage(r.Id, r.WorkflowId))
            .ToListAsync(ct);

        foreach (var message in pending)
        {
            await sender.SendMessageAsync(
                new ServiceBusMessage(BinaryData.FromObjectAsJson(message))
                {
                    MessageId = message.ExecutionId.ToString(),
                    ContentType = "application/json",
                },
                ct);

            var now = clock.GetUtcNow();
            await db.ExecutionRequests
                .Where(r => r.Id == message.ExecutionId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.PublishedAt, now), ct);
            logger.LogInformation("Published execution request {ExecutionId}", message.ExecutionId);
        }
    }
}
