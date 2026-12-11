using AutomateX.Common;
using AutomateX.ExecutionService.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace AutomateX.ExecutionService.Application;

public interface IExecutionRepository
{
    Task<bool> ExistsAsync(Guid id, CancellationToken ct);
    Task<Execution?> FindAsync(Guid id, CancellationToken ct);
    void Add(Execution execution);
    Task SaveChangesAsync(CancellationToken ct);
}

/// <summary>The workflow service, as seen from here.</summary>
public interface IWorkflowSnapshotSource
{
    /// <summary>Returns null when the workflow service does not know the execution.</summary>
    Task<AcceptedSnapshot?> GetAsync(Guid executionId, CancellationToken ct);
    Task ConfirmAcceptedAsync(Guid executionId, CancellationToken ct);
}

/// <summary>Durably records a requested execution. Safe to repeat: the execution id is the primary key.</summary>
public sealed record AcceptExecutionCommand(Guid ExecutionId, Guid WorkflowId) : IRequest;

public sealed class AcceptExecutionHandler(
    IExecutionRepository repository, IWorkflowSnapshotSource source, TimeProvider clock, ILogger<AcceptExecutionHandler> logger)
    : IRequestHandler<AcceptExecutionCommand>
{
    public async Task Handle(AcceptExecutionCommand command, CancellationToken ct)
    {
        if (await repository.ExistsAsync(command.ExecutionId, ct))
        {
            logger.LogInformation("Ignored a duplicate request for execution {ExecutionId}", command.ExecutionId);
        }
        else
        {
            await AcceptAsync(command, ct);
        }

        await source.ConfirmAcceptedAsync(command.ExecutionId, ct);
    }

    private async Task AcceptAsync(AcceptExecutionCommand command, CancellationToken ct)
    {
        var snapshot = await source.GetAsync(command.ExecutionId, ct);
        if (snapshot is null || snapshot.WorkflowId != command.WorkflowId)
        {
            throw new NotFoundException("Execution request", command.ExecutionId);
        }

        repository.Add(Execution.Accept(snapshot, clock.GetUtcNow()));
        try
        {
            await repository.SaveChangesAsync(ct);
            logger.LogInformation("Accepted execution {ExecutionId}", command.ExecutionId);
        }
        catch (DbUpdateException)
        {
            // Two deliveries can race past the check above; the primary key decides.
            if (!await repository.ExistsAsync(command.ExecutionId, ct))
            {
                throw;
            }
        }
    }
}
