using AutomateX.Common;
using AutomateX.ExecutionService.Domain;
using AutomateX.ExecutionService.Infrastructure;
using AutomateX.ExecutionService.Infrastructure.Actions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace AutomateX.ExecutionService.Application;

public sealed record ReportDetails(
    Guid Id, Guid ExecutionId, string FileName, string ContentType, long SizeBytes, string Sha256, DateTimeOffset CreatedAt);

public sealed record ReportFile(string FileName, string ContentType, byte[] Content);

public sealed record ListReportsQuery(Guid ExecutionId) : IRequest<IReadOnlyList<ReportDetails>>;

public sealed record DownloadReportQuery(Guid Id) : IRequest<ReportFile>;

public sealed class ListReportsHandler(ExecutionDbContext db) : IRequestHandler<ListReportsQuery, IReadOnlyList<ReportDetails>>
{
    public async Task<IReadOnlyList<ReportDetails>> Handle(ListReportsQuery query, CancellationToken ct) =>
        await db.Reports.AsNoTracking()
            .Where(r => r.ExecutionId == query.ExecutionId)
            .OrderBy(r => r.CreatedAt)
            .Select(r => new ReportDetails(r.Id, r.ExecutionId, r.FileName, r.ContentType, r.SizeBytes, r.Sha256, r.CreatedAt))
            .ToListAsync(ct);
}

public sealed class DownloadReportHandler(ExecutionDbContext db, ReportStorage storage) : IRequestHandler<DownloadReportQuery, ReportFile>
{
    public async Task<ReportFile> Handle(DownloadReportQuery query, CancellationToken ct)
    {
        var report = await db.Reports.AsNoTracking().SingleOrDefaultAsync(r => r.Id == query.Id, ct)
            ?? throw new NotFoundException(nameof(Report), query.Id);
        var content = await storage.DownloadAsync(report.BlobName, ct)
            ?? throw new NotFoundException(nameof(Report), query.Id);
        return new ReportFile(report.FileName, report.ContentType, content);
    }
}
