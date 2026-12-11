using AutomateX.Common;
using AutomateX.WorkflowService.Domain;
using MediatR;

namespace AutomateX.WorkflowService.Application;

public interface IWorkflowRepository
{
    Task<Workflow?> FindAsync(Guid id, CancellationToken ct);
    Task<bool> WebhookPathExistsAsync(string path, Guid? excludedWorkflowId, CancellationToken ct);
    void Add(Workflow workflow);
    Task<Workflow?> FindByWebhookPathAsync(string path, CancellationToken ct);
    Task<ExecutionRequest?> FindExecutionRequestAsync(Guid workflowId, string idempotencyKey, CancellationToken ct);
    void Add(ExecutionRequest request);
    void Remove(Workflow workflow);
    Task SaveChangesAsync(CancellationToken ct);
}

public sealed record CreateWorkflowCommand(string Name, string? Description, TriggerModel Trigger, IReadOnlyList<StepModel> Steps)
    : WorkflowDefinition(Name, Description, Trigger, Steps), IRequest<WorkflowDetails>;

public sealed record UpdateWorkflowCommand(
    Guid Id, string Name, string? Description, TriggerModel Trigger, IReadOnlyList<StepModel> Steps)
    : WorkflowDefinition(Name, Description, Trigger, Steps), IRequest<WorkflowDetails>;

public sealed record SetWorkflowEnabledCommand(Guid Id, bool Enabled) : IRequest<WorkflowDetails>;

public sealed record DeleteWorkflowCommand(Guid Id) : IRequest;

public sealed class CreateWorkflowHandler(IWorkflowRepository repository, TimeProvider clock)
    : IRequestHandler<CreateWorkflowCommand, WorkflowDetails>
{
    public async Task<WorkflowDetails> Handle(CreateWorkflowCommand command, CancellationToken ct)
    {
        await repository.EnsureWebhookPathIsFreeAsync(command.Trigger.WebhookPath, null, ct);

        var workflow = Workflow.Create(
            command.Name, command.Description, command.ToTrigger(), command.ToSteps(), clock.GetUtcNow());
        repository.Add(workflow);
        await repository.SaveChangesAsync(ct);
        return WorkflowDetails.From(workflow);
    }
}

public sealed class UpdateWorkflowHandler(IWorkflowRepository repository, TimeProvider clock)
    : IRequestHandler<UpdateWorkflowCommand, WorkflowDetails>
{
    public async Task<WorkflowDetails> Handle(UpdateWorkflowCommand command, CancellationToken ct)
    {
        var workflow = await repository.GetAsync(command.Id, ct);
        await repository.EnsureWebhookPathIsFreeAsync(command.Trigger.WebhookPath, workflow.Id, ct);

        workflow.Update(command.Name, command.Description, command.ToTrigger(), command.ToSteps(), clock.GetUtcNow());
        await repository.SaveChangesAsync(ct);
        return WorkflowDetails.From(workflow);
    }
}

public sealed class SetWorkflowEnabledHandler(IWorkflowRepository repository, TimeProvider clock)
    : IRequestHandler<SetWorkflowEnabledCommand, WorkflowDetails>
{
    public async Task<WorkflowDetails> Handle(SetWorkflowEnabledCommand command, CancellationToken ct)
    {
        var workflow = await repository.GetAsync(command.Id, ct);
        if (command.Enabled)
        {
            workflow.Enable(clock.GetUtcNow());
        }
        else
        {
            workflow.Disable(clock.GetUtcNow());
        }

        await repository.SaveChangesAsync(ct);
        return WorkflowDetails.From(workflow);
    }
}

public sealed class DeleteWorkflowHandler(IWorkflowRepository repository) : IRequestHandler<DeleteWorkflowCommand>
{
    public async Task Handle(DeleteWorkflowCommand command, CancellationToken ct)
    {
        var workflow = await repository.GetAsync(command.Id, ct);
        workflow.EnsureCanBeDeleted();
        repository.Remove(workflow);
        await repository.SaveChangesAsync(ct);
    }
}

internal static class WorkflowRepositoryExtensions
{
    public static async Task<Workflow> GetAsync(this IWorkflowRepository repository, Guid id, CancellationToken ct) =>
        await repository.FindAsync(id, ct) ?? throw new NotFoundException(nameof(Workflow), id);

    public static async Task EnsureWebhookPathIsFreeAsync(
        this IWorkflowRepository repository, string? path, Guid? excludedWorkflowId, CancellationToken ct)
    {
        if (path is not null && await repository.WebhookPathExistsAsync(path, excludedWorkflowId, ct))
        {
            throw new ConflictException($"Webhook path '{path}' is already used by another workflow.");
        }
    }
}
