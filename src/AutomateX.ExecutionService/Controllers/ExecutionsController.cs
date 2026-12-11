using AutomateX.Common;
using AutomateX.ExecutionService.Application;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AutomateX.ExecutionService.Controllers;

[ApiController]
[Authorize(Roles = $"{Roles.Admin},{Roles.Operator}")]
[Route("api/executions")]
public sealed class ExecutionsController(ISender sender) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<PagedResult<ExecutionSummary>>> List([FromQuery] ListExecutionsQuery query, CancellationToken ct) =>
        await sender.Send(query, ct);

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<ExecutionDetails>> Get(Guid id, CancellationToken ct) =>
        await sender.Send(new GetExecutionQuery(id), ct);

    [HttpGet("statistics")]
    public async Task<ActionResult<ExecutionStatistics>> Statistics([FromQuery] GetExecutionStatisticsQuery query, CancellationToken ct) =>
        await sender.Send(query, ct);

    [HttpGet("{id:guid}/reports")]
    public async Task<ActionResult<IReadOnlyList<ReportDetails>>> Reports(Guid id, CancellationToken ct) =>
        Ok(await sender.Send(new ListReportsQuery(id), ct));

    [HttpGet("/api/reports/{id:guid}")]
    public async Task<FileContentResult> DownloadReport(Guid id, CancellationToken ct)
    {
        var file = await sender.Send(new DownloadReportQuery(id), ct);
        return File(file.Content, file.ContentType, file.FileName);
    }
}
