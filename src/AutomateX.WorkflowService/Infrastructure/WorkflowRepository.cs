using AutomateX.WorkflowService.Application;
using AutomateX.WorkflowService.Domain;
using Microsoft.EntityFrameworkCore;

namespace AutomateX.WorkflowService.Infrastructure;

internal sealed class WorkflowRepository(WorkflowDbContext db) : IWorkflowRepository
{
    public Task<Workflow?> FindAsync(Guid id, CancellationToken ct) =>
        db.Workflows
            .Include(w => w.Steps.OrderBy(s => s.Order))
            .SingleOrDefaultAsync(w => w.Id == id, ct);

    public Task<bool> WebhookPathExistsAsync(string path, Guid? excludedWorkflowId, CancellationToken ct) =>
        db.Workflows.AnyAsync(w => w.Trigger.WebhookPath == path && w.Id != excludedWorkflowId, ct);

    public void Add(Workflow workflow) => db.Workflows.Add(workflow);

    public Task<Workflow?> FindByWebhookPathAsync(string path, CancellationToken ct) =>
        db.Workflows.AsNoTracking().SingleOrDefaultAsync(w => w.Trigger.WebhookPath == path, ct);

    public Task<ExecutionRequest?> FindExecutionRequestAsync(Guid workflowId, string idempotencyKey, CancellationToken ct) =>
        db.ExecutionRequests.AsNoTracking()
            .SingleOrDefaultAsync(r => r.WorkflowId == workflowId && r.IdempotencyKey == idempotencyKey, ct);

    public void Add(ExecutionRequest request) => db.ExecutionRequests.Add(request);

    public void Remove(Workflow workflow) => db.Workflows.Remove(workflow);

    public Task SaveChangesAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}
