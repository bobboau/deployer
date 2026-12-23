using Deployer.Shared;

namespace Deployer.Client;

public static class Format
{
    public static string When(DateTime? utc) => utc is null ? "" : utc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public static string Duration(DateTime start, DateTime? end)
    {
        if (end is null) return "";
        var span = end.Value - start;
        return span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes}m {span.Seconds}s" : $"{Math.Max(span.Seconds, 0)}s";
    }

    public static string Status(RunStatus status) => status switch
    {
        RunStatus.WaitingForInput => "Waiting for you",
        _ => status.ToString(),
    };

    public static string StatusClass(string? status) => "status status-" + (status ?? "none").ToLowerInvariant();

    public static bool IsActive(RunStatus status) => status is RunStatus.Queued or RunStatus.Running;

    public static bool IsFinished(RunStatus status) => status is RunStatus.Succeeded or RunStatus.Failed or RunStatus.Cancelled;
}
