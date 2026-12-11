using AutomateX.ExecutionService.Application;
using AutomateX.ExecutionService.Domain;
using Microsoft.EntityFrameworkCore;

namespace AutomateX.ExecutionService.Infrastructure;

/// <summary>
/// Runs accepted executions from the database. Each batch is awaited before the next query, so an
/// execution found Running was interrupted by a restart and is resumed. This relies on there being a
/// single instance of the service; scaling out would need a lease on each execution.
/// </summary>
internal sealed class ExecutionRunner(IServiceScopeFactory scopes, TimeProvider clock, ILogger<ExecutionRunner> logger)
    : BackgroundService
{
    private const int BatchSize = 20;
    private const int MaxParallelism = 4;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);

    /// <summary>Shorter than the container's stop grace period.</summary>
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // On shutdown the step in progress gets a chance to finish, because stopping an email half-way
        // would leave its outcome unknown.
        using var abort = new CancellationTokenSource();
        using var registration = stoppingToken.Register(() => abort.CancelAfter(ShutdownGrace));

        using var timer = new PeriodicTimer(PollInterval, clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await Parallel.ForEachAsync(
                    await FindRunnableAsync(stoppingToken),
                    new ParallelOptions { MaxDegreeOfParallelism = MaxParallelism, CancellationToken = stoppingToken },
                    async (id, _) => await RunAsync(id, stoppingToken, abort.Token));
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Looking for executions failed; it will be retried");
            }
        }
    }

    private async Task<List<Guid>> FindRunnableAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ExecutionDbContext>();
        return await db.Executions
            .Where(e => (e.Status == ExecutionStatus.Pending || e.Status == ExecutionStatus.Running) && e.TriggerPayload != null)
            .OrderBy(e => e.CreatedAt)
            .Select(e => e.Id)
            .Take(BatchSize)
            .ToListAsync(ct);
    }

    private async Task RunAsync(Guid id, CancellationToken stopping, CancellationToken abort)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ExecutionProcessor>().ProcessAsync(id, stopping, abort);
        }
        catch (Exception ex)
        {
            // Typically the database is unavailable. The execution stays Running and is picked up again.
            logger.LogError(ex, "Processing execution {ExecutionId} was interrupted", id);
        }
    }
}
