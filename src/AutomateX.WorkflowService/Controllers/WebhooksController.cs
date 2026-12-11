using System.Text.Json;
using System.Text.Json.Nodes;
using AutomateX.WorkflowService.Application;
using AutomateX.WorkflowService.Domain;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AutomateX.WorkflowService.Controllers;

/// <summary>Public trigger endpoint, authenticated by a workflow-specific secret instead of a user token.</summary>
[ApiController, AllowAnonymous]
[Route("api/webhooks")]
public sealed class WebhooksController(ISender sender) : ControllerBase
{
    public const int MaxPayloadBytes = 64 * 1024;
    private const int MaxJsonDepth = 16;

    [HttpPost("{path}")]
    [RequestSizeLimit(MaxPayloadBytes)]
    [ProducesResponseType<AcceptedExecution>(StatusCodes.Status202Accepted)]
    public async Task<ActionResult<AcceptedExecution>> Trigger(
        string path,
        [FromHeader(Name = "X-Webhook-Secret")] string? secret,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken ct)
    {
        // Unknown paths and wrong secrets look the same, so paths cannot be discovered.
        if (string.IsNullOrEmpty(secret)
            || await sender.Send(new AuthenticateWebhookQuery(path, secret), ct) is not { } workflowId)
        {
            return Unauthorized();
        }

        // The body is read only now, so unauthenticated callers cannot make the service parse it.
        JsonObject? payload;
        try
        {
            payload = await JsonNode.ParseAsync(
                Request.Body,
                documentOptions: new JsonDocumentOptions { MaxDepth = MaxJsonDepth, AllowDuplicateProperties = false },
                cancellationToken: ct) as JsonObject;
        }
        catch (JsonException)
        {
            payload = null;
        }
        catch (BadHttpRequestException e)
        {
            return Problem(statusCode: e.StatusCode);
        }

        if (payload is null)
        {
            return Problem(statusCode: StatusCodes.Status400BadRequest, detail: "The payload must be a JSON object.");
        }

        return Accepted(await sender.Send(
            new RequestExecutionCommand(
                workflowId,
                RequestedBy: "webhook",
                TriggerType.Webhook,
                payload.ToJsonString(),
                string.IsNullOrWhiteSpace(idempotencyKey) ? null : $"webhook:{idempotencyKey}"),
            ct));
    }
}
