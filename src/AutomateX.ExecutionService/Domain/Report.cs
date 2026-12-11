namespace AutomateX.ExecutionService.Domain;

/// <summary>Metadata of a generated file. The bytes are in blob storage under <see cref="BlobName"/>.</summary>
public sealed class Report
{
    /// <summary>Equal to the id of the step that produced it, so re-running a step replaces its report.</summary>
    public Guid Id { get; init; }
    public Guid ExecutionId { get; init; }
    public string FileName { get; init; } = "";
    public string ContentType { get; init; } = "";

    /// <summary>Built only from generated ids; never from user input.</summary>
    public string BlobName { get; init; } = "";
    public long SizeBytes { get; set; }
    public string Sha256 { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}
