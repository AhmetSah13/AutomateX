using System.ComponentModel.DataAnnotations;
using System.Text.Json.Nodes;
using AutomateX.ExecutionService.Application;
using AutomateX.ExecutionService.Domain;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Options;
using MimeKit;

namespace AutomateX.ExecutionService.Infrastructure.Actions;

public sealed class SmtpOptions
{
    public const string Section = "Smtp";

    [Required]
    public string Host { get; init; } = "";

    [Range(1, 65_535)]
    public int Port { get; init; } = 587;

    [Required]
    public string From { get; init; } = "";

    public SecureSocketOptions Security { get; init; } = SecureSocketOptions.StartTls;
}

/// <summary>Configuration: <c>to</c>, <c>subject</c>, <c>body</c>. Never retried: a repeat could send twice.</summary>
public sealed class EmailAction(IOptions<SmtpOptions> options, ILogger<EmailAction> logger) : IWorkflowAction
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    public ActionType Type => ActionType.EmailNotification;

    public bool CanRepeat(StepExecution step) => false;

    public async Task<string> ExecuteAsync(Execution execution, StepExecution step, CancellationToken ct)
    {
        if (!MailboxAddress.TryParse(step.Configuration.GetValueOrDefault("to"), out var recipient))
        {
            throw new ActionFailedException("The step's recipient is not a valid email address.");
        }

        using var message = new MimeMessage
        {
            MessageId = $"{execution.Id:N}.{step.Order}@automatex.local",
            Subject = step.Configuration.GetValueOrDefault("subject", ""),
            Body = new TextPart("plain") { Text = step.Configuration.GetValueOrDefault("body", "") },
        };
        message.From.Add(MailboxAddress.Parse(options.Value.From));
        message.To.Add(recipient);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(Timeout);
        using var client = new SmtpClient();
        try
        {
            await client.ConnectAsync(options.Value.Host, options.Value.Port, options.Value.Security, timeout.Token);
            await client.SendAsync(message, timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw new ActionFailedException("The SMTP server could not be reached or did not accept the message.", ex);
        }

        try
        {
            await client.DisconnectAsync(quit: true, timeout.Token);
        }
        catch (Exception ex)
        {
            // The server has already accepted the message, so this must not fail the step.
            logger.LogDebug(ex, "Closing the SMTP connection failed");
        }

        return new JsonObject { ["messageId"] = message.MessageId }.ToJsonString();
    }
}
