using System.Security.Cryptography;
using System.Text;
using Deployer.Data;
using Deployer.Shared;

namespace Deployer.Core.Engine;

/// <summary>Who is saving a project, and whether they may start runs themselves.</summary>
/// <param name="MayRun">True when the editor holds the permission to run operations.</param>
public sealed record Editor(string Name, bool MayRun)
{
    /// <summary>The server itself (its command line, its tests): trusted like someone who may run.</summary>
    public static readonly Editor System = new("system", true);
}

/// <summary>
/// Everything that decides what a scheduled start of an operation does: when it starts, its steps, where
/// the project's code comes from and the environments it has. A schedule runs only while this is what
/// someone who may run operations last saw; when someone who may not changes any of it, the schedule
/// waits until it is approved again.
/// </summary>
public sealed class ScheduleSnapshot
{
    public ScheduleDto? Schedule { get; set; }
    public List<StepDto> Steps { get; set; } = [];
    public string SourceProviderKey { get; set; } = "";
    public SortedDictionary<string, string?> SourceConfig { get; set; } = [];
    public Guid? SourceCredentialId { get; set; }
    public List<EnvironmentSnapshot> Environments { get; set; } = [];

    public sealed class EnvironmentSnapshot
    {
        public Guid Id { get; set; }
        public string Name { get; set; } = "";
        public Guid HostingConnectionId { get; set; }
        public string TargetTypeKey { get; set; } = "";
        public SortedDictionary<string, string?> Config { get; set; } = [];
    }

    public static ScheduleSnapshot Of(Project project, Operation operation)
    {
        var schedule = operation.ScheduleJson is null ? null : CoreJson.Read<ScheduleDto>(operation.ScheduleJson);
        if (schedule is not null) schedule.NextRunAt = null;
        return new ScheduleSnapshot
        {
            Schedule = schedule,
            Steps = [.. CoreJson.Read<List<StepDto>>(operation.StepsJson).Select(s => new StepDto
            {
                Name = s.Name, TypeKey = s.TypeKey, Config = Present(s.Config).ToDictionary(),
            })],
            SourceProviderKey = project.SourceProviderKey,
            SourceConfig = Present(CoreJson.ReadConfig(project.SourceConfigJson)),
            SourceCredentialId = project.SourceCredentialId,
            Environments = [.. project.Environments.OrderBy(e => e.Id).Select(e => new EnvironmentSnapshot
            {
                Id = e.Id, Name = e.Name, HostingConnectionId = e.HostingConnectionId, TargetTypeKey = e.TargetTypeKey,
                Config = Present(CoreJson.ReadConfig(e.ConfigJson)),
            })],
        };
    }

    /// <summary>Settings in a fixed order and without the empty ones, so that equal settings compare equal.</summary>
    private static SortedDictionary<string, string?> Present(IReadOnlyDictionary<string, string?> config) =>
        new(config.Where(p => !string.IsNullOrWhiteSpace(p.Value)).ToDictionary(p => p.Key, p => p.Value), StringComparer.Ordinal);

    public string ToJson() => CoreJson.Write(this);

    public static ScheduleSnapshot? FromJson(string? json) => string.IsNullOrWhiteSpace(json) ? null : CoreJson.Read<ScheduleSnapshot>(json);

    /// <summary>A short name for exactly this state. An approval names the state it was given for.</summary>
    public static string VersionOf(string json) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16];
}

/// <summary>
/// Says in plain sentences what differs between what was approved and what is there now. The approver
/// reads this, so it is made from the stored settings themselves, never from anything the editor wrote.
/// </summary>
public sealed class ScheduleChanges(ProviderRegistry registry)
{
    private const int Longest = 120;

    public List<string> Describe(ScheduleSnapshot? approved, ScheduleSnapshot current)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var environment in (approved?.Environments ?? []).Concat(current.Environments))
            names[environment.Id.ToString()] = environment.Name;
        string Shown(string? value) => value is null ? "nothing"
            : names.TryGetValue(value, out var name) ? $"'{name}'"
            : $"'{(value.Length > Longest ? value[..Longest] + "…" : value)}'";

        var lines = new List<string>();
        if (approved is null)
        {
            lines.Add("Nobody who may run operations has seen this operation yet, so all of it is new.");
            lines.Add($"Schedule: {ScheduleTimes.Describe(current.Schedule)}.");
            foreach (var (step, index) in current.Steps.Select((s, i) => (s, i)))
                lines.Add($"Step {index + 1}, '{step.Name}': {StepType(step.TypeKey)}{Settings(step, Shown)}.");
            return lines;
        }

        var before = ScheduleTimes.Describe(approved.Schedule);
        var after = ScheduleTimes.Describe(current.Schedule);
        if (approved.Schedule is not { Enabled: true }) lines.Add($"Schedule turned on: {after}.");
        else if (before != after) lines.Add($"Schedule changed from {before} to {after}.");

        var old = approved.Steps.ToDictionary(s => s.Name);
        var now = current.Steps.ToDictionary(s => s.Name);
        foreach (var step in approved.Steps.Where(s => !now.ContainsKey(s.Name)))
            lines.Add($"Step '{step.Name}' ({StepType(step.TypeKey)}) was removed.");
        foreach (var step in current.Steps)
        {
            if (!old.TryGetValue(step.Name, out var was))
            {
                lines.Add($"Step '{step.Name}' was added: {StepType(step.TypeKey)}{Settings(step, Shown)}.");
                continue;
            }
            if (was.TypeKey != step.TypeKey)
            {
                lines.Add($"Step '{step.Name}' changed from {StepType(was.TypeKey)} to {StepType(step.TypeKey)}{Settings(step, Shown)}.");
                continue;
            }
            var fields = registry.FindStep(step.TypeKey)?.Descriptor.Fields ?? [];
            lines.AddRange(Differences($"Step '{step.Name}'", was.Config, step.Config, fields, Shown));
        }
        var kept = current.Steps.Select(s => s.Name).Where(old.ContainsKey).ToList();
        if (!approved.Steps.Select(s => s.Name).Where(now.ContainsKey).SequenceEqual(kept) && kept.Count > 1)
            lines.Add($"The steps now run in this order: {string.Join(", ", current.Steps.Select(s => s.Name))}.");

        if (approved.SourceProviderKey != current.SourceProviderKey)
            lines.Add($"The source changed from {SourceName(approved.SourceProviderKey)} to {SourceName(current.SourceProviderKey)}.");
        lines.AddRange(Differences("Source", approved.SourceConfig, current.SourceConfig,
            registry.FindSource(current.SourceProviderKey)?.Descriptor.Fields ?? [], Shown));
        if (approved.SourceCredentialId != current.SourceCredentialId) lines.Add("Source: a different credential is used.");

        var oldEnvironments = approved.Environments.ToDictionary(e => e.Id);
        var nowEnvironments = current.Environments.ToDictionary(e => e.Id);
        foreach (var environment in approved.Environments.Where(e => !nowEnvironments.ContainsKey(e.Id)))
            lines.Add($"Environment '{environment.Name}' was removed.");
        foreach (var environment in current.Environments)
        {
            var target = registry.FindDeployment(environment.TargetTypeKey)?.Descriptor;
            if (!oldEnvironments.TryGetValue(environment.Id, out var was))
            {
                lines.Add($"Environment '{environment.Name}' was added ({target?.DisplayName ?? environment.TargetTypeKey}).");
                continue;
            }
            var label = $"Environment '{environment.Name}'";
            if (was.Name != environment.Name) lines.Add($"Environment '{was.Name}' was renamed to '{environment.Name}'.");
            if (was.HostingConnectionId != environment.HostingConnectionId) lines.Add($"{label} goes through a different hosting connection.");
            if (was.TargetTypeKey != environment.TargetTypeKey)
                lines.Add($"{label} is now a {target?.DisplayName ?? environment.TargetTypeKey}.");
            lines.AddRange(Differences(label, was.Config, environment.Config, target?.Fields ?? [], Shown));
        }

        if (lines.Count == 0) lines.Add("Something changed that has no description; compare the operation with what you expect before approving.");
        return lines;
    }

    private static IEnumerable<string> Differences(
        string where, IReadOnlyDictionary<string, string?> was, IReadOnlyDictionary<string, string?> now,
        IReadOnlyList<FieldDescriptor> fields, Func<string?, string> shown)
    {
        foreach (var key in was.Keys.Union(now.Keys).Order(StringComparer.Ordinal))
        {
            var before = was.GetValueOrDefault(key);
            var after = now.GetValueOrDefault(key);
            if (string.IsNullOrWhiteSpace(before)) before = null;
            if (string.IsNullOrWhiteSpace(after)) after = null;
            if (before == after) continue;
            var label = fields.FirstOrDefault(f => f.Key == key)?.Label ?? key;
            yield return before is null ? $"{where}: '{label}' was set to {shown(after)}."
                : after is null ? $"{where}: '{label}' was cleared (it was {shown(before)})."
                : $"{where}: '{label}' changed from {shown(before)} to {shown(after)}.";
        }
    }

    private string Settings(StepDto step, Func<string?, string> shown)
    {
        var fields = registry.FindStep(step.TypeKey)?.Descriptor.Fields ?? [];
        var parts = step.Config.Where(p => !string.IsNullOrWhiteSpace(p.Value)).OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => $"{fields.FirstOrDefault(f => f.Key == p.Key)?.Label ?? p.Key} {shown(p.Value)}").ToList();
        return parts.Count == 0 ? "" : $" ({string.Join("; ", parts)})";
    }

    private string StepType(string key) => registry.FindStep(key)?.Descriptor.DisplayName ?? key;

    private string SourceName(string key) => registry.FindSource(key)?.Descriptor.DisplayName ?? key;
}
