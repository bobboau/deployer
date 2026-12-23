using System.Collections.Concurrent;
using System.Threading.Channels;
using Deployer.Data;
using Microsoft.EntityFrameworkCore;

namespace Deployer.Core.Engine;

/// <summary>Runs waiting for the worker to pick them up. The database is the source of truth; this is only a wake-up call.</summary>
public sealed class RunQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>();

    public void Enqueue(Guid runId) => _channel.Writer.TryWrite(runId);

    public IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
}

/// <summary>Lets a request cancel a run that is executing on the worker.</summary>
public sealed class RunCancellation
{
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _running = new();

    public CancellationTokenSource Register(Guid runId, CancellationToken shutdown)
    {
        var source = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
        _running[runId] = source;
        return source;
    }

    public void Unregister(Guid runId) => _running.TryRemove(runId, out _);

    public bool Cancel(Guid runId)
    {
        if (!_running.TryGetValue(runId, out var source)) return false;
        try { source.Cancel(); } catch (ObjectDisposedException) { }
        return true;
    }
}

/// <summary>One deployment at a time per environment, however many runs are in flight.</summary>
public sealed class EnvironmentLocks
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _locks = new();

    public SemaphoreSlim For(Guid environmentId) => _locks.GetOrAdd(environmentId, _ => new SemaphoreSlim(1, 1));
}

/// <summary>Appends to a run's log. Uses its own short-lived context so it never disturbs the run's unit of work.</summary>
public sealed class RunLog(IDbContextFactory<DeployerDbContext> factory)
{
    private readonly Lock _gate = new();

    public void Write(Guid runId, int stepIndex, string message, bool isError = false)
    {
        lock (_gate)
        {
            using var db = factory.CreateDbContext();
            db.RunLogs.Add(new RunLogEntry
            {
                RunId = runId,
                StepIndex = stepIndex,
                Timestamp = DateTime.UtcNow,
                Message = message,
                IsError = isError,
            });
            db.SaveChanges();
        }
    }
}
