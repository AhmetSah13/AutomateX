using AutomateX.Common;
using AutomateX.WorkflowService.Application;
using AutomateX.WorkflowService.Domain;
using FluentValidation;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace AutomateX.Tests;

public class WorkflowValidationTests
{
    private static readonly WorkflowDefinitionValidator Validator = new();

    [Fact]
    public void Complete_definition_is_valid()
    {
        var definition = Samples.Definition() with
        {
            Steps = [Samples.HttpStep with { Condition = new ConditionModel("status", ConditionOperator.EqualTo, "paid") }],
        };

        Assert.True(Validator.Validate(definition).IsValid);
    }

    [Theory]
    [InlineData(TriggerType.Webhook, null, null, null)]
    [InlineData(TriggerType.Webhook, "Not A Slug", null, null)]
    [InlineData(TriggerType.Scheduled, null, "* * * * *", "UTC")] // five-field cron
    [InlineData(TriggerType.Scheduled, null, "0 0 25 * * ?", "UTC")] // no such hour
    [InlineData(TriggerType.Scheduled, null, "0 0 9 * * ?", "Nowhere/Unknown")]
    [InlineData(TriggerType.Manual, "orders", null, null)]
    public void Inconsistent_trigger_configuration_is_rejected(TriggerType type, string? path, string? cron, string? zone)
    {
        var result = Validator.Validate(Samples.Definition() with { Trigger = new TriggerModel(type, path, cron, zone) });

        Assert.All(result.Errors, e => Assert.StartsWith("Trigger.", e.PropertyName));
        Assert.False(result.IsValid);
    }

    [Theory]
    [InlineData(TriggerType.Webhook, "order-created", null, null)]
    [InlineData(TriggerType.Scheduled, null, "0 0 9 ? * MON-FRI", "Europe/Istanbul")]
    public void Consistent_trigger_configuration_is_accepted(TriggerType type, string? path, string? cron, string? zone) =>
        Assert.True(Validator.Validate(Samples.Definition() with { Trigger = new TriggerModel(type, path, cron, zone) }).IsValid);

    [Theory]
    [InlineData(ActionType.HttpRequest, "url", "ftp://example.com")]
    [InlineData(ActionType.EmailNotification, "to", "not-an-address")]
    [InlineData(ActionType.ReportGeneration, "reportName", " ")]
    public void Invalid_action_configuration_is_rejected(ActionType type, string key, string value)
    {
        var step = new StepModel("step", type, new Dictionary<string, string> { [key] = value });

        Assert.Contains(
            Validator.Validate(Samples.Definition() with { Steps = [step] }).Errors,
            e => e.PropertyName == "Steps[0].Configuration");
    }
}

public class WorkflowLifecycleTests
{
    [Fact]
    public void New_workflow_is_disabled_and_steps_are_ordered()
    {
        var workflow = Samples.Workflow(stepCount: 2);

        Assert.False(workflow.IsEnabled);
        Assert.Equal([1, 2], workflow.Steps.Select(s => s.Order));
    }

    [Fact]
    public void Workflow_without_steps_cannot_be_enabled() =>
        Assert.Throws<ConflictException>(() => Samples.Workflow(stepCount: 0).Enable(Samples.Now));

    [Fact]
    public void Enabled_workflow_cannot_be_changed_or_deleted_until_disabled()
    {
        var workflow = Samples.Workflow();
        var definition = Samples.Definition();
        void Update() => workflow.Update("new", null, definition.ToTrigger(), definition.ToSteps(), Samples.Now);

        workflow.Enable(Samples.Now);
        Assert.Throws<ConflictException>(Update);
        Assert.Throws<ConflictException>(workflow.EnsureCanBeDeleted);

        workflow.Disable(Samples.Now);
        Update();
        workflow.EnsureCanBeDeleted();
        Assert.Equal("new", workflow.Name);
    }

    [Fact]
    public void Only_enabled_workflows_accept_execution_requests()
    {
        var workflow = Samples.Workflow();
        Assert.Throws<ConflictException>(() => workflow.RequestExecution("alice", Samples.Now));

        workflow.Enable(Samples.Now);
        Assert.Equal(workflow.Id, workflow.RequestExecution("alice", Samples.Now).WorkflowId);
    }

    [Fact]
    public void Accepted_execution_keeps_the_definition_it_was_accepted_with()
    {
        var workflow = Samples.Workflow();
        workflow.Enable(Samples.Now);
        var request = workflow.RequestExecution("alice", Samples.Now);

        workflow.Disable(Samples.Now);
        workflow.Update("changed", null, workflow.Trigger, [], Samples.Now);

        Assert.Equal("sample", request.Snapshot!.WorkflowName);
        Assert.Equal("call", Assert.Single(request.Snapshot.Steps).Name);
    }
}

public class WorkflowHandlerTests
{
    private readonly FakeRepository _repository = new();

    [Fact]
    public async Task Create_persists_the_workflow()
    {
        var created = await Send(Samples.CreateCommand());

        Assert.Equal(created.Id, Assert.Single(_repository.Workflows).Id);
        Assert.True(_repository.Saved);
    }

    [Fact]
    public async Task Invalid_command_is_stopped_by_the_pipeline_before_the_handler()
    {
        await Assert.ThrowsAsync<ValidationException>(() => Send(Samples.CreateCommand() with { Name = "" }));

        Assert.Empty(_repository.Workflows);
    }

    [Fact]
    public async Task Duplicate_webhook_path_is_rejected()
    {
        var command = Samples.CreateCommand() with { Trigger = new TriggerModel(TriggerType.Webhook, "orders") };
        await Send(command);

        await Assert.ThrowsAsync<ConflictException>(() => Send(command));
    }

    [Fact]
    public Task Deleting_a_missing_workflow_reports_not_found() =>
        Assert.ThrowsAsync<NotFoundException>(() =>
            Sender().Send(new DeleteWorkflowCommand(Guid.NewGuid()), TestContext.Current.CancellationToken));

    [Fact]
    public async Task Webhook_secret_authenticates_only_its_workflow()
    {
        var ct = TestContext.Current.CancellationToken;
        var workflow = await Send(Samples.CreateCommand() with { Trigger = new TriggerModel(TriggerType.Webhook, "orders") });
        var unset = await Sender().Send(new AuthenticateWebhookQuery("orders", ""), ct);
        var secret = (await Sender().Send(new RotateWebhookSecretCommand(workflow.Id), ct)).Secret;

        Assert.Null(unset);
        Assert.Equal(workflow.Id, await Sender().Send(new AuthenticateWebhookQuery("orders", secret), ct));
        Assert.Null(await Sender().Send(new AuthenticateWebhookQuery("orders", secret + "x"), ct));
        Assert.Null(await Sender().Send(new AuthenticateWebhookQuery("other", secret), ct));
    }

    [Fact]
    public async Task Idempotency_key_returns_the_same_execution_and_rejects_a_different_payload()
    {
        var ct = TestContext.Current.CancellationToken;
        var workflow = await Send(Samples.CreateCommand());
        await Sender().Send(new SetWorkflowEnabledCommand(workflow.Id, true), ct);
        var request = new RequestExecutionCommand(workflow.Id, "webhook", TriggerType.Webhook, "{}", "key");

        var first = await Sender().Send(request, ct);
        var second = await Sender().Send(request, ct);

        Assert.Equal(first, second);
        Assert.Single(_repository.Requests);
        await Assert.ThrowsAsync<ConflictException>(() => Sender().Send(request with { Payload = "{\"a\":1}" }, ct));
    }

    private Task<WorkflowDetails> Send(CreateWorkflowCommand command) =>
        Sender().Send(command, TestContext.Current.CancellationToken);

    /// <summary>Uses the real MediatR pipeline so validation behaviour is covered too.</summary>
    private ISender Sender()
    {
        var assembly = typeof(CreateWorkflowCommand).Assembly;
        return new ServiceCollection()
            .AddMediatR(cfg => cfg.RegisterServicesFromAssembly(assembly).AddOpenBehavior(typeof(ValidationBehavior<,>)))
            .AddValidatorsFromAssembly(assembly)
            .AddSingleton(TimeProvider.System)
            .AddSingleton<IWorkflowRepository>(_repository)
            .BuildServiceProvider()
            .GetRequiredService<ISender>();
    }

    private sealed class FakeRepository : IWorkflowRepository
    {
        public List<Workflow> Workflows { get; } = [];
        public List<ExecutionRequest> Requests { get; } = [];
        public bool Saved { get; private set; }

        public Task<Workflow?> FindAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(Workflows.SingleOrDefault(w => w.Id == id));

        public Task<bool> WebhookPathExistsAsync(string path, Guid? excludedWorkflowId, CancellationToken ct) =>
            Task.FromResult(Workflows.Any(w => w.Trigger.WebhookPath == path && w.Id != excludedWorkflowId));

        public void Add(Workflow workflow) => Workflows.Add(workflow);

        public Task<Workflow?> FindByWebhookPathAsync(string path, CancellationToken ct) =>
            Task.FromResult(Workflows.SingleOrDefault(w => w.Trigger.WebhookPath == path));

        public Task<ExecutionRequest?> FindExecutionRequestAsync(Guid workflowId, string idempotencyKey, CancellationToken ct) =>
            Task.FromResult(Requests.SingleOrDefault(r => r.WorkflowId == workflowId && r.IdempotencyKey == idempotencyKey));

        public void Add(ExecutionRequest request) => Requests.Add(request);

        public void Remove(Workflow workflow) => Workflows.Remove(workflow);

        public Task SaveChangesAsync(CancellationToken ct)
        {
            Saved = true;
            return Task.CompletedTask;
        }
    }
}

internal static class Samples
{
    public static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static StepModel HttpStep => new(
        "call", ActionType.HttpRequest, new Dictionary<string, string> { ["url"] = "https://example.com", ["method"] = "POST" });

    public static WorkflowDefinition Definition() => new("sample", null, new TriggerModel(TriggerType.Manual), [HttpStep]);

    public static CreateWorkflowCommand CreateCommand()
    {
        var d = Definition();
        return new CreateWorkflowCommand(d.Name, d.Description, d.Trigger, d.Steps);
    }

    public static Workflow Workflow(int stepCount = 1)
    {
        var d = Definition() with { Steps = Enumerable.Repeat(HttpStep, stepCount).ToList() };
        return WorkflowService.Domain.Workflow.Create(d.Name, d.Description, d.ToTrigger(), d.ToSteps(), Now);
    }
}
