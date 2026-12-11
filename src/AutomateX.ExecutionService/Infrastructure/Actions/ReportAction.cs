using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AutomateX.ExecutionService.Application;
using AutomateX.ExecutionService.Domain;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.EntityFrameworkCore;

namespace AutomateX.ExecutionService.Infrastructure.Actions;

/// <summary>Private blob storage for report files.</summary>
public sealed class ReportStorage(BlobServiceClient blobs)
{
    private readonly BlobContainerClient _container = blobs.GetBlobContainerClient("reports");

    public async Task UploadAsync(string blobName, byte[] content, string contentType, CancellationToken ct)
    {
        await _container.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: ct);
        await _container.GetBlobClient(blobName).UploadAsync(
            new BinaryData(content), new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = contentType } }, ct);
    }

    /// <summary>Returns null when the blob does not exist.</summary>
    public async Task<byte[]?> DownloadAsync(string blobName, CancellationToken ct)
    {
        try
        {
            return (await _container.GetBlobClient(blobName).DownloadContentAsync(ct)).Value.Content.ToArray();
        }
        catch (RequestFailedException e) when (e.Status == StatusCodes.Status404NotFound)
        {
            return null;
        }
    }
}

/// <summary>Configuration: <c>reportName</c>, <c>format</c> (json, the default, or csv).</summary>
public sealed partial class ReportAction(ExecutionDbContext db, ReportStorage storage, TimeProvider clock) : IWorkflowAction
{
    private const int MaxFileNameLength = 80;
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public ActionType Type => ActionType.ReportGeneration;

    public bool CanRepeat(StepExecution step) => true;

    public async Task<string> ExecuteAsync(Execution execution, StepExecution step, CancellationToken ct)
    {
        var isCsv = step.Configuration.GetValueOrDefault("format") == "csv";
        var (extension, contentType) = isCsv ? ("csv", "text/csv") : ("json", "application/json");
        var content = Encoding.UTF8.GetBytes(isCsv ? ToCsv(execution) : ToJson(execution, clock.GetUtcNow()));
        var blobName = $"{execution.Id:N}/{step.Id:N}.{extension}";

        try
        {
            await storage.UploadAsync(blobName, content, contentType, ct);
        }
        catch (Exception ex) when (ex is RequestFailedException or AggregateException)
        {
            throw new ActionFailedException("The report could not be stored.", ex);
        }

        var report = await db.Reports.SingleOrDefaultAsync(r => r.Id == step.Id, ct);
        if (report is null)
        {
            report = new Report
            {
                Id = step.Id,
                ExecutionId = execution.Id,
                FileName = $"{SafeName(step.Configuration.GetValueOrDefault("reportName"))}.{extension}",
                ContentType = contentType,
                BlobName = blobName,
            };
            db.Reports.Add(report);
        }

        report.SizeBytes = content.Length;
        report.Sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        report.CreatedAt = clock.GetUtcNow();

        // The processor saves the metadata together with the step's completion.
        return new JsonObject { ["reportId"] = report.Id, ["sizeBytes"] = report.SizeBytes, ["sha256"] = report.Sha256 }.ToJsonString();
    }

    private static string ToJson(Execution execution, DateTimeOffset now) => new JsonObject
    {
        ["executionId"] = execution.Id,
        ["workflowId"] = execution.WorkflowId,
        ["workflowName"] = execution.WorkflowName,
        ["triggerType"] = execution.TriggerType,
        ["triggerPayload"] = Parse(execution.TriggerPayload),
        ["generatedAt"] = now,
        ["steps"] = new JsonArray([.. execution.Steps.OrderBy(s => s.Order).Select(s => new JsonObject
        {
            ["order"] = s.Order,
            ["name"] = s.Name,
            ["actionType"] = s.ActionType.ToString(),
            ["status"] = s.Status.ToString(),
            ["output"] = Parse(s.Output),
        })]),
    }.ToJsonString(Indented);

    private static string ToCsv(Execution execution)
    {
        var csv = new StringBuilder("order,name,actionType,status,startedAt,completedAt\r\n");
        foreach (var s in execution.Steps.OrderBy(s => s.Order))
        {
            csv.Append(CultureInfo.InvariantCulture,
                $"{s.Order},{Escape(s.Name)},{s.ActionType},{s.Status},{Utc(s.StartedAt)},{Utc(s.CompletedAt)}\r\n");
        }

        return csv.ToString();
    }

    private static string? Utc(DateTimeOffset? value) => value?.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

    /// <summary>Quotes the value, and defuses a leading character that a spreadsheet would run as a formula.</summary>
    private static string Escape(string value)
    {
        var safe = value.Length > 0 && "=+-@\t\r".Contains(value[0]) ? "'" + value : value;
        return $"\"{safe.Replace("\"", "\"\"")}\"";
    }

    private static JsonNode? Parse(string? json) => json is null ? null : JsonNode.Parse(json);

    private static string SafeName(string? name)
    {
        var safe = UnsafeFileNameCharacters().Replace(name ?? "", "-").Trim('-');
        return safe.Length == 0 ? "report" : safe[..Math.Min(safe.Length, MaxFileNameLength)];
    }

    [GeneratedRegex("[^A-Za-z0-9_-]+")]
    private static partial Regex UnsafeFileNameCharacters();
}
