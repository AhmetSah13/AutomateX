using System.Text.Json;
using System.Text.Json.Serialization;
using AutomateX.ExecutionService.Application;
using AutomateX.ExecutionService.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace AutomateX.ExecutionService.Infrastructure;

public sealed class ExecutionDbContext(DbContextOptions<ExecutionDbContext> options) : DbContext(options)
{
    private const int EnumLength = 30;
    private const int NameLength = 200;
    private const int ShortTextLength = 300;
    private const int Sha256HexLength = 64;

    private static readonly JsonSerializerOptions ConditionJson = new() { Converters = { new JsonStringEnumConverter() } };

    public DbSet<Execution> Executions => Set<Execution>();
    public DbSet<Report> Reports => Set<Report>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Execution>(execution =>
        {
            execution.ToTable("Executions");
            execution.Property(e => e.Id).ValueGeneratedNever();
            execution.Property(e => e.Status).HasConversion<string>().HasMaxLength(EnumLength);
            execution.Property(e => e.WorkflowName).HasMaxLength(NameLength);
            execution.Property(e => e.TriggerType).HasMaxLength(EnumLength);
            execution.Property<byte[]>("RowVersion").IsRowVersion();
            execution.HasIndex(e => new { e.WorkflowId, e.CreatedAt });
            execution.HasIndex(e => new { e.Status, e.CreatedAt });
            execution.HasMany(e => e.Steps).WithOne().HasForeignKey(s => s.ExecutionId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<StepExecution>(step =>
        {
            step.ToTable("StepExecutions");
            step.Property(s => s.Id).ValueGeneratedNever();
            step.Property(s => s.Name).HasMaxLength(NameLength);
            step.Property(s => s.ActionType).HasConversion<string>().HasMaxLength(EnumLength);
            step.Property(s => s.Status).HasConversion<string>().HasMaxLength(EnumLength);
            step.Property(s => s.SkipReason).HasMaxLength(ShortTextLength);

            // Never mutated after construction, so reference comparison is sufficient.
            step.Property(s => s.Configuration).HasConversion(
                value => JsonSerializer.Serialize(value, JsonSerializerOptions.Default),
                json => JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonSerializerOptions.Default)!,
                new ValueComparer<IReadOnlyDictionary<string, string>>(
                    (a, b) => ReferenceEquals(a, b),
                    value => value.Count,
                    value => value));
            step.Property(s => s.Condition).HasConversion(
                value => JsonSerializer.Serialize(value, ConditionJson),
                json => JsonSerializer.Deserialize<StepCondition>(json, ConditionJson));
            step.HasIndex(s => new { s.ExecutionId, s.Order }).IsUnique();
        });

        modelBuilder.Entity<Report>(report =>
        {
            report.ToTable("Reports");
            report.Property(r => r.Id).ValueGeneratedNever();
            report.Property(r => r.FileName).HasMaxLength(ShortTextLength);
            report.Property(r => r.ContentType).HasMaxLength(NameLength);
            report.Property(r => r.BlobName).HasMaxLength(ShortTextLength);
            report.Property(r => r.Sha256).HasMaxLength(Sha256HexLength);
            report.HasOne<Execution>().WithMany().HasForeignKey(r => r.ExecutionId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}

internal sealed class ExecutionRepository(ExecutionDbContext db) : IExecutionRepository
{
    public Task<bool> ExistsAsync(Guid id, CancellationToken ct) => db.Executions.AnyAsync(e => e.Id == id, ct);

    public Task<Execution?> FindAsync(Guid id, CancellationToken ct) =>
        db.Executions.Include(e => e.Steps).SingleOrDefaultAsync(e => e.Id == id, ct);

    public void Add(Execution execution) => db.Executions.Add(execution);

    public Task SaveChangesAsync(CancellationToken ct) => db.SaveChangesAsync(ct);
}
