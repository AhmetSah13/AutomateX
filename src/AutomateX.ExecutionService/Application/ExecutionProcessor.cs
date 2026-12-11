using AutomateX.ExecutionService.Domain;

namespace AutomateX.ExecutionService.Application;

public interface IWorkflowAction
{
    ActionType Type { get; }

    /// <summary>Whether running again is safe when it is unknown if an earlier run took effect.</summary>
    bool CanRepeat(StepExecution step);

    /// <summary>Returns the step's output as JSON.</summary>
    Task<string> ExecuteAsync(Execution execution, StepExecution step, CancellationToken ct);
}

/// <summary>An expected failure. The message is stored and shown to users, so it must not contain secrets.</summary>
public sealed class ActionFailedException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Runs an execution's steps in order, saving after every transition so that a new worker can continue
/// where a stopped one left off.
/// </summary>
public sealed class ExecutionProcessor(
    IExecutionRepository repository, IEnumerable<IWorkflowAction> actions, TimeProvider clock, ILogger<ExecutionProcessor> logger)
{
    private const int MaxRunsPerStep = 3;

    /// <param name="stopping">Prevents further steps from starting.</param>
    /// <param name="ct">Aborts the step in progress, leaving it to be recovered.</param>
    public async Task ProcessAsync(Guid executionId, CancellationToken stopping, CancellationToken ct)
    {
        var execution = await repository.FindAsync(executionId, ct);
        if (execution is null || execution.Status is not (ExecutionStatus.Pending or ExecutionStatus.Running))
        {
            return;
        }

        if (execution.Status == ExecutionStatus.Pending)
        {
            execution.Start(clock.GetUtcNow());
            await repository.SaveChangesAsync(ct);
        }

        foreach (var step in execution.Steps.OrderBy(s => s.Order))
        {
            if (step.Status is ExecutionStatus.Succeeded or ExecutionStatus.Skipped)
            {
                continue;
            }

            if (stopping.IsCancellationRequested)
            {
                return;
            }

            await RunStepAsync(execution, step, ct);
            await repository.SaveChangesAsync(ct);
            if (execution.Status == ExecutionStatus.Failed)
            {
                logger.LogWarning("Execution {ExecutionId} failed at step {Order}", execution.Id, step.Order);
                return;
            }
        }

        execution.Succeed(clock.GetUtcNow());
        await repository.SaveChangesAsync(ct);
        logger.LogInformation("Execution {ExecutionId} succeeded", execution.Id);
    }

    private async Task RunStepAsync(Execution execution, StepExecution step, CancellationToken ct)
    {
        var action = actions.Single(a => a.Type == step.ActionType);

        if (step.Status == ExecutionStatus.Running)
        {
            // A previous worker stopped mid-action, so whether the action took effect is unknown.
            if (!action.CanRepeat(step) || step.RunCount >= MaxRunsPerStep)
            {
                execution.FailAt(
                    step, "Interrupted while running; the outcome is unknown and repeating it is not safe.", clock.GetUtcNow());
                return;
            }

            logger.LogWarning("Resuming interrupted step {Order} of execution {ExecutionId}", step.Order, execution.Id);
            step.Resume();
        }
        else if (step.Condition is { } condition && !ConditionEvaluator.IsMet(condition, execution))
        {
            step.Skip($"The condition on '{condition.Field}' was not met.");
            return;
        }
        else
        {
            step.Start(clock.GetUtcNow());
        }

        // Saved before acting: a step found in this state later is known to have possibly run.
        await repository.SaveChangesAsync(ct);

        try
        {
            step.Succeed(await action.ExecuteAsync(execution, step, ct), clock.GetUtcNow());
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Step {Order} of execution {ExecutionId} failed", step.Order, execution.Id);
            var reason = ex is ActionFailedException ? ex.Message : "The action failed unexpectedly.";
            execution.FailAt(step, reason, clock.GetUtcNow());
        }
    }
}
