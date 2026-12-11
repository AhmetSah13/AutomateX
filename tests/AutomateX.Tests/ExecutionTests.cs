using AutomateX.Common;
using AutomateX.ExecutionService.Application;
using AutomateX.ExecutionService.Domain;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutomateX.Tests;

public class ExecutionTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Execution_succeeds_after_all_steps_succeed()
    {
        var execution = NewExecution();
        execution.Start(Now);
        var step = Assert.Single(execution.Steps);
        step.Start(Now);
        step.Succeed(Now);
        execution.Succeed(Now.AddSeconds(1));

        Assert.Equal(ExecutionStatus.Succeeded, execution.Status);
        Assert.Equal(Now, execution.StartedAt);
        Assert.Equal(Now.AddSeconds(1), execution.CompletedAt);
    }

    [Fact]
    public void Execution_cannot_succeed_with_unfinished_steps()
    {
        var execution = NewExecution();
        execution.Start(Now);

        Assert.Throws<ConflictException>(() => execution.Succeed(Now));
        Assert.Equal(ExecutionStatus.Running, execution.Status);
    }

    [Fact]
    public void Failure_records_the_error_and_is_final()
    {
        var execution = NewExecution();
        execution.Start(Now);
        execution.Fail("timeout", Now);

        Assert.Equal("timeout", execution.Error);
        Assert.Throws<ConflictException>(() => execution.Start(Now));
        Assert.Throws<ConflictException>(() => execution.Fail("again", Now));
    }

    [Fact]
    public void Pending_execution_cannot_skip_running() =>
        Assert.Throws<ConflictException>(() => NewExecution().Fail("error", Now));

    private static Execution NewExecution() => ExecutionSamples.Execution(new StepSnapshot("call", ActionType.HttpRequest));
}

public class AcceptExecutionTests
{
    private readonly FakeExecutionRepository _repository = new();
    private readonly FakeSource _source = new();

    [Fact]
    public async Task Duplicate_deliveries_create_one_execution_with_the_accepted_definition()
    {
        var snapshot = ExecutionSamples.Snapshot(new StepSnapshot("call", ActionType.HttpRequest));
        _source.Snapshot = snapshot;

        await Accept(snapshot.ExecutionId, snapshot.WorkflowId);
        await Accept(snapshot.ExecutionId, snapshot.WorkflowId);

        var saved = Assert.Single(_repository.Executions);
        Assert.Equal((snapshot.ExecutionId, ExecutionStatus.Pending), (saved.Id, saved.Status));
        Assert.Equal("call", Assert.Single(saved.Steps).Name);
        Assert.Equal(2, _source.Confirmed);
    }

    [Fact]
    public async Task Request_for_another_workflow_is_refused()
    {
        _source.Snapshot = ExecutionSamples.Snapshot();

        await Assert.ThrowsAsync<NotFoundException>(() => Accept(_source.Snapshot.ExecutionId, Guid.NewGuid()));
        Assert.Empty(_repository.Executions);
    }

    private Task Accept(Guid executionId, Guid workflowId) =>
        new AcceptExecutionHandler(_repository, _source, TimeProvider.System, NullLogger<AcceptExecutionHandler>.Instance)
            .Handle(new AcceptExecutionCommand(executionId, workflowId), TestContext.Current.CancellationToken);

    private sealed class FakeSource : IWorkflowSnapshotSource
    {
        public AcceptedSnapshot? Snapshot { get; set; }
        public int Confirmed { get; private set; }

        public Task<AcceptedSnapshot?> GetAsync(Guid executionId, CancellationToken ct) => Task.FromResult(Snapshot);

        public Task ConfirmAcceptedAsync(Guid executionId, CancellationToken ct)
        {
            Confirmed++;
            return Task.CompletedTask;
        }
    }
}

public class ExecutionProcessorTests
{
    [Fact]
    public async Task Steps_run_in_order_and_unmet_conditions_skip()
    {
        var execution = ExecutionSamples.Execution(
            new StepSnapshot("first", ActionType.HttpRequest),
            new StepSnapshot("skipped", ActionType.HttpRequest, Condition: new("steps.1.ran", ConditionOperator.EqualTo, "nothing")),
            new StepSnapshot("last", ActionType.HttpRequest, Condition: new("steps.1.ran", ConditionOperator.EqualTo, "first")));
        var action = new FakeAction();

        await Process(execution, action);

        Assert.Equal(ExecutionStatus.Succeeded, execution.Status);
        Assert.Equal(["first", "last"], action.Ran);
        Assert.Equal(ExecutionStatus.Skipped, execution.Steps[1].Status);
    }

    [Fact]
    public async Task Failure_stops_the_execution()
    {
        var execution = ExecutionSamples.Execution(
            new StepSnapshot("bad", ActionType.HttpRequest), new StepSnapshot("after", ActionType.HttpRequest));

        await Process(execution, new FakeAction { Error = new ActionFailedException("boom") });

        Assert.Equal("Step 1 failed: boom", execution.Error);
        Assert.Equal([ExecutionStatus.Failed, ExecutionStatus.Skipped], execution.Steps.Select(s => s.Status));
    }

    [Fact]
    public async Task Unexpected_errors_are_not_exposed()
    {
        var execution = ExecutionSamples.Execution(new StepSnapshot("bad", ActionType.HttpRequest));

        await Process(execution, new FakeAction { Error = new InvalidOperationException("password=secret") });

        Assert.Equal(ExecutionStatus.Failed, execution.Status);
        Assert.DoesNotContain("secret", execution.Error);
    }

    [Theory]
    [InlineData(true, ExecutionStatus.Succeeded, 1)]
    [InlineData(false, ExecutionStatus.Failed, 0)]
    public async Task Interrupted_step_is_repeated_only_when_safe(bool canRepeat, ExecutionStatus expected, int runs)
    {
        var execution = ExecutionSamples.Execution(new StepSnapshot("interrupted", ActionType.HttpRequest));
        execution.Start(DateTimeOffset.UtcNow);
        execution.Steps[0].Start(DateTimeOffset.UtcNow);
        var action = new FakeAction { Repeatable = canRepeat };

        await Process(execution, action);

        Assert.Equal(expected, execution.Status);
        Assert.Equal(runs, action.Ran.Count);
    }

    private static Task Process(Execution execution, IWorkflowAction action)
    {
        var repository = new FakeExecutionRepository();
        repository.Add(execution);
        return new ExecutionProcessor(repository, [action], TimeProvider.System, NullLogger<ExecutionProcessor>.Instance)
            .ProcessAsync(execution.Id, CancellationToken.None, TestContext.Current.CancellationToken);
    }

    private sealed class FakeAction : IWorkflowAction
    {
        public List<string> Ran { get; } = [];
        public Exception? Error { get; init; }
        public bool Repeatable { get; init; } = true;
        public ActionType Type => ActionType.HttpRequest;

        public bool CanRepeat(StepExecution step) => Repeatable;

        public Task<string> ExecuteAsync(Execution execution, StepExecution step, CancellationToken ct)
        {
            Ran.Add(step.Name);
            return Error is null ? Task.FromResult($$"""{"ran":"{{step.Name}}"}""") : Task.FromException<string>(Error);
        }
    }
}

public class ConditionTests
{
    [Theory]
    [InlineData("trigger.order.total", ConditionOperator.GreaterThan, "99.5", true)]
    [InlineData("order.total", ConditionOperator.GreaterThan, "100", false)]
    [InlineData("order.total", ConditionOperator.LessThan, "100.5", true)]
    [InlineData("order.total", ConditionOperator.EqualTo, "100.0", true)]
    [InlineData("status", ConditionOperator.EqualTo, "paid", true)]
    [InlineData("status", ConditionOperator.EqualTo, "PAID", false)]
    [InlineData("status", ConditionOperator.GreaterThan, "1", false)] // not a number
    [InlineData("active", ConditionOperator.EqualTo, "true", true)]
    [InlineData("tags.1", ConditionOperator.EqualTo, "b", true)]
    [InlineData("missing", ConditionOperator.NotEqualTo, "x", true)]
    [InlineData("missing.deep", ConditionOperator.Exists, null, false)]
    [InlineData("empty", ConditionOperator.Exists, null, false)] // JSON null
    [InlineData("order", ConditionOperator.Exists, null, true)]
    [InlineData("steps.9.anything", ConditionOperator.Exists, null, false)]
    public void Conditions_read_the_trigger_payload(string field, ConditionOperator op, string? value, bool expected)
    {
        const string Payload = """{"status":"paid","active":true,"empty":null,"tags":["a","b"],"order":{"total":100}}""";
        var execution = Execution.Accept(ExecutionSamples.Snapshot() with { TriggerPayload = Payload }, DateTimeOffset.UtcNow);

        Assert.Equal(expected, ConditionEvaluator.IsMet(new StepCondition(field, op, value), execution));
    }
}

internal static class ExecutionSamples
{
    public static AcceptedSnapshot Snapshot(params StepSnapshot[] steps) =>
        new(Guid.NewGuid(), Guid.NewGuid(), "sample", "Manual", "{}", steps);

    public static Execution Execution(params StepSnapshot[] steps) =>
        AutomateX.ExecutionService.Domain.Execution.Accept(Snapshot(steps), new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
}

internal sealed class FakeExecutionRepository : IExecutionRepository
{
    public List<Execution> Executions { get; } = [];

    public Task<bool> ExistsAsync(Guid id, CancellationToken ct) => Task.FromResult(Executions.Any(e => e.Id == id));

    public Task<Execution?> FindAsync(Guid id, CancellationToken ct) => Task.FromResult(Executions.SingleOrDefault(e => e.Id == id));

    public void Add(Execution execution) => Executions.Add(execution);

    public Task SaveChangesAsync(CancellationToken ct) => Task.CompletedTask;
}
