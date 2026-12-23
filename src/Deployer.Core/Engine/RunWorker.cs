using Deployer.Data;
using Deployer.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Deployer.Core.Engine;

/// <summary>Picks runs off the queue and executes each on its own task and service scope.</summary>
public sealed class RunWorker(RunQueue queue, IServiceScopeFactory scopes, ILogger<RunWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RecoverAsync(stoppingToken);
        await foreach (var runId in queue.ReadAllAsync(stoppingToken))
        {
            _ = Task.Run(() => RunAsync(runId, stoppingToken), CancellationToken.None);
        }
    }

    private async Task RunAsync(Guid runId, CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<RunExecutor>().ExecuteAsync(runId, stoppingToken);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Run {RunId} could not be executed", runId);
        }
    }

    /// <summary>
    /// Runs that were executing when the process last stopped cannot be resumed mid-step, so they are
    /// failed. Runs waiting for input are untouched: they resume when the user answers.
    /// </summary>
    private async Task RecoverAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DeployerDbContext>();
            var now = DateTime.UtcNow;
            await db.Runs.Where(r => r.Status == RunStatus.Running || r.Status == RunStatus.Queued)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(r => r.Status, RunStatus.Failed)
                    .SetProperty(r => r.Error, "Interrupted by a server restart.")
                    .SetProperty(r => r.FinishedAt, now), ct);
            await db.Deployments.Where(d => d.Status == DeploymentStatus.InProgress)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(d => d.Status, DeploymentStatus.Failed)
                    .SetProperty(d => d.Message, "Interrupted by a server restart.")
                    .SetProperty(d => d.FinishedAt, now), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not recover interrupted runs");
        }
    }
}
