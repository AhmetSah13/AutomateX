using System.Collections.Concurrent;
using AutomateX.Common;
using AutomateX.WorkflowService.Application;
using AutomateX.WorkflowService.Domain;
using AutomateX.WorkflowService.Infrastructure;
using Azure.Messaging.ServiceBus;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AutomateX.IntegrationTests;

public class WorkflowDatabaseTests(SqlServerFixture server)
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
    public async Task List_filters_and_pages_newest_first()
    {
        var database = await CreateDatabaseAsync();
        var webhook = new WorkflowTrigger(TriggerType.Webhook, "orders", null, null);
        await SaveAsync(
            database,
            NewWorkflow("Order import", 1),
            NewWorkflow("Order export", 2, enabled: true),
            NewWorkflow("100% report", 3),
            NewWorkflow("Order webhook", 4, trigger: webhook));
        var handler = new ListWorkflowsHandler(new SqlConnectionFactory(database.ConnectionString));
        async Task<(int Total, string[] Names)> List(ListWorkflowsQuery query)
        {
            var result = await handler.Handle(query, Ct);
            return (result.TotalCount, result.Items.Select(w => w.Name).ToArray());
        }

        Assert.Equal(["Order webhook", "100% report"], (await List(new() { PageSize = 2 })).Names);
        var (total, secondPage) = await List(new() { Page = 2, PageSize = 2 });
        Assert.Equal(4, total);
        Assert.Equal(["Order export", "Order import"], secondPage);
        Assert.Equal(["Order webhook", "Order export", "Order import"], (await List(new("Order"))).Names);
        Assert.Equal(["100% report"], (await List(new("%"))).Names); // not a wildcard
        Assert.Equal(["Order export"], (await List(new(IsEnabled: true))).Names);
        Assert.Equal(["Order webhook"], (await List(new(TriggerType: TriggerType.Webhook))).Names);
        Assert.Empty((await List(new("'; DROP TABLE Workflows; --"))).Names);
        Assert.Equal(1, (await handler.Handle(new ListWorkflowsQuery("import"), Ct)).Items.Single().StepCount);
    }

    [Fact]
    public async Task Accepted_request_keeps_its_definition_after_the_workflow_is_changed_and_deleted()
    {
        var database = await CreateDatabaseAsync();
        var workflow = NewWorkflow("original", enabled: true);
        await SaveAsync(database, workflow);
        var accepted = await RequestAsync(database, new RequestExecutionCommand(workflow.Id, "tester", Payload: """{"total":5}"""));

        await using (var db = database.NewContext())
        {
            var stored = await db.Workflows.Include(w => w.Steps).SingleAsync(Ct);
            stored.Disable(Now);
            stored.Update("changed", null, stored.Trigger, [NewStep("other")], Now);
            await db.SaveChangesAsync(Ct);
            db.Workflows.Remove(stored);
            await db.SaveChangesAsync(Ct);
        }

        await using var check = database.NewContext();
        var request = await check.ExecutionRequests.SingleAsync(Ct);
        Assert.Equal((accepted.Id, """{"total":5}"""), (request.Id, request.Payload));
        Assert.Null(request.PublishedAt);
        Assert.Equal("original", request.Snapshot!.WorkflowName);
        Assert.Equal("call", Assert.Single(request.Snapshot.Steps).Name);
    }

    [Fact]
    public async Task Concurrent_requests_with_one_idempotency_key_are_accepted_once()
    {
        var database = await CreateDatabaseAsync();
        var workflow = NewWorkflow("sample", enabled: true);
        await SaveAsync(database, workflow);
        var command = new RequestExecutionCommand(workflow.Id, "tester", IdempotencyKey: "key");

        var accepted = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => RequestAsync(database, command), Ct)));

        await using var db = database.NewContext();
        var stored = await db.ExecutionRequests.SingleAsync(Ct);
        Assert.All(accepted, a => Assert.Equal(stored.Id, a.Id));
        await Assert.ThrowsAsync<ConflictException>(() => RequestAsync(database, command with { Payload = """{"other":1}""" }));
    }

    [Fact]
    public async Task Outbox_request_survives_a_broker_failure_and_is_then_published()
    {
        var database = await CreateDatabaseAsync();
        var workflow = NewWorkflow("sample", enabled: true);
        await SaveAsync(database, workflow);
        var accepted = await RequestAsync(database, new RequestExecutionCommand(workflow.Id, "tester"));
        await using var services = new ServiceCollection().AddScoped(_ => database.NewContext()).BuildServiceProvider();
        var sender = new FakeSender();
        using var publisher = new ExecutionRequestPublisher(
            new FakeBus(sender),
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new OutboxOptions { Queue = "test" }),
            TimeProvider.System,
            NullLogger<ExecutionRequestPublisher>.Instance);

        await publisher.StartAsync(Ct);
        await sender.Failed.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        Assert.Null(await PublishedAtAsync()); // the send failed, so the row is still pending
        sender.IsUp.SetResult();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        while (await PublishedAtAsync() is null)
        {
            await Task.Delay(100, timeout.Token);
        }

        await publisher.StopAsync(Ct);
        Assert.Equal([accepted.Id.ToString()], sender.Sent);

        async Task<DateTimeOffset?> PublishedAtAsync()
        {
            await using var db = database.NewContext();
            return (await db.ExecutionRequests.SingleAsync(Ct)).PublishedAt;
        }
    }

    private Task<TestDatabase<WorkflowDbContext>> CreateDatabaseAsync() =>
        server.CreateDatabaseAsync<WorkflowDbContext>(options => new WorkflowDbContext(options));

    private static WorkflowStep NewStep(string name) => new(
        name, ActionType.HttpRequest, new Dictionary<string, string> { ["url"] = "https://example.com", ["method"] = "GET" }, null);

    private static Workflow NewWorkflow(string name, int day = 1, bool enabled = false, WorkflowTrigger? trigger = null)
    {
        var workflow = Workflow.Create(
            name, null, trigger ?? new WorkflowTrigger(TriggerType.Manual, null, null, null), [NewStep("call")], Now.AddDays(day));
        if (enabled)
        {
            workflow.Enable(Now.AddDays(day));
        }

        return workflow;
    }

    private static async Task SaveAsync(TestDatabase<WorkflowDbContext> database, params Workflow[] workflows)
    {
        await using var db = database.NewContext();
        db.Workflows.AddRange(workflows);
        await db.SaveChangesAsync(Ct);
    }

    private static async Task<AcceptedExecution> RequestAsync(TestDatabase<WorkflowDbContext> database, RequestExecutionCommand command)
    {
        await using var db = database.NewContext();
        return await new RequestExecutionHandler(new WorkflowRepository(db), TimeProvider.System).Handle(command, Ct);
    }

    private sealed class FakeBus(ServiceBusSender sender) : ServiceBusClient
    {
        public override ServiceBusSender CreateSender(string queueOrTopicName) => sender;
    }

    /// <summary>Fails every send until <see cref="IsUp"/> completes.</summary>
    private sealed class FakeSender : ServiceBusSender
    {
        public TaskCompletionSource Failed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource IsUp { get; } = new();
        public ConcurrentQueue<string> Sent { get; } = [];

        public override Task SendMessageAsync(ServiceBusMessage message, CancellationToken cancellationToken = default)
        {
            if (!IsUp.Task.IsCompleted)
            {
                Failed.TrySetResult();
                throw new ServiceBusException("down", ServiceBusFailureReason.ServiceCommunicationProblem);
            }

            Sent.Enqueue(message.MessageId);
            return Task.CompletedTask;
        }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
