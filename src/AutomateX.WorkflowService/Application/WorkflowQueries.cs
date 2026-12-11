using AutomateX.Common;
using AutomateX.WorkflowService.Domain;
using Dapper;
using MediatR;

namespace AutomateX.WorkflowService.Application;

public sealed record GetWorkflowQuery(Guid Id) : IRequest<WorkflowDetails>;

public sealed record ListWorkflowsQuery(
    string? Search = null, bool? IsEnabled = null, TriggerType? TriggerType = null, int Page = 1, int PageSize = 20)
    : IRequest<PagedResult<WorkflowSummary>>, IPagedQuery;

public sealed class GetWorkflowHandler(IWorkflowRepository repository) : IRequestHandler<GetWorkflowQuery, WorkflowDetails>
{
    public async Task<WorkflowDetails> Handle(GetWorkflowQuery query, CancellationToken ct) =>
        WorkflowDetails.From(await repository.GetAsync(query.Id, ct));
}

public sealed class ListWorkflowsHandler(SqlConnectionFactory connections)
    : IRequestHandler<ListWorkflowsQuery, PagedResult<WorkflowSummary>>
{
    private const string Filter = """
        FROM Workflows w
        WHERE (@Search IS NULL OR CHARINDEX(@Search, w.Name) > 0)
          AND (@IsEnabled IS NULL OR w.IsEnabled = @IsEnabled)
          AND (@TriggerType IS NULL OR w.TriggerType = @TriggerType)
        """;

    private const string Sql = $"""
        SELECT COUNT(*) {Filter};

        SELECT w.Id, w.Name, w.Description, w.IsEnabled, w.TriggerType, w.CreatedAt, w.UpdatedAt,
               (SELECT COUNT(*) FROM WorkflowSteps s WHERE s.WorkflowId = w.Id) AS StepCount
        {Filter}
        ORDER BY w.CreatedAt DESC, w.Id
        OFFSET @Offset ROWS FETCH NEXT @PageSize ROWS ONLY;
        """;

    public async Task<PagedResult<WorkflowSummary>> Handle(ListWorkflowsQuery query, CancellationToken ct)
    {
        await using var connection = connections.Create();
        var parameters = new
        {
            Search = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim(),
            query.IsEnabled,
            TriggerType = query.TriggerType?.ToString(),
            Offset = (query.Page - 1) * query.PageSize,
            query.PageSize,
        };

        await using var results = await connection.QueryMultipleAsync(
            new CommandDefinition(Sql, parameters, cancellationToken: ct));
        var total = await results.ReadSingleAsync<int>();
        var items = (await results.ReadAsync<WorkflowSummary>()).AsList();
        return new PagedResult<WorkflowSummary>(items, query.Page, query.PageSize, total);
    }
}
