using AutomateX.Common;
using AutomateX.WorkflowService.Application;
using AutomateX.WorkflowService.Domain;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Quartz;

namespace AutomateX.WorkflowService.Infrastructure;

/// <summary>Requests an execution for one scheduled occurrence. The occurrence's UTC time makes it idempotent.</summary>
[DisallowConcurrentExecution]
internal sealed class ScheduledWorkflowJob(ISender sender, ILogger<ScheduledWorkflowJob> logger) : IJob
{
    private const int MaxRefires = 3;

    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken = default)
    {
        var workflowId = Guid.Parse(context.JobDetail.Key.Name);
        var occurrence = (context.ScheduledFireTimeUtc ?? context.FireTimeUtc).UtcDateTime;
        try
        {
            await sender.Send(
                new RequestExecutionCommand(
                    workflowId,
                    RequestedBy: "schedule",
                    TriggerType.Scheduled,
                    $$"""{"scheduledAt":"{{occurrence:O}}"}""",
                    $"schedule:{occurrence:O}"),
                cancellationToken);
        }
        catch (Exception ex) when (ex is ConflictException or NotFoundException)
        {
            logger.LogInformation("Skipped a scheduled run of {WorkflowId}: {Reason}", workflowId, ex.Message);
        }
        catch (Exception ex) when (context.RefireCount < MaxRefires)
        {
            throw new JobExecutionException(ex) { RefireImmediately = true };
        }
    }
}

/// <summary>
/// Keeps Quartz's in-memory schedules equal to the enabled scheduled workflows in the database. The
/// database is the only source of truth, so one loop covers startup, enabling, disabling and updates.
/// </summary>
internal sealed class ScheduleSynchronizer(
    ISchedulerFactory schedulers, IServiceScopeFactory scopes, TimeProvider clock, ILogger<ScheduleSynchronizer> logger)
    : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);
    private readonly Dictionary<Guid, (string Cron, string Zone)> _active = [];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, clock);
        do
        {
            try
            {
                await SynchronizeAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Synchronizing schedules failed; it will be retried");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task SynchronizeAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WorkflowDbContext>();
        var rows = await db.Workflows.AsNoTracking()
            .Where(w => w.IsEnabled && w.Trigger.Type == TriggerType.Scheduled)
            .Select(w => new { w.Id, Cron = w.Trigger.CronExpression!, Zone = w.Trigger.TimeZone! })
            .ToListAsync(ct);
        var wanted = rows.ToDictionary(w => w.Id, w => (w.Cron, w.Zone));
        var scheduler = await schedulers.GetScheduler(ct);

        foreach (var id in _active.Where(a => !wanted.TryGetValue(a.Key, out var w) || w != a.Value).Select(a => a.Key).ToList())
        {
            await scheduler.DeleteJob(JobKeyFor(id), ct);
            _active.Remove(id);
            logger.LogInformation("Unscheduled workflow {WorkflowId}", id);
        }

        foreach (var (id, schedule) in wanted.Where(w => !_active.ContainsKey(w.Key)))
        {
            try
            {
                // Occurrences missed while the service was down or busy are skipped, not replayed.
                var trigger = TriggerBuilder.Create()
                    .WithIdentity(id.ToString())
                    .WithCronSchedule(schedule.Cron, cron => cron
                        .InTimeZone(TimeZoneInfo.FindSystemTimeZoneById(schedule.Zone))
                        .WithMisfireInstruction(CronTriggerMisfireInstruction.DoNothing))
                    .Build();
                var job = JobBuilder.Create<ScheduledWorkflowJob>().WithIdentity(JobKeyFor(id)).Build();
                await scheduler.ScheduleJob(job, trigger, cancellationToken: ct);
                _active[id] = schedule;
                logger.LogInformation("Scheduled workflow {WorkflowId}", id);
            }
            catch (Exception ex) when (ex is FormatException or SchedulerException or TimeZoneNotFoundException)
            {
                // One bad definition must not stop the others.
                logger.LogError(ex, "Workflow {WorkflowId} has a schedule that cannot run", id);
            }
        }
    }

    private static JobKey JobKeyFor(Guid workflowId) => new(workflowId.ToString());
}
