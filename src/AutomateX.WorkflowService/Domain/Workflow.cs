using System.Security.Cryptography;
using System.Text;
using AutomateX.Common;

namespace AutomateX.WorkflowService.Domain;

public enum TriggerType
{
    Manual,
    Webhook,
    Scheduled,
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

public sealed record WorkflowTrigger(TriggerType Type, string? WebhookPath, string? CronExpression, string? TimeZone);

/// <summary>A declarative comparison evaluated before a step runs. Deliberately not an expression language.</summary>
public sealed record StepCondition(string Field, ConditionOperator Operator, string? Value);

public sealed class Workflow
{
    private readonly List<WorkflowStep> _steps = [];

    private Workflow()
    {
    }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = "";
    public string? Description { get; private set; }
    public bool IsEnabled { get; private set; }
    public WorkflowTrigger Trigger { get; private set; } = null!;

    /// <summary>Secrets are random 256-bit values, so a fast hash is enough; the secret itself is never stored.</summary>
    public byte[]? WebhookSecretHash { get; private set; }
    public IReadOnlyList<WorkflowStep> Steps => _steps;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>New workflows start disabled so a definition is never live before it is reviewed.</summary>
    public static Workflow Create(
        string name, string? description, WorkflowTrigger trigger, IEnumerable<WorkflowStep> steps, DateTimeOffset now)
    {
        var workflow = new Workflow { Id = Guid.CreateVersion7(), CreatedAt = now };
        workflow.SetDefinition(name, description, trigger, steps, now);
        return workflow;
    }

    public void Update(
        string name, string? description, WorkflowTrigger trigger, IEnumerable<WorkflowStep> steps, DateTimeOffset now)
    {
        EnsureDisabled("updated");
        SetDefinition(name, description, trigger, steps, now);
    }

    public void Enable(DateTimeOffset now)
    {
        if (IsEnabled)
        {
            return;
        }

        if (_steps.Count == 0)
        {
            throw new ConflictException("A workflow needs at least one step before it can be enabled.");
        }

        IsEnabled = true;
        UpdatedAt = now;
    }

    public void Disable(DateTimeOffset now)
    {
        if (!IsEnabled)
        {
            return;
        }

        IsEnabled = false;
        UpdatedAt = now;
    }

    public void SetWebhookSecret(string secret)
    {
        if (Trigger.Type != TriggerType.Webhook)
        {
            throw new ConflictException("Only webhook workflows have a webhook secret.");
        }

        WebhookSecretHash = Hash(secret);
    }

    public bool VerifyWebhookSecret(string secret) =>
        WebhookSecretHash is not null && CryptographicOperations.FixedTimeEquals(WebhookSecretHash, Hash(secret));

    public void EnsureCanBeDeleted() => EnsureDisabled("deleted");

    public ExecutionRequest RequestExecution(
        string requestedBy,
        DateTimeOffset now,
        TriggerType triggerType = TriggerType.Manual,
        string payload = "{}",
        string? idempotencyKey = null)
    {
        if (!IsEnabled)
        {
            throw new ConflictException("Only enabled workflows can be executed.");
        }

        var snapshot = new WorkflowSnapshot(
            Name,
            _steps.OrderBy(s => s.Order)
                .Select(s => new SnapshotStep(s.Name, s.ActionType, s.Configuration, s.Condition))
                .ToList());
        return new ExecutionRequest(Id, requestedBy, now, triggerType, payload, idempotencyKey, snapshot);
    }

    private void SetDefinition(
        string name, string? description, WorkflowTrigger trigger, IEnumerable<WorkflowStep> steps, DateTimeOffset now)
    {
        Name = name;
        Description = description;
        Trigger = trigger;
        if (trigger.Type != TriggerType.Webhook)
        {
            WebhookSecretHash = null;
        }

        _steps.Clear();
        _steps.AddRange(steps);

        for (var i = 0; i < _steps.Count; i++)
        {
            _steps[i].SetOrder(i + 1);
        }

        UpdatedAt = now;
    }

    private static byte[] Hash(string secret) => SHA256.HashData(Encoding.UTF8.GetBytes(secret));

    private void EnsureDisabled(string operation)
    {
        if (IsEnabled)
        {
            throw new ConflictException($"An enabled workflow cannot be {operation}. Disable it first.");
        }
    }
}

public sealed class WorkflowStep
{
    private WorkflowStep()
    {
    }

    public WorkflowStep(
        string name, ActionType actionType, IReadOnlyDictionary<string, string> configuration, StepCondition? condition)
    {
        Id = Guid.CreateVersion7();
        Name = name;
        ActionType = actionType;
        Configuration = configuration;
        Condition = condition;
    }

    public Guid Id { get; private set; }
    public Guid WorkflowId { get; private set; }

    /// <summary>One-based position, assigned from the step's place in the definition.</summary>
    public int Order { get; private set; }
    public string Name { get; private set; } = "";
    public ActionType ActionType { get; private set; }
    public IReadOnlyDictionary<string, string> Configuration { get; private set; } = new Dictionary<string, string>();
    public StepCondition? Condition { get; private set; }

    internal void SetOrder(int order) => Order = order;
}
