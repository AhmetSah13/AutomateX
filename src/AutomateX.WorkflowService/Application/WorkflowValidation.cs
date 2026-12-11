using System.Text.Json;
using AutomateX.Common;
using AutomateX.WorkflowService.Domain;
using FluentValidation;
using Quartz;

namespace AutomateX.WorkflowService.Application;

public static class WorkflowLimits
{
    public const int Name = 200;
    public const int Description = 2000;
    public const int Steps = 20;
    public const int WebhookPath = 100;
    public const int CronExpression = 120;
    public const int TimeZone = 100;
    public const int ConditionField = 100;
    public const int ConditionValue = 500;
    public const int IdempotencyKey = 200;
}

public sealed class CreateWorkflowValidator : AbstractValidator<CreateWorkflowCommand>
{
    public CreateWorkflowValidator() => Include(new WorkflowDefinitionValidator());
}

public sealed class UpdateWorkflowValidator : AbstractValidator<UpdateWorkflowCommand>
{
    public UpdateWorkflowValidator() => Include(new WorkflowDefinitionValidator());
}

public sealed class ListWorkflowsValidator : AbstractValidator<ListWorkflowsQuery>
{
    public ListWorkflowsValidator()
    {
        Include(new PagedQueryValidator());
        RuleFor(x => x.Search).MaximumLength(WorkflowLimits.Name);
    }
}

public sealed class WorkflowDefinitionValidator : AbstractValidator<WorkflowDefinition>
{
    public WorkflowDefinitionValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(WorkflowLimits.Name);
        RuleFor(x => x.Description).MaximumLength(WorkflowLimits.Description);
        RuleFor(x => x.Trigger).NotNull().SetValidator(new TriggerValidator());
        RuleFor(x => x.Steps).NotNull()
            .Must(s => s is null || s.Count <= WorkflowLimits.Steps)
            .WithMessage($"A workflow can have at most {WorkflowLimits.Steps} steps.");
        RuleForEach(x => x.Steps).NotNull().SetValidator(new StepValidator());
    }
}

public sealed class TriggerValidator : AbstractValidator<TriggerModel>
{
    public TriggerValidator()
    {
        RuleFor(x => x.Type).IsInEnum();

        When(x => x.Type == TriggerType.Webhook, () =>
            RuleFor(x => x.WebhookPath).NotEmpty().MaximumLength(WorkflowLimits.WebhookPath)
                .Matches("^[a-z0-9]+(-[a-z0-9]+)*$")
                .WithMessage("Webhook path must be a lowercase slug such as 'order-created'."))
            .Otherwise(() => RuleFor(x => x.WebhookPath).Null());

        When(x => x.Type == TriggerType.Scheduled, () =>
        {
            // The field count is checked separately because Quartz also accepts shorter forms.
            RuleFor(x => x.CronExpression).NotEmpty().MaximumLength(WorkflowLimits.CronExpression)
                .Matches(@"^[0-9A-Za-z*/,\-?#]+( [0-9A-Za-z*/,\-?#]+){5,6}$")
                .WithMessage("Cron expression must be in Quartz format with 6 or 7 fields.");
            RuleFor(x => x.CronExpression)
                .Must(cron => CronExpression.TryParse(cron!, out _))
                .When(x => !string.IsNullOrEmpty(x.CronExpression))
                .WithMessage("Cron expression is not valid.");
            RuleFor(x => x.TimeZone).NotEmpty().MaximumLength(WorkflowLimits.TimeZone)
                .Must(id => id is null || TimeZoneInfo.TryFindSystemTimeZoneById(id, out _))
                .WithMessage("Time zone must be a valid identifier such as 'Europe/Istanbul'.");
        }).Otherwise(() =>
        {
            RuleFor(x => x.CronExpression).Null();
            RuleFor(x => x.TimeZone).Null();
        });
    }
}

public sealed class StepValidator : AbstractValidator<StepModel>
{
    private static readonly string[] HttpMethods = ["GET", "POST"];

    public StepValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(WorkflowLimits.Name);
        RuleFor(x => x.ActionType).IsInEnum();
        RuleFor(x => x.Configuration).NotNull().Custom((config, context) =>
        {
            foreach (var error in ValidateConfiguration(context.InstanceToValidate.ActionType, config ?? []))
            {
                context.AddFailure(error);
            }
        });

        When(x => x.Condition is not null, () =>
        {
            RuleFor(x => x.Condition!.Field).NotEmpty().MaximumLength(WorkflowLimits.ConditionField);
            RuleFor(x => x.Condition!.Operator).IsInEnum();
            RuleFor(x => x.Condition!.Value).NotNull().When(x => x.Condition!.Operator != ConditionOperator.Exists);
            RuleFor(x => x.Condition!.Value).MaximumLength(WorkflowLimits.ConditionValue);
        });
    }

    private static IEnumerable<string> ValidateConfiguration(ActionType type, Dictionary<string, string> config)
    {
        switch (type)
        {
            case ActionType.HttpRequest:
                if (!Uri.TryCreate(config.GetValueOrDefault("url"), UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                {
                    yield return "An HTTP request step requires 'url' to be an absolute http or https address.";
                }

                if (!HttpMethods.Contains(config.GetValueOrDefault("method")))
                {
                    yield return $"An HTTP request step requires 'method' to be one of: {string.Join(", ", HttpMethods)}.";
                }

                if (config.TryGetValue("body", out var body) && !IsJson(body))
                {
                    yield return "An HTTP request step requires 'body' to be JSON.";
                }

                break;

            case ActionType.EmailNotification:
                if (!System.Net.Mail.MailAddress.TryCreate(config.GetValueOrDefault("to"), out _))
                {
                    yield return "An email step requires 'to' to be a valid email address.";
                }

                if (string.IsNullOrWhiteSpace(config.GetValueOrDefault("subject")))
                {
                    yield return "An email step requires 'subject'.";
                }

                break;

            case ActionType.ReportGeneration:
                if (string.IsNullOrWhiteSpace(config.GetValueOrDefault("reportName")))
                {
                    yield return "A report step requires 'reportName'.";
                }

                if (config.GetValueOrDefault("format", "json") is not ("json" or "csv"))
                {
                    yield return "A report step requires 'format' to be json or csv.";
                }

                break;
        }
    }

    private static bool IsJson(string text)
    {
        try
        {
            using var _ = JsonDocument.Parse(text);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
