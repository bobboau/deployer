using System.Text.Json.Nodes;
using Deployer.Abstractions;
using Deployer.Data;
using Deployer.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Deployer.Core.Engine;

/// <summary>
/// Executes one run from wherever it stands until it finishes or a step asks the user for something.
/// All state lives in the OperationRun row, so a paused run costs nothing and survives a restart.
/// The executor knows nothing about what steps do; it only sequences them.
/// </summary>
public sealed class RunExecutor(
    DeployerDbContext db,
    ProviderRegistry registry,
    CredentialService credentials,
    EnvironmentLocks locks,
    FileArea files,
    RunLog runLog,
    RunCancellation cancellation,
    RunSecrets secrets,
    ILogger<RunExecutor> logger)
{
    public async Task ExecuteAsync(Guid runId, CancellationToken shutdown)
    {
        // Claim the run. Only a queued run may start, and only one worker can win the update.
        var claimed = await db.Runs.Where(r => r.Id == runId && r.Status == RunStatus.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, RunStatus.Running), shutdown);
        if (claimed == 0) return;

        var run = await db.Runs.FirstAsync(r => r.Id == runId, shutdown);
        using var cts = cancellation.Register(runId, shutdown);
        var ct = cts.Token;
        var index = run.CurrentStepIndex;

        try
        {
            var project = await db.Projects.AsNoTracking().Include(p => p.Environments).ThenInclude(e => e.HostingConnection)
                .FirstAsync(p => p.Id == run.ProjectId, ct);
            var steps = CoreJson.Read<List<StepDto>>(run.StepsJson);
            var variables = JsonNode.Parse(run.VariablesJson)!.AsObject();
            var summaries = CoreJson.Read<List<string?>>(run.SummariesJson);
            while (summaries.Count < steps.Count) summaries.Add(null);

            for (; index < steps.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var definition = steps[index];
                var step = registry.FindStep(definition.TypeKey)
                           ?? throw new StepFailedException($"Step type '{definition.TypeKey}' is not installed.");

                var stepIndex = index;
                void Log(string message) => runLog.Write(runId, stepIndex, secrets.Redact(runId, message));
                var source = new SourceAccess(project, registry, credentials);
                var context = new StepContext
                {
                    RunId = runId,
                    Config = new StepConfig(definition.Config, variables),
                    // A secret answer never reached the database: it waits in memory, or is gone and gets asked again.
                    Input = RunService.IsSecret(run.PendingInputJson) ? secrets.TakeAnswer(runId) : run.SubmittedInput,
                    Logger = Log,
                    Source = source,
                    Deployments = new DeploymentAccess(runId, project, source, registry, credentials, locks, db, Log),
                    Files = files,
                    Secrets = new SecretAccess(runId, secrets),
                };

                var result = await step.ExecuteAsync(context, ct);
                run.SubmittedInput = null;

                if (result is StepResult.AwaitInput waiting)
                {
                    run.Status = RunStatus.WaitingForInput;
                    run.PendingInputJson = CoreJson.Write(waiting.Input);
                    await db.SaveChangesAsync(ct);
                    return;
                }

                var completed = (StepResult.Completed)result;
                variables[definition.Name] = completed.Output;
                summaries[index] = completed.Summary is null ? null : secrets.Redact(runId, completed.Summary);
                run.VariablesJson = variables.ToJsonString();
                run.SummariesJson = CoreJson.Write(summaries);
                run.PendingInputJson = null;
                run.CurrentStepIndex = index + 1;
                await db.SaveChangesAsync(ct);
            }

            run.Status = RunStatus.Succeeded;
        }
        catch (OperationCanceledException)
        {
            run.Status = RunStatus.Cancelled;
            runLog.Write(runId, index, shutdown.IsCancellationRequested ? "Stopped: the server is shutting down." : "Cancelled.", isError: true);
        }
        catch (Exception ex)
        {
            if (ex is not (StepFailedException or ProviderException))
                logger.LogError(ex, "Run {RunId} failed unexpectedly at step {Step}", runId, index);
            run.Status = RunStatus.Failed;
            run.Error = secrets.Redact(runId, ex.Message);
            runLog.Write(runId, index, run.Error, isError: true);
        }
        finally
        {
            cancellation.Unregister(runId);
        }

        secrets.Forget(runId); // the run is over: nothing typed for it is kept
        run.PendingInputJson = null;
        run.FinishedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(CancellationToken.None);
    }
}
