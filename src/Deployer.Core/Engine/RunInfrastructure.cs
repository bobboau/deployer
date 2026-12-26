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

/// <summary>
/// Secrets typed into prompts, by run. Memory only, on purpose: a secret typed for one run (a signing
/// password, say) must not outlive it, so nothing here is ever written anywhere, and a restart loses it.
/// </summary>
public sealed class RunSecrets
{
    private static readonly TimeSpan Longest = TimeSpan.FromHours(6);
    private readonly ConcurrentDictionary<Guid, Held> _runs = new();

    private sealed class Held
    {
        public DateTime Since = DateTime.UtcNow;
        public string? Answer;
        public readonly ConcurrentDictionary<string, string> Kept = new();
    }

    /// <summary>The answer to a secret prompt, on its way from the request to the step that asked.</summary>
    public void Answer(Guid runId, string value)
    {
        foreach (var old in _runs.Where(r => DateTime.UtcNow - r.Value.Since > Longest).Select(r => r.Key).ToList()) Forget(old);
        _runs.GetOrAdd(runId, _ => new Held()).Answer = value;
    }

    public string? TakeAnswer(Guid runId)
    {
        if (!_runs.TryGetValue(runId, out var held)) return null;
        var answer = held.Answer;
        held.Answer = null;
        return answer;
    }

    public string Keep(Guid runId, string value)
    {
        var id = Guid.NewGuid().ToString("N");
        _runs.GetOrAdd(runId, _ => new Held()).Kept[id] = value;
        return id;
    }

    public string? Find(Guid runId, string id) => _runs.TryGetValue(runId, out var held) && held.Kept.TryGetValue(id, out var value) ? value : null;

    public void Forget(Guid runId) => _runs.TryRemove(runId, out _);

    /// <summary>Takes every secret of the run out of a text that is about to be stored or shown.</summary>
    public string Redact(Guid runId, string text)
    {
        if (!_runs.TryGetValue(runId, out var held)) return text;
        foreach (var value in held.Kept.Values.Append(held.Answer).OfType<string>().Where(v => v.Length > 0))
            text = text.Replace(value, "•••");
        return text;
    }
}
