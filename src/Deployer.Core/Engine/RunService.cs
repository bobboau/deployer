using Deployer.Data;
using Deployer.Shared;
using Microsoft.EntityFrameworkCore;

namespace Deployer.Core.Engine;

/// <summary>What the API can do with runs: start, answer, cancel, read.</summary>
public sealed class RunService(DeployerDbContext db, ProviderRegistry registry, RunQueue queue, RunCancellation cancellation, RunSecrets secrets)
{
    private const int MaxLogLines = 2000;

    public async Task<RunDto> StartAsync(Guid operationId, CancellationToken ct, string? startedBy = null)
    {
        var operation = await db.Operations.AsNoTracking().FirstOrDefaultAsync(o => o.Id == operationId, ct)
                        ?? throw new NotFoundException("Operation");
        if (operation.SchedulePending || !await db.Projects.AnyAsync(p => p.Id == operation.ProjectId && p.ApprovedJson != null, ct))
            throw new ValidationFailedException([ApprovalService.StartRefusal]);
        var run = new OperationRun
        {
            Id = Guid.NewGuid(),
            OperationId = operation.Id,
            ProjectId = operation.ProjectId,
            Status = RunStatus.Queued,
            StepsJson = operation.StepsJson,
            StartedBy = startedBy,
            StartedAt = DateTime.UtcNow,
        };
        db.Runs.Add(run);
        await db.SaveChangesAsync(ct);
        queue.Enqueue(run.Id);
        return await GetAsync(run.Id, ct);
    }

    public async Task<RunDto> SubmitInputAsync(Guid runId, string value, CancellationToken ct)
    {
        var pending = await db.Runs.AsNoTracking().Where(r => r.Id == runId && r.Status == RunStatus.WaitingForInput)
            .Select(r => r.PendingInputJson).FirstOrDefaultAsync(ct);
        var secret = IsSecret(pending);
        // A secret stays in memory: the database only learns that an answer was given.
        if (secret) secrets.Answer(runId, value);
        var stored = secret ? "" : value;
        var updated = await db.Runs.Where(r => r.Id == runId && r.Status == RunStatus.WaitingForInput)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.SubmittedInput, stored)
                .SetProperty(r => r.Status, RunStatus.Queued), ct);
        if (updated == 0)
        {
            if (secret) secrets.TakeAnswer(runId);
            throw new ValidationFailedException("This run is not waiting for input.");
        }
        queue.Enqueue(runId);
        return await GetAsync(runId, ct);
    }

    /// <summary>Whether a run's pending prompt asks for a secret.</summary>
    internal static bool IsSecret(string? pendingInputJson) =>
        pendingInputJson is not null
        && System.Text.Json.JsonSerializer.Deserialize<PendingInput>(pendingInputJson, CoreJson.Options) is { Kind: InputKind.Secret };

    public async Task<RunDto> CancelAsync(Guid runId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var updated = await db.Runs
            .Where(r => r.Id == runId && (r.Status == RunStatus.WaitingForInput || r.Status == RunStatus.Queued))
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Status, RunStatus.Cancelled)
                .SetProperty(r => r.PendingInputJson, (string?)null)
                .SetProperty(r => r.FinishedAt, now), ct);
        if (updated == 0) cancellation.Cancel(runId);
        else secrets.Forget(runId);
        return await GetAsync(runId, ct);
    }

    public async Task<List<RunSummaryDto>> ListAsync(Guid operationId, int limit, CancellationToken ct) =>
        await db.Runs.AsNoTracking()
            .Where(r => r.OperationId == operationId)
            .OrderByDescending(r => r.StartedAt)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(r => new RunSummaryDto
            {
                Id = r.Id, OperationId = r.OperationId, Status = r.Status, StartedAt = r.StartedAt, FinishedAt = r.FinishedAt, Error = r.Error, StartedBy = r.StartedBy,
            })
            .ToListAsync(ct);

    /// <summary>The project's most recent runs, across all of its operations.</summary>
    public async Task<List<RunSummaryDto>> ListForProjectAsync(Guid projectId, int limit, CancellationToken ct) =>
        await db.Runs.AsNoTracking()
            .Where(r => r.ProjectId == projectId)
            .OrderByDescending(r => r.StartedAt)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(r => new RunSummaryDto
            {
                Id = r.Id, OperationId = r.OperationId, Status = r.Status, StartedAt = r.StartedAt, FinishedAt = r.FinishedAt,
                Error = r.Error, StartedBy = r.StartedBy,
            })
            .ToListAsync(ct);

    public async Task<RunDto> GetAsync(Guid runId, CancellationToken ct)
    {
        var run = await db.Runs.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct) ?? throw new NotFoundException("Run");
        var steps = CoreJson.Read<List<StepDto>>(run.StepsJson);
        var summaries = CoreJson.Read<List<string?>>(run.SummariesJson);
        var logs = await db.RunLogs.AsNoTracking().Where(l => l.RunId == runId)
            .OrderBy(l => l.Id).Take(MaxLogLines)
            .Select(l => new RunLogDto { Timestamp = l.Timestamp, StepIndex = l.StepIndex, Message = l.Message, IsError = l.IsError })
            .ToListAsync(ct);

        return new RunDto
        {
            Id = run.Id,
            OperationId = run.OperationId,
            Status = run.Status,
            StartedAt = run.StartedAt,
            FinishedAt = run.FinishedAt,
            Error = run.Error,
            StartedBy = run.StartedBy,
            PendingInput = run.Status == RunStatus.WaitingForInput && run.PendingInputJson is { } pending
                ? System.Text.Json.JsonSerializer.Deserialize<PendingInput>(pending, CoreJson.Options)
                : null,
            Logs = logs,
            Steps = [.. steps.Select((s, i) => new RunStepDto
            {
                Name = s.Name,
                TypeName = registry.FindStep(s.TypeKey)?.Descriptor.DisplayName ?? s.TypeKey,
                Summary = summaries.ElementAtOrDefault(i),
                Status = i < run.CurrentStepIndex ? StepStatus.Succeeded
                    : i > run.CurrentStepIndex ? StepStatus.Pending
                    : run.Status switch
                    {
                        RunStatus.Queued => run.SubmittedInput is null && i == 0 ? StepStatus.Pending : StepStatus.Running,
                        RunStatus.Running => StepStatus.Running,
                        RunStatus.WaitingForInput => StepStatus.WaitingForInput,
                        RunStatus.Failed => StepStatus.Failed,
                        RunStatus.Cancelled => StepStatus.Cancelled,
                        _ => StepStatus.Succeeded,
                    },
            })],
        };
    }
}
