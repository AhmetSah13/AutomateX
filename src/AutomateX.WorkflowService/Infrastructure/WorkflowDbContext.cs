using System.Text.Json;
using System.Text.Json.Serialization;
using AutomateX.WorkflowService.Application;
using AutomateX.WorkflowService.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace AutomateX.WorkflowService.Infrastructure;

public sealed class WorkflowDbContext(DbContextOptions<WorkflowDbContext> options) : DbContext(options)
{
    private const int EnumLength = 30;

    private static readonly JsonSerializerOptions SnapshotJson = new() { Converters = { new JsonStringEnumConverter() } };

    public DbSet<Workflow> Workflows => Set<Workflow>();
    public DbSet<ExecutionRequest> ExecutionRequests => Set<ExecutionRequest>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Workflow>(workflow =>
        {
            workflow.ToTable("Workflows");
            workflow.Property(w => w.Id).ValueGeneratedNever();
            workflow.Property(w => w.Name).HasMaxLength(WorkflowLimits.Name);
            workflow.Property(w => w.Description).HasMaxLength(WorkflowLimits.Description);
            workflow.Property(w => w.WebhookSecretHash).HasMaxLength(32);
            workflow.Property<byte[]>("RowVersion").IsRowVersion();
            workflow.HasIndex(w => w.CreatedAt);

            workflow.OwnsOne(w => w.Trigger, trigger =>
            {
                trigger.Property(t => t.Type).HasColumnName("TriggerType").HasConversion<string>().HasMaxLength(EnumLength);
                trigger.Property(t => t.WebhookPath).HasColumnName("WebhookPath").HasMaxLength(WorkflowLimits.WebhookPath);
                trigger.Property(t => t.CronExpression).HasColumnName("CronExpression").HasMaxLength(WorkflowLimits.CronExpression);
                trigger.Property(t => t.TimeZone).HasColumnName("TimeZone").HasMaxLength(WorkflowLimits.TimeZone);
                trigger.HasIndex(t => t.WebhookPath).IsUnique();
            });
            workflow.Navigation(w => w.Trigger).IsRequired();

            workflow.HasMany(w => w.Steps).WithOne().HasForeignKey(s => s.WorkflowId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkflowStep>(step =>
        {
            step.ToTable("WorkflowSteps");

            // Ids are assigned by the domain; without this EF treats new steps on a tracked workflow as existing rows.
            step.Property(s => s.Id).ValueGeneratedNever();
            step.Property(s => s.Name).HasMaxLength(WorkflowLimits.Name);
            step.Property(s => s.ActionType).HasConversion<string>().HasMaxLength(EnumLength);

            // Configuration is never mutated after construction, so reference comparison is sufficient.
            step.Property(s => s.Configuration).HasConversion(
                value => JsonSerializer.Serialize(value, JsonSerializerOptions.Default),
                json => JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonSerializerOptions.Default)!,
                new ValueComparer<IReadOnlyDictionary<string, string>>(
                    (a, b) => ReferenceEquals(a, b),
                    value => value.Count,
                    value => value));
            step.HasIndex(s => new { s.WorkflowId, s.Order }).IsUnique();

            step.OwnsOne(s => s.Condition, condition =>
            {
                condition.Property(c => c.Field).HasColumnName("ConditionField").HasMaxLength(WorkflowLimits.ConditionField);
                condition.Property(c => c.Operator).HasColumnName("ConditionOperator").HasConversion<string>().HasMaxLength(EnumLength);
                condition.Property(c => c.Value).HasColumnName("ConditionValue").HasMaxLength(WorkflowLimits.ConditionValue);
            });
        });

        modelBuilder.Entity<ExecutionRequest>(request =>
        {
            request.ToTable("ExecutionRequests");
            request.Property(r => r.Id).ValueGeneratedNever();
            request.Property(r => r.RequestedBy).HasMaxLength(WorkflowLimits.Name);
            request.Property(r => r.TriggerType).HasConversion<string>().HasMaxLength(EnumLength);
            request.Property(r => r.IdempotencyKey).HasMaxLength(WorkflowLimits.IdempotencyKey);
            request.Property(r => r.Snapshot).HasConversion(
                value => JsonSerializer.Serialize(value, SnapshotJson),
                json => JsonSerializer.Deserialize<WorkflowSnapshot>(json, SnapshotJson));

            // No foreign key: an accepted execution must survive deletion of its workflow.
            request.HasIndex(r => new { r.WorkflowId, r.IdempotencyKey }).IsUnique();
            request.HasIndex(r => r.RequestedAt).HasFilter("[ConfirmedAt] IS NULL");
        });
    }
}
