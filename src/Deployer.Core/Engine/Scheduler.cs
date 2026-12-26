using System.Globalization;
using Deployer.Data;
using Deployer.Shared;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Deployer.Core.Engine;

/// <summary>Works out when a schedule fires. Times of day are in the given zone; results are UTC.</summary>
public static class ScheduleTimes
{
    /// <summary>Who a scheduled run is started by, as shown in run history.</summary>
    public const string StartedBy = "schedule";

    public static bool TryParseTime(string? text, out TimeOnly time) =>
        TimeOnly.TryParseExact(text?.Trim(), ["HH:mm", "H:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out time);

    public static IEnumerable<string> Problems(ScheduleDto schedule)
    {
        if (schedule.Kind == ScheduleKind.Interval)
        {
            if (schedule.EveryMinutes < 1) yield return "a schedule must wait at least 1 minute between runs.";
            yield break;
        }
        if (!TryParseTime(schedule.Time, out _)) yield return $"'{schedule.Time}' is not a time of day; write it like 02:30.";
        if (schedule.Kind == ScheduleKind.Monthly && schedule.DayOfMonth is < 1 or > 31)
            yield return "the day of the month must be 1 to 31.";
    }

    /// <summary>The schedule in words, as the server understands it; times of day are in the server's zone.</summary>
    public static string Describe(ScheduleDto? schedule) => schedule switch
    {
        null => "none",
        { Enabled: false } => "turned off",
        { Kind: ScheduleKind.Interval } => $"every {schedule.EveryMinutes} minute{(schedule.EveryMinutes == 1 ? "" : "s")}",
        { Kind: ScheduleKind.Weekly } => $"every {schedule.DayOfWeek} at {schedule.Time}",
        { Kind: ScheduleKind.Monthly } => $"on day {schedule.DayOfMonth} of every month at {schedule.Time}",
        _ => $"every day at {schedule.Time}",
    };

    /// <summary>The first time the schedule fires after <paramref name="afterUtc"/>.</summary>
    public static DateTime Next(ScheduleDto schedule, DateTime afterUtc, TimeZoneInfo zone)
    {
        if (schedule.Kind == ScheduleKind.Interval) return afterUtc.AddMinutes(Math.Max(1, schedule.EveryMinutes));

        TryParseTime(schedule.Time, out var time);
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(afterUtc, zone));
        for (var i = 0; i < 800; i++, day = day.AddDays(1))
        {
            var due = schedule.Kind switch
            {
                ScheduleKind.Weekly => day.DayOfWeek == schedule.DayOfWeek,
                ScheduleKind.Monthly => day.Day == Math.Min(schedule.DayOfMonth, DateTime.DaysInMonth(day.Year, day.Month)),
                _ => true,
            };
            if (!due) continue;
            var local = day.ToDateTime(time);
            // A time skipped when clocks go forward happens an hour later that day.
            if (zone.IsInvalidTime(local)) local = local.AddHours(1);
            var utc = TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone);
            if (utc > afterUtc) return utc;
        }
        throw new InvalidOperationException("The schedule never fires.");
    }
}

/// <summary>Starts the operations whose schedule is due. Starting a run is all it does: the engine does the rest.</summary>
public sealed class Scheduler(DeployerDbContext db, RunService runs, ILogger<Scheduler> logger)
{
    /// <summary>Starts what is due at <paramref name="nowUtc"/> and returns the runs started.</summary>
    public async Task<List<Guid>> StartDueAsync(DateTime nowUtc, TimeZoneInfo zone, CancellationToken ct)
    {
        var started = new List<Guid>();
        var due = await db.Operations.Where(o => o.NextRunAt != null && o.NextRunAt <= nowUtc && !o.SchedulePending
            && db.Projects.Any(p => p.Id == o.ProjectId && p.ApprovedJson != null)).ToListAsync(ct);
        foreach (var operation in due)
        {
            var schedule = operation.ScheduleJson is null ? null : CoreJson.Read<ScheduleDto>(operation.ScheduleJson);
            if (schedule is not { Enabled: true } || ScheduleTimes.Problems(schedule).Any())
            {
                operation.NextRunAt = null;
                continue;
            }

            // One late start makes up for any number missed, and the next one is counted from now.
            operation.NextRunAt = ScheduleTimes.Next(schedule, nowUtc, zone);
            var unfinished = await db.Runs.AnyAsync(r => r.OperationId == operation.Id
                && (r.Status == RunStatus.Queued || r.Status == RunStatus.Running || r.Status == RunStatus.WaitingForInput), ct);
            if (unfinished)
            {
                logger.LogInformation("Scheduled start of '{Operation}' skipped: an earlier run has not finished", operation.Name);
                continue;
            }
            await db.SaveChangesAsync(ct);
            started.Add((await runs.StartAsync(operation.Id, ct, ScheduleTimes.StartedBy)).Id);
        }
        await db.SaveChangesAsync(ct);
        return started;
    }
}

public sealed class ScheduleWorker(IServiceScopeFactory scopes, ILogger<ScheduleWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<ApprovalService>().AdoptAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Could not put unapproved operations on hold");
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<Scheduler>().StartDueAsync(DateTime.UtcNow, TimeZoneInfo.Local, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Could not start scheduled operations");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
