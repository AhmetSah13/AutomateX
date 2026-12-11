namespace AutomateX.WorkflowService.Domain;

public sealed record SnapshotStep(
    string Name, ActionType ActionType, IReadOnlyDictionary<string, string> Configuration, StepCondition? Condition);

/// <summary>The definition an accepted execution runs, frozen so later edits cannot alter it.</summary>
public sealed record WorkflowSnapshot(string WorkflowName, IReadOnlyList<SnapshotStep> Steps);

/// <summary>
/// An accepted request to run a workflow. Its id is the execution id everywhere. The row doubles as
/// the transactional outbox entry: it is published until the execution service confirms it.
/// </summary>
public sealed class ExecutionRequest
{
    private ExecutionRequest()
    {
    }

    internal ExecutionRequest(
        Guid workflowId, string requestedBy, DateTimeOffset requestedAt,
        TriggerType triggerType, string payload, string? idempotencyKey, WorkflowSnapshot snapshot)
    {
        Id = Guid.CreateVersion7();
        WorkflowId = workflowId;
        RequestedBy = requestedBy;
        RequestedAt = requestedAt;
        TriggerType = triggerType;
        Payload = payload;
        IdempotencyKey = idempotencyKey;
        Snapshot = snapshot;
    }

    public Guid Id { get; private set; }
    public Guid WorkflowId { get; private set; }
    public string RequestedBy { get; private set; } = "";
    public DateTimeOffset RequestedAt { get; private set; }

    /// <summary>How this run was started, which can differ from the workflow's configured trigger.</summary>
    public TriggerType TriggerType { get; private set; }

    /// <summary>JSON object supplied by the trigger.</summary>
    public string Payload { get; private set; } = "{}";

    /// <summary>Unique per workflow when present.</summary>
    public string? IdempotencyKey { get; private set; }

    /// <summary>Null only for requests recorded in Phase 1, before execution existed; those are never published.</summary>
    public WorkflowSnapshot? Snapshot { get; private set; }

    public DateTimeOffset? PublishedAt { get; private set; }
    public DateTimeOffset? ConfirmedAt { get; private set; }
}
