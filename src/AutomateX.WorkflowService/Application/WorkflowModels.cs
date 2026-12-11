using System.Text.Json.Serialization;
using AutomateX.WorkflowService.Domain;

namespace AutomateX.WorkflowService.Application;

public sealed record TriggerModel(
    [property: JsonRequired] TriggerType Type,
    string? WebhookPath = null,
    string? CronExpression = null,
    string? TimeZone = null);

public sealed record ConditionModel(string Field, [property: JsonRequired] ConditionOperator Operator, string? Value = null);

public sealed record StepModel(
    string Name,
    [property: JsonRequired] ActionType ActionType,
    Dictionary<string, string> Configuration,
    ConditionModel? Condition = null);

/// <summary>The editable part of a workflow, shared by create and update.</summary>
public record WorkflowDefinition(string Name, string? Description, TriggerModel Trigger, IReadOnlyList<StepModel> Steps)
{
    public WorkflowTrigger ToTrigger() =>
        new(Trigger.Type, Trigger.WebhookPath, Trigger.CronExpression, Trigger.TimeZone);

    public IEnumerable<WorkflowStep> ToSteps() => Steps.Select(s => new WorkflowStep(
        s.Name,
        s.ActionType,
        s.Configuration,
        s.Condition is { } c ? new StepCondition(c.Field, c.Operator, c.Value) : null));
}

public sealed record StepDetails(
    Guid Id, int Order, string Name, ActionType ActionType, IReadOnlyDictionary<string, string> Configuration, StepCondition? Condition);

public sealed record WorkflowDetails(
    Guid Id,
    string Name,
    string? Description,
    bool IsEnabled,
    WorkflowTrigger Trigger,
    IReadOnlyList<StepDetails> Steps,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static WorkflowDetails From(Workflow w) => new(
        w.Id,
        w.Name,
        w.Description,
        w.IsEnabled,
        w.Trigger,
        w.Steps.OrderBy(s => s.Order)
            .Select(s => new StepDetails(s.Id, s.Order, s.Name, s.ActionType, s.Configuration, s.Condition))
            .ToList(),
        w.CreatedAt,
        w.UpdatedAt);
}

public sealed record WorkflowSummary
{
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    public string? Description { get; init; }
    public bool IsEnabled { get; init; }
    public TriggerType TriggerType { get; init; }
    public int StepCount { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; init; }
}
