using System.Text.Json.Nodes;
using AutomateX.Common;
using AutomateX.ExecutionService.Domain;
using AutomateX.ExecutionService.Infrastructure;
using Dapper;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace AutomateX.ExecutionService.Application;

public sealed record StepExecutionDetails(
    Guid Id, int Order, string Name, ActionType ActionType, ExecutionStatus Status,
    DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, string? Error, string? SkipReason, JsonNode? Output);

public sealed record ExecutionDetails(
    Guid Id, Guid WorkflowId, string? WorkflowName, string? TriggerType, ExecutionStatus Status, DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt, DateTimeOffset? CompletedAt, string? Error, IReadOnlyList<StepExecutionDetails> Steps);

public sealed record ExecutionSummary
{
    public Guid Id { get; init; }
    public Guid WorkflowId { get; init; }
    public ExecutionStatus Status { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? CompletedAt { get; init; }
    public string? Error { get; init; }
    public int StepCount { get; init; }
}

public sealed record ExecutionStatistics
{
    public int Total { get; init; }
    public int Pending { get; init; }
    public int Running { get; init; }
    public int Succeeded { get; init; }
    public int Failed { get; init; }

    /// <summary>Average run time of completed executions; null when none have completed.</summary>
    public double? AverageDurationMs { get; init; }
}

public sealed record GetExecutionQuery(Guid Id) : IRequest<ExecutionDetails>;

public sealed record ListExecutionsQuery(
    Guid? WorkflowId = null, ExecutionStatus? Status = null, int Page = 1, int PageSize = 20)
    : IRequest<PagedResult<ExecutionSummary>>, IPagedQuery;

public sealed record GetExecutionStatisticsQuery(Guid? WorkflowId = null) : IRequest<ExecutionStatistics>;

public sealed class ListExecutionsValidator : AbstractValidator<ListExecutionsQuery>
{
    public ListExecutionsValidator() => Include(new PagedQueryValidator());
}

public sealed class GetExecutionHandler(ExecutionDbContext db) : IRequestHandler<GetExecutionQuery, ExecutionDetails>
{
    public async Task<ExecutionDetails> Handle(GetExecutionQuery query, CancellationToken ct)
    {
        var e = await db.Executions.AsNoTracking().Include(x => x.Steps).SingleOrDefaultAsync(x => x.Id == query.Id, ct)
            ?? throw new NotFoundException(nameof(Execution), query.Id);

        return new ExecutionDetails(
            e.Id, e.WorkflowId, e.WorkflowName, e.TriggerType, e.Status, e.CreatedAt, e.StartedAt, e.CompletedAt, e.Error,
            e.Steps.OrderBy(s => s.Order)
                .Select(s => new StepExecutionDetails(
                    s.Id, s.Order, s.Name, s.ActionType, s.Status, s.StartedAt, s.CompletedAt, s.Error, s.SkipReason,
                    s.Output is null ? null : JsonNode.Parse(s.Output)))
                .ToList());
    }
}

public sealed class ListExecutionsHandler(SqlConnectionFactory connections)
    : IRequestHandler<ListExecutionsQuery, PagedResult<ExecutionSummary>>
{
    private const string Filter = """
        FROM Executions e
        WHERE (@WorkflowId IS NULL OR e.WorkflowId = @WorkflowId)
          AND (@Status IS NULL OR e.Status = @Status)
        """;

    private const string Sql = $"""
        SELECT COUNT(*) {Filter};

        SELECT e.Id, e.WorkflowId, e.Status, e.CreatedAt, e.StartedAt, e.CompletedAt, e.Error,
               (SELECT COUNT(*) FROM StepExecutions s WHERE s.ExecutionId = e.Id) AS StepCount
        {Filter}
        ORDER BY e.CreatedAt DESC, e.Id
        OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
        """;

    public async Task<PagedResult<ExecutionSummary>> Handle(ListExecutionsQuery query, CancellationToken ct)
    {
        await using var connection = connections.Create();
        var parameters = new
        {
            query.WorkflowId,
            Status = query.Status?.ToString(),
            Offset = (query.Page - 1) * query.PageSize,
            query.PageSize,
        };

        await using var results = await connection.QueryMultipleAsync(
            new CommandDefinition(Sql, parameters, cancellationToken: ct));
        var total = await results.ReadSingleAsync<int>();
        var items = (await results.ReadAsync<ExecutionSummary>()).AsList();
        return new PagedResult<ExecutionSummary>(items, query.Page, query.PageSize, total);
    }
}

public sealed class GetExecutionStatisticsHandler(SqlConnectionFactory connections)
    : IRequestHandler<GetExecutionStatisticsQuery, ExecutionStatistics>
{
    private const string Sql = """
        SELECT COUNT(*) AS Total,
               COUNT(CASE WHEN Status = 'Pending' THEN 1 END) AS Pending,
               COUNT(CASE WHEN Status = 'Running' THEN 1 END) AS Running,
               COUNT(CASE WHEN Status = 'Succeeded' THEN 1 END) AS Succeeded,
               COUNT(CASE WHEN Status = 'Failed' THEN 1 END) AS Failed,
               AVG(CAST(DATEDIFF_BIG(millisecond, StartedAt, CompletedAt) AS float)) AS AverageDurationMs
        FROM Executions
        WHERE @WorkflowId IS NULL OR WorkflowId = @WorkflowId;
        """;

    public async Task<ExecutionStatistics> Handle(GetExecutionStatisticsQuery query, CancellationToken ct)
    {
        await using var connection = connections.Create();
        return await connection.QuerySingleAsync<ExecutionStatistics>(
            new CommandDefinition(Sql, new { query.WorkflowId }, cancellationToken: ct));
    }
}
