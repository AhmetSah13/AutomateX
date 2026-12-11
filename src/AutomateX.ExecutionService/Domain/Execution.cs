using AutomateX.Common;

namespace AutomateX.ExecutionService.Domain;

public enum ExecutionStatus
{
    Pending,
    Running,
    Succeeded,
    Failed,

    /// <summary>Steps only: the step was not run.</summary>
    Skipped,
}

public enum ActionType
{
    HttpRequest,
    EmailNotification,
    ReportGeneration,
}

public enum ConditionOperator
{
    EqualTo,
    NotEqualTo,
    GreaterThan,
    LessThan,
    Exists,
}

public sealed record StepCondition(string Field, ConditionOperator Operator, string? Value);

public sealed record StepSnapshot(
    string Name,
    ActionType ActionType,
    IReadOnlyDictionary<string, string>? Configuration = null,
    StepCondition? Condition = null);

/// <summary>What the workflow service accepted for execution.</summary>
public sealed record AcceptedSnapshot(
    Guid ExecutionId, Guid WorkflowId, string WorkflowName, string TriggerType, string TriggerPayload, IReadOnlyList<StepSnapshot> Steps);

/// <summary>Status rules shared by executions and their steps: Pending → Running → Succeeded | Failed. Steps may also go Pending → Skipped.</summary>
public abstract class ExecutionUnit
{
    public Guid Id { get; protected init; }
    public ExecutionStatus Status { get; private set; } = ExecutionStatus.Pending;
    public DateTimeOffset? StartedAt { get; private set; }
    public DateTimeOffset? CompletedAt { get; private set; }
    public string? Error { get; private set; }

    public virtual void Start(DateTimeOffset now)
    {
        Transition(ExecutionStatus.Pending, ExecutionStatus.Running);
        StartedAt = now;
    }

    public virtual void Succeed(DateTimeOffset now)
    {
        Transition(ExecutionStatus.Running, ExecutionStatus.Succeeded);
        CompletedAt = now;
    }

    public void Fail(string error, DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(error);
        Transition(ExecutionStatus.Running, ExecutionStatus.Failed);
        Error = error;
        CompletedAt = now;
    }

    protected void Transition(ExecutionStatus expected, ExecutionStatus next)
    {
        if (Status != expected)
        {
            throw new ConflictException($"{GetType().Name} cannot move from {Status} to {next}.");
        }

        Status = next;
    }
}

public sealed class Execution : ExecutionUnit
{
    private readonly List<StepExecution> _steps = [];

    private Execution()
    {
    }

    public Guid WorkflowId { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>The trigger fields are null only for records created in Phase 1, which cannot be run.</summary>
    public string? WorkflowName { get; private set; }
    public string? TriggerType { get; private set; }
    public string? TriggerPayload { get; private set; }
    public IReadOnlyList<StepExecution> Steps => _steps;

    public static Execution Accept(AcceptedSnapshot snapshot, DateTimeOffset now)
    {
        var execution = new Execution
        {
            Id = snapshot.ExecutionId,
            WorkflowId = snapshot.WorkflowId,
            WorkflowName = snapshot.WorkflowName,
            TriggerType = snapshot.TriggerType,
            TriggerPayload = snapshot.TriggerPayload,
            CreatedAt = now,
        };
        execution._steps.AddRange(snapshot.Steps.Select((s, index) => new StepExecution(index + 1, s)));
        return execution;
    }

    public override void Succeed(DateTimeOffset now)
    {
        if (_steps.Any(s => s.Status is not (ExecutionStatus.Succeeded or ExecutionStatus.Skipped)))
        {
            throw new ConflictException("An execution can only succeed after all of its steps have succeeded or been skipped.");
        }

        base.Succeed(now);
    }

    /// <summary>Fails the step and the execution; the steps after it will never run.</summary>
    public void FailAt(StepExecution step, string error, DateTimeOffset now)
    {
        step.Fail(error, now);
        foreach (var pending in _steps.Where(s => s.Status == ExecutionStatus.Pending))
        {
            pending.Skip("An earlier step failed.");
        }

        Fail($"Step {step.Order} failed: {error}", now);
    }
}

public sealed class StepExecution : ExecutionUnit
{
    private StepExecution()
    {
    }

    internal StepExecution(int order, StepSnapshot snapshot)
    {
        Id = Guid.CreateVersion7();
        Order = order;
        Name = snapshot.Name;
        ActionType = snapshot.ActionType;
        Configuration = snapshot.Configuration ?? new Dictionary<string, string>();
        Condition = snapshot.Condition;
    }

    public Guid ExecutionId { get; private set; }
    public int Order { get; private set; }
    public string Name { get; private set; } = "";
    public ActionType ActionType { get; private set; }
    public IReadOnlyDictionary<string, string> Configuration { get; private set; } = new Dictionary<string, string>();
    public StepCondition? Condition { get; private set; }

    /// <summary>How many times the action was started; above one only after an interruption.</summary>
    public int RunCount { get; private set; }

    /// <summary>JSON produced by the action, available to later conditions.</summary>
    public string? Output { get; private set; }
    public string? SkipReason { get; private set; }

    public override void Start(DateTimeOffset now)
    {
        base.Start(now);
        RunCount = 1;
    }

    /// <summary>Runs the action again after the worker stopped while it was in progress.</summary>
    public void Resume() => RunCount++;

    public void Succeed(string output, DateTimeOffset now)
    {
        Succeed(now);
        Output = output;
    }

    public void Skip(string reason)
    {
        Transition(ExecutionStatus.Pending, ExecutionStatus.Skipped);
        SkipReason = reason;
    }
}
