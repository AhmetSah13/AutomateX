using AutomateX.Common;
using AutomateX.WorkflowService.Domain;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace AutomateX.WorkflowService.Application;

/// <summary>Accepts an execution. Requests with the same idempotency key resolve to the same execution.</summary>
public sealed record RequestExecutionCommand(
    Guid WorkflowId,
    string RequestedBy,
    TriggerType TriggerType = TriggerType.Manual,
    string Payload = "{}",
    string? IdempotencyKey = null) : IRequest<AcceptedExecution>;

/// <summary><see cref="Id"/> is the execution id to look up in the execution service.</summary>
public sealed record AcceptedExecution(
    Guid Id, Guid WorkflowId, TriggerType TriggerType, string RequestedBy, DateTimeOffset RequestedAt)
{
    public static AcceptedExecution From(ExecutionRequest r) =>
        new(r.Id, r.WorkflowId, r.TriggerType, r.RequestedBy, r.RequestedAt);
}

public sealed class RequestExecutionValidator : AbstractValidator<RequestExecutionCommand>
{
    public RequestExecutionValidator() =>
        RuleFor(x => x.IdempotencyKey).MaximumLength(WorkflowLimits.IdempotencyKey);
}

public sealed class RequestExecutionHandler(IWorkflowRepository repository, TimeProvider clock)
    : IRequestHandler<RequestExecutionCommand, AcceptedExecution>
{
    public async Task<AcceptedExecution> Handle(RequestExecutionCommand command, CancellationToken ct)
    {
        if (await FindExistingAsync(command, ct) is { } existing)
        {
            return existing;
        }

        var workflow = await repository.GetAsync(command.WorkflowId, ct);
        var request = workflow.RequestExecution(
            command.RequestedBy, clock.GetUtcNow(), command.TriggerType, command.Payload, command.IdempotencyKey);
        repository.Add(request);

        try
        {
            await repository.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // A concurrent request with the same key may have won the unique index.
            if (await FindExistingAsync(command, ct) is { } winner)
            {
                return winner;
            }

            throw;
        }

        return AcceptedExecution.From(request);
    }

    private async Task<AcceptedExecution?> FindExistingAsync(RequestExecutionCommand command, CancellationToken ct)
    {
        if (command.IdempotencyKey is null
            || await repository.FindExecutionRequestAsync(command.WorkflowId, command.IdempotencyKey, ct) is not { } existing)
        {
            return null;
        }

        return existing.Payload == command.Payload
            ? AcceptedExecution.From(existing)
            : throw new ConflictException("The idempotency key was already used with a different payload.");
    }
}
