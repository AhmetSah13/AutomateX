using AutomateX.Common;
using AutomateX.Protos;
using Grpc.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace AutomateX.WorkflowService.Infrastructure;

/// <summary>Internal API through which the execution service obtains what it has been asked to run.</summary>
[InternalEndpoint]
[Authorize(AuthenticationSchemes = InternalAuth.Scheme, Roles = InternalAuth.ServiceRole)]
public sealed class WorkflowSnapshotsGrpcService(WorkflowDbContext db, TimeProvider clock) : WorkflowSnapshots.WorkflowSnapshotsBase
{
    public override async Task<ExecutionSnapshot> GetExecutionSnapshot(GetExecutionSnapshotRequest request, ServerCallContext context)
    {
        var id = ParseId(request.ExecutionId);
        var accepted = await db.ExecutionRequests.AsNoTracking()
            .SingleOrDefaultAsync(r => r.Id == id, context.CancellationToken);
        if (accepted?.Snapshot is not { } snapshot)
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"Execution request '{id}' was not found."));
        }

        var reply = new ExecutionSnapshot
        {
            ExecutionId = accepted.Id.ToString(),
            WorkflowId = accepted.WorkflowId.ToString(),
            WorkflowName = snapshot.WorkflowName,
            TriggerType = accepted.TriggerType.ToString(),
            TriggerPayloadJson = accepted.Payload,
        };
        foreach (var step in snapshot.Steps)
        {
            var message = new SnapshotStep { Name = step.Name, ActionType = step.ActionType.ToString() };
            message.Configuration.Add(step.Configuration.ToDictionary());
            if (step.Condition is { } condition)
            {
                message.Condition = new StepCondition { Field = condition.Field, Operator = condition.Operator.ToString() };
                if (condition.Value is not null)
                {
                    message.Condition.Value = condition.Value;
                }
            }

            reply.Steps.Add(message);
        }

        return reply;
    }

    public override async Task<ConfirmAcceptedReply> ConfirmAccepted(ConfirmAcceptedRequest request, ServerCallContext context)
    {
        var id = ParseId(request.ExecutionId);
        var now = clock.GetUtcNow();
        await db.ExecutionRequests
            .Where(r => r.Id == id && r.ConfirmedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ConfirmedAt, now), context.CancellationToken);
        return new ConfirmAcceptedReply();
    }

    private static Guid ParseId(string value) => Guid.TryParse(value, out var id)
        ? id
        : throw new RpcException(new Status(StatusCode.InvalidArgument, "Execution id must be a GUID."));
}
