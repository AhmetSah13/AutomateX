using AutomateX.Common;
using AutomateX.ExecutionService.Application;
using AutomateX.ExecutionService.Domain;
using AutomateX.ExecutionService.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace AutomateX.IntegrationTests;

public class ExecutionDatabaseTests(SqlServerFixture server)
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Migrations_build_the_current_model_and_can_be_reapplied()
    {
        var database = await CreateDatabaseAsync();

        await using var db = database.NewContext();
        await db.Database.MigrateAsync(Ct);
        Assert.Empty(await db.Database.GetPendingMigrationsAsync(Ct));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task Concurrent_deliveries_of_one_request_create_one_execution()
    {
        var database = await CreateDatabaseAsync();
        var snapshot = Snapshot(Guid.NewGuid(), Step("first"), Step("second"));
        var source = new FakeSource(snapshot);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(
            async () =>
            {
                await using var db = database.NewContext();
                var handler = new AcceptExecutionHandler(
                    new ExecutionRepository(db), source, TimeProvider.System, NullLogger<AcceptExecutionHandler>.Instance);
                await handler.Handle(new AcceptExecutionCommand(snapshot.ExecutionId, snapshot.WorkflowId), Ct);
            },
            Ct)));

        await using var check = database.NewContext();
        var execution = await check.Executions.Include(e => e.Steps).SingleAsync(Ct);
        Assert.Equal(snapshot.ExecutionId, execution.Id);
        Assert.Equal(2, execution.Steps.Count);
    }

    [Fact]
    public async Task A_second_worker_cannot_start_an_execution_that_is_already_running()
    {
        var database = await CreateDatabaseAsync();
        await SaveAsync(database, Execution.Accept(Snapshot(Guid.NewGuid(), Step("call")), Now));

        await using var first = database.NewContext();
        await using var second = database.NewContext();
        (await first.Executions.SingleAsync(Ct)).Start(Now);
        (await second.Executions.SingleAsync(Ct)).Start(Now);

        await first.SaveChangesAsync(Ct);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Each_status_change_is_committed_as_the_execution_runs()
    {
        var database = await CreateDatabaseAsync();
        var execution = Execution.Accept(
            Snapshot(
                Guid.NewGuid(),
                Step("works"),
                Step("conditional") with { Condition = new StepCondition("steps.1.ok", ConditionOperator.EqualTo, "false") },
                Step("breaks"),
                Step("never reached")),
            Now);
        await SaveAsync(database, execution);
        var seenWhileRunning = new List<(ExecutionStatus, ExecutionStatus)>();
        var action = new FakeAction(async step =>
        {
            var committed = await LoadAsync(database, execution.Id);
            seenWhileRunning.Add((committed.Status, committed.Steps.Single(s => s.Id == step.Id).Status));
            return step.Name == "works" ? """{"ok":true}""" : throw new ActionFailedException("no luck");
        });

        await ProcessAsync(database, execution.Id, action);

        Assert.Equal(Enumerable.Repeat((ExecutionStatus.Running, ExecutionStatus.Running), 2), seenWhileRunning);
        var result = await LoadAsync(database, execution.Id);
        Assert.Equal((ExecutionStatus.Failed, "Step 3 failed: no luck"), (result.Status, result.Error));
        Assert.NotNull(result.StartedAt);
        Assert.NotNull(result.CompletedAt);
        Assert.Equal(
            [ExecutionStatus.Succeeded, ExecutionStatus.Skipped, ExecutionStatus.Failed, ExecutionStatus.Skipped],
            result.Steps.OrderBy(s => s.Order).Select(s => s.Status));
        Assert.Equal("""{"ok":true}""", result.Steps.Single(s => s.Order == 1).Output);
    }

    [Fact]
    public async Task Interrupted_execution_resumes_without_repeating_finished_steps()
    {
        var database = await CreateDatabaseAsync();
        var execution = Execution.Accept(Snapshot(Guid.NewGuid(), Step("done"), Step("interrupted")), Now);
        execution.Start(Now);
        execution.Steps[0].Start(Now);
        execution.Steps[0].Succeed("{}", Now);
        execution.Steps[1].Start(Now);
        await SaveAsync(database, execution);
        var ran = new List<string>();
        var action = new FakeAction(step =>
        {
            ran.Add(step.Name);
            return Task.FromResult("{}");
        });

        await ProcessAsync(database, execution.Id, action);

        Assert.Equal(["interrupted"], ran);
        var result = await LoadAsync(database, execution.Id);
        Assert.Equal(ExecutionStatus.Succeeded, result.Status);
        Assert.Equal(2, result.Steps.Single(s => s.Order == 2).RunCount);
    }

    [Fact]
    public async Task List_and_statistics_filter_and_page()
    {
        var database = await CreateDatabaseAsync();
        var workflowId = Guid.NewGuid();
        var oldest = Execution.Accept(Snapshot(workflowId), Now);
        var failed = Execution.Accept(Snapshot(workflowId, Step("call")), Now.AddMinutes(1));
        failed.Start(Now);
        failed.Fail("error", Now.AddSeconds(2));
        var newest = Execution.Accept(Snapshot(workflowId), Now.AddMinutes(2));
        var unrelated = Execution.Accept(Snapshot(Guid.NewGuid()), Now.AddMinutes(3));
        await SaveAsync(database, oldest, failed, newest, unrelated);
        var connections = new SqlConnectionFactory(database.ConnectionString);
        var list = new ListExecutionsHandler(connections);

        var page1 = await list.Handle(new ListExecutionsQuery(workflowId, PageSize: 2), Ct);
        var page2 = await list.Handle(new ListExecutionsQuery(workflowId, Page: 2, PageSize: 2), Ct);
        var failures = await list.Handle(new ListExecutionsQuery(Status: ExecutionStatus.Failed), Ct);
        var statistics = await new GetExecutionStatisticsHandler(connections).Handle(new GetExecutionStatisticsQuery(workflowId), Ct);

        Assert.Equal((3, 3), (page1.TotalCount, page2.TotalCount));
        Assert.Equal([newest.Id, failed.Id], page1.Items.Select(e => e.Id));
        Assert.Equal([oldest.Id], page2.Items.Select(e => e.Id));
        var failure = Assert.Single(failures.Items);
        Assert.Equal((failed.Id, ExecutionStatus.Failed, "error", 1), (failure.Id, failure.Status, failure.Error, failure.StepCount));
        Assert.Equal((3, 2, 1, 2000d), (statistics.Total, statistics.Pending, statistics.Failed, statistics.AverageDurationMs));
    }

    private Task<TestDatabase<ExecutionDbContext>> CreateDatabaseAsync() =>
        server.CreateDatabaseAsync<ExecutionDbContext>(options => new ExecutionDbContext(options));

    private static StepSnapshot Step(string name) => new(name, ActionType.HttpRequest);

    private static AcceptedSnapshot Snapshot(Guid workflowId, params StepSnapshot[] steps) =>
        new(Guid.NewGuid(), workflowId, "sample", "Manual", "{}", steps);

    private static async Task SaveAsync(TestDatabase<ExecutionDbContext> database, params Execution[] executions)
    {
        await using var db = database.NewContext();
        db.Executions.AddRange(executions);
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<Execution> LoadAsync(TestDatabase<ExecutionDbContext> database, Guid id)
    {
        await using var db = database.NewContext();
        return await db.Executions.Include(e => e.Steps).SingleAsync(e => e.Id == id, Ct);
    }

    private static async Task ProcessAsync(TestDatabase<ExecutionDbContext> database, Guid id, IWorkflowAction action)
    {
        await using var db = database.NewContext();
        var processor = new ExecutionProcessor(
            new ExecutionRepository(db), [action], TimeProvider.System, NullLogger<ExecutionProcessor>.Instance);
        await processor.ProcessAsync(id, stopping: Ct, Ct);
    }

    private sealed class FakeSource(AcceptedSnapshot snapshot) : IWorkflowSnapshotSource
    {
        public Task<AcceptedSnapshot?> GetAsync(Guid executionId, CancellationToken ct) => Task.FromResult<AcceptedSnapshot?>(snapshot);

        public Task ConfirmAcceptedAsync(Guid executionId, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class FakeAction(Func<StepExecution, Task<string>> run) : IWorkflowAction
    {
        public ActionType Type => ActionType.HttpRequest;

        public bool CanRepeat(StepExecution step) => true;

        public Task<string> ExecuteAsync(Execution execution, StepExecution step, CancellationToken ct) => run(step);
    }
}
