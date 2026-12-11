using AutomateX.Common;
using AutomateX.ExecutionService.Application;
using AutomateX.ExecutionService.Domain;
using AutomateX.Protos;
using Grpc.Core;
using Microsoft.Extensions.Options;
using SnapshotCondition = AutomateX.ExecutionService.Domain.StepCondition;

namespace AutomateX.ExecutionService.Infrastructure.Messaging;

/// <summary>
/// Calls the workflow service. Failures are not retried here: the queue redelivers the message, and
/// retrying at both levels would multiply the attempts.
/// </summary>
internal sealed class GrpcWorkflowSnapshotSource(
    WorkflowSnapshots.WorkflowSnapshotsClient client, IOptions<JwtOptions> jwt, TimeProvider clock) : IWorkflowSnapshotSource
{
    private const string ServiceName = "execution-service";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    public async Task<AcceptedSnapshot?> GetAsync(Guid executionId, CancellationToken ct)
    {
        try
        {
            var reply = await client.GetExecutionSnapshotAsync(
                new GetExecutionSnapshotRequest { ExecutionId = executionId.ToString() }, Options(ct));
            return Map(reply);
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task ConfirmAcceptedAsync(Guid executionId, CancellationToken ct) =>
        await client.ConfirmAcceptedAsync(new ConfirmAcceptedRequest { ExecutionId = executionId.ToString() }, Options(ct));

    private CallOptions Options(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return new CallOptions(
            new Metadata { { "Authorization", $"Bearer {InternalAuth.CreateToken(jwt.Value, ServiceName, now)}" } },
            now.Add(Timeout).UtcDateTime,
            ct);
    }

    private static AcceptedSnapshot Map(ExecutionSnapshot reply) => new(
        Guid.Parse(reply.ExecutionId),
        Guid.Parse(reply.WorkflowId),
        reply.WorkflowName,
        reply.TriggerType,
        reply.TriggerPayloadJson,
        reply.Steps.Select(s => new StepSnapshot(
            s.Name,
            Enum.Parse<ActionType>(s.ActionType),
            s.Configuration.ToDictionary(),
            s.Condition is { } c
                ? new SnapshotCondition(c.Field, Enum.Parse<ConditionOperator>(c.Operator), c.HasValue ? c.Value : null)
                : null)).ToList());
}
