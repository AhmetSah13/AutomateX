using System.Text.Json.Nodes;
using AutomateX.Common;
using AutomateX.WorkflowService.Application;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace AutomateX.WorkflowService.Controllers;

[ApiController]
[Authorize(Roles = $"{Roles.Admin},{Roles.Operator}")]
[Route("api/workflows")]
public sealed class WorkflowsController(ISender sender) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<PagedResult<WorkflowSummary>>> List([FromQuery] ListWorkflowsQuery query, CancellationToken ct) =>
        await sender.Send(query, ct);

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<WorkflowDetails>> Get(Guid id, CancellationToken ct) =>
        await sender.Send(new GetWorkflowQuery(id), ct);

    [HttpPost]
    [Authorize(Roles = Roles.Admin)]
    [ProducesResponseType<WorkflowDetails>(StatusCodes.Status201Created)]
    public async Task<ActionResult<WorkflowDetails>> Create(WorkflowDefinition body, CancellationToken ct)
    {
        var workflow = await sender.Send(new CreateWorkflowCommand(body.Name, body.Description, body.Trigger, body.Steps), ct);
        return CreatedAtAction(nameof(Get), new { id = workflow.Id }, workflow);
    }

    [HttpPut("{id:guid}")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<ActionResult<WorkflowDetails>> Update(Guid id, WorkflowDefinition body, CancellationToken ct) =>
        await sender.Send(new UpdateWorkflowCommand(id, body.Name, body.Description, body.Trigger, body.Steps), ct);

    [HttpPost("{id:guid}/enable")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<ActionResult<WorkflowDetails>> Enable(Guid id, CancellationToken ct) =>
        await sender.Send(new SetWorkflowEnabledCommand(id, true), ct);

    [HttpPost("{id:guid}/disable")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<ActionResult<WorkflowDetails>> Disable(Guid id, CancellationToken ct) =>
        await sender.Send(new SetWorkflowEnabledCommand(id, false), ct);

    [HttpDelete("{id:guid}")]
    [Authorize(Roles = Roles.Admin)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await sender.Send(new DeleteWorkflowCommand(id), ct);
        return NoContent();
    }

    /// <summary>Accepts a manual execution. An optional JSON object is available to step conditions.</summary>
    [HttpPost("{id:guid}/execution-requests")]
    [RequestSizeLimit(WebhooksController.MaxPayloadBytes)]
    [ProducesResponseType<AcceptedExecution>(StatusCodes.Status202Accepted)]
    public async Task<ActionResult<AcceptedExecution>> RequestExecution(
        Guid id, [FromBody(EmptyBodyBehavior = EmptyBodyBehavior.Allow)] JsonObject? payload, CancellationToken ct) =>
        Accepted(await sender.Send(
            new RequestExecutionCommand(id, User.Identity!.Name!, Payload: payload?.ToJsonString() ?? "{}"), ct));

    /// <summary>Creates or replaces the webhook secret. The secret is shown only once.</summary>
    [HttpPost("{id:guid}/webhook-secret")]
    [Authorize(Roles = Roles.Admin)]
    public async Task<ActionResult<WebhookSecret>> RotateWebhookSecret(Guid id, CancellationToken ct) =>
        await sender.Send(new RotateWebhookSecretCommand(id), ct);
}
