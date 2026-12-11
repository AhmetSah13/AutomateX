using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using AutomateX.Common;
using AutomateX.ExecutionService.Application;
using Azure.Messaging.ServiceBus;
using MediatR;
using Microsoft.Extensions.Options;

namespace AutomateX.ExecutionService.Infrastructure.Messaging;

public sealed class ConsumerOptions
{
    public const string Section = "Consumer";

    [Required]
    public string Queue { get; init; } = "";
}

/// <summary>
/// Turns queue messages into execution records. A message is completed only after its execution is
/// committed; the steps themselves are run from the database by <see cref="ExecutionRunner"/>.
/// </summary>
internal sealed class ExecutionRequestConsumer(
    ServiceBusClient client,
    IServiceScopeFactory scopes,
    IOptions<ConsumerOptions> options,
    ILogger<ExecutionRequestConsumer> logger) : BackgroundService
{
    // Below the queue's MaxDeliveryCount, so messages are dead-lettered here, with a reason.
    private const int MaxDeliveries = 8;
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(20);

    private sealed record Message(Guid ExecutionId, Guid WorkflowId);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var processor = client.CreateProcessor(
            options.Value.Queue,
            new ServiceBusProcessorOptions { AutoCompleteMessages = false, MaxConcurrentCalls = 4 });
        processor.ProcessMessageAsync += HandleAsync;
        processor.ProcessErrorAsync += args =>
        {
            logger.LogWarning(args.Exception, "Service Bus {Source} error; the client will retry", args.ErrorSource);
            return Task.CompletedTask;
        };

        await processor.StartProcessingAsync(stoppingToken);
        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken);
        }
        finally
        {
            await processor.StopProcessingAsync(CancellationToken.None);
        }
    }

    private async Task HandleAsync(ProcessMessageEventArgs args)
    {
        var ct = args.CancellationToken;
        if (Parse(args.Message.Body) is not { } message)
        {
            logger.LogError("Dead-lettering malformed message {MessageId}", args.Message.MessageId);
            await args.DeadLetterMessageAsync(args.Message, "InvalidMessage", cancellationToken: ct);
            return;
        }

        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ISender>()
                .Send(new AcceptExecutionCommand(message.ExecutionId, message.WorkflowId), ct);
        }
        catch (NotFoundException)
        {
            logger.LogError("Dead-lettering request for unknown execution {ExecutionId}", message.ExecutionId);
            await args.DeadLetterMessageAsync(args.Message, "UnknownExecution", cancellationToken: ct);
            return;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            await RetryLaterAsync(args, message, ex);
            return;
        }

        await args.CompleteMessageAsync(args.Message, ct);
    }

    private async Task RetryLaterAsync(ProcessMessageEventArgs args, Message message, Exception ex)
    {
        var deliveries = args.Message.DeliveryCount;
        if (deliveries >= MaxDeliveries)
        {
            // Not lost: the workflow service publishes unconfirmed requests again.
            logger.LogError(ex, "Dead-lettering execution request {ExecutionId} after {Count} deliveries", message.ExecutionId, deliveries);
            await args.DeadLetterMessageAsync(args.Message, "ProcessingFailed", ex.GetType().Name, args.CancellationToken);
            return;
        }

        // Abandoned messages return immediately, so wait first or a short outage uses up every delivery.
        var delay = TimeSpan.FromSeconds(Math.Min(Math.Pow(2, deliveries), MaxBackoff.TotalSeconds));
        logger.LogWarning(ex, "Accepting execution {ExecutionId} failed; retrying in {Delay}", message.ExecutionId, delay);
        await Task.Delay(delay, args.CancellationToken);
        await args.AbandonMessageAsync(args.Message, cancellationToken: args.CancellationToken);
    }

    private static Message? Parse(BinaryData body)
    {
        try
        {
            var message = body.ToObjectFromJson<Message>();
            return message is null || message.ExecutionId == Guid.Empty ? null : message;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
