using System.Text.Json.Serialization;

namespace Deployer.Shared;

public sealed class ProjectSummaryDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string SourceProviderName { get; set; } = "";
    public string SourceSummary { get; set; } = "";
    public List<string> Environments { get; set; } = [];
    public int OperationCount { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>A whole project: source, environments and operations are saved together.</summary>
public sealed class ProjectDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }

    /// <summary>Free text for the people who look after this: why it exists, what to check, who to ask. Written in Markdown, any length.</summary>
    public string? Notes { get; set; }
    public string SourceProviderKey { get; set; } = "";
    public Dictionary<string, string?> SourceConfig { get; set; } = [];
    public Guid? SourceCredentialId { get; set; }
    public List<EnvironmentDto> Environments { get; set; } = [];
    public List<OperationDto> Operations { get; set; } = [];

    /// <summary>Whether changes to the project wait for approval. Set by the server; ignored when saving.</summary>
    public ProjectApprovalDto? Approval { get; set; }
}

/// <summary>
/// Maps a project onto a hosting connection: which connection, what kind of target there, and the few
/// settings that identify this project's place in it. Sign-in and account details are on the connection.
/// </summary>
public sealed class EnvironmentDto
{
    /// <summary>Chosen by the client, so steps can refer to an environment before it is saved.</summary>
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public Guid? HostingConnectionId { get; set; }
    public string TargetTypeKey { get; set; } = "";
    public Dictionary<string, string?> Config { get; set; } = [];
}

/// <summary>A connection to a hosting service, independent of any project and shared by many environments.</summary>
public sealed class HostingConnectionDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string ProviderKey { get; set; } = "";
    public Dictionary<string, string?> Config { get; set; } = [];
    public Guid? CredentialId { get; set; }
    /// <summary>Read-only: a short description of the connection, and how many environments use it.</summary>
    public string Summary { get; set; } = "";
    public int EnvironmentCount { get; set; }
}

public sealed class TestEnvironmentRequest
{
    public Guid? HostingConnectionId { get; set; }
    public string TargetTypeKey { get; set; } = "";
    public Dictionary<string, string?> Config { get; set; } = [];
}

public sealed class OperationDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }

    /// <summary>Free text for the people who look after this: why it exists, what to check, who to ask. Written in Markdown, any length.</summary>
    public string? Notes { get; set; }
    public List<StepDto> Steps { get; set; } = [];

    /// <summary>When the operation starts by itself. Null: only when someone starts it.</summary>
    public ScheduleDto? Schedule { get; set; }

    /// <summary>
    /// True while the operation cannot be started, by hand or by its schedule, because changes that touch
    /// it wait for approval (see the project's approval). Set by the server; ignored when saving.
    /// </summary>
    public bool Waiting { get; set; }
}

/// <summary>
/// Editing a project decides what its runs do. What someone who may run operations saves is approved by
/// that; what anyone else changes (source, environments, the hosting connections they use, operations'
/// names, steps and schedules) waits here. While it waits the operations it touches cannot be started and
/// nothing in the project can be edited, until someone who may run operations approves it or rejects it,
/// which puts back what was last approved.
/// </summary>
public sealed class ProjectApprovalDto
{
    public bool Pending { get; set; }

    /// <summary>What differs from what was last approved, one sentence each, worked out by the server.</summary>
    public List<string> Changes { get; set; } = [];

    /// <summary>Names the exact state that waits. Send it back when approving, so that nothing unseen is approved.</summary>
    public string? Version { get; set; }
    public string? ChangedBy { get; set; }
    public DateTime? ChangedAt { get; set; }
    public string? ApprovedBy { get; set; }
    public DateTime? ApprovedAt { get; set; }

    /// <summary>False when nothing was ever approved, so there is no state to go back to.</summary>
    public bool CanReject { get; set; }
}

public sealed class ApproveChangesRequest
{
    /// <summary><see cref="ProjectApprovalDto.Version"/> of what the approver looked at.</summary>
    public string Version { get; set; } = "";
}

[JsonConverter(typeof(JsonStringEnumConverter<ScheduleKind>))]
public enum ScheduleKind
{
    /// <summary>Every so many minutes.</summary>
    Interval,
    Daily,
    Weekly,
    Monthly,
}

/// <summary>
/// When an operation starts by itself. Times of day are in the server's time zone
/// (<see cref="CatalogDto.ServerTimeZone"/>). A scheduled start is skipped while an earlier run of the same
/// operation has not finished, and a start missed while the server was down happens once when it is back.
/// </summary>
public sealed class ScheduleDto
{
    public bool Enabled { get; set; } = true;
    public ScheduleKind Kind { get; set; } = ScheduleKind.Daily;

    /// <summary>For <see cref="ScheduleKind.Interval"/>.</summary>
    public int EveryMinutes { get; set; } = 60;

    /// <summary>Time of day as HH:mm, for every kind but Interval.</summary>
    public string Time { get; set; } = "02:00";

    /// <summary>For <see cref="ScheduleKind.Weekly"/>.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter<DayOfWeek>))]
    public DayOfWeek DayOfWeek { get; set; } = DayOfWeek.Monday;

    /// <summary>For <see cref="ScheduleKind.Monthly"/>: 1 to 31; a month that is shorter uses its last day.</summary>
    public int DayOfMonth { get; set; } = 1;

    /// <summary>Set by the server (UTC); ignored when saving.</summary>
    public DateTime? NextRunAt { get; set; }
}

public sealed class StepDto
{
    /// <summary>Unique within the operation; later steps read this step's output as <c>${name}</c>.</summary>
    public string Name { get; set; } = "";
    public string TypeKey { get; set; } = "";
    public Dictionary<string, string?> Config { get; set; } = [];
}

public sealed class CredentialDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string TypeKey { get; set; } = "";
    /// <summary>Secret fields are always blank when read. When saving, a blank secret keeps the stored value.</summary>
    public Dictionary<string, string?> Values { get; set; } = [];
    /// <summary>Keys of the secret fields that have a stored value.</summary>
    public List<string> SecretsSet { get; set; } = [];
}

public sealed class TestSourceRequest
{
    public string ProviderKey { get; set; } = "";
    public Dictionary<string, string?> Config { get; set; } = [];
    public Guid? CredentialId { get; set; }
}

/// <summary>
/// Asks for the live choices of one field. Which of the optional parts are needed depends on what the
/// field belongs to: a source (credential), a hosting connection (credential), an environment's target
/// (hosting connection), or an operation step (the project's source).
/// </summary>
public sealed class LookupRequest
{
    /// <summary>Key of the source provider, hosting provider, target type or step type that owns the field.</summary>
    public string Key { get; set; } = "";
    public string Field { get; set; } = "";
    /// <summary>The form's current values, saved or not.</summary>
    public Dictionary<string, string?> Values { get; set; } = [];
    public Guid? CredentialId { get; set; }
    public Guid? HostingConnectionId { get; set; }
    /// <summary>For step fields: the project's source as currently configured.</summary>
    public TestSourceRequest? Source { get; set; }
}

/// <summary>Choices for a field. When not Ok, Message says why and the user types the value instead.</summary>
public sealed record LookupResultDto(bool Ok, string? Message, IReadOnlyList<FieldOption> Options);

public sealed record TestResultDto(bool Ok, string Message);

public sealed record ErrorDto(IReadOnlyList<string> Errors);

[JsonConverter(typeof(JsonStringEnumConverter<RunStatus>))]
public enum RunStatus
{
    Queued,
    Running,
    WaitingForInput,
    Succeeded,
    Failed,
    Cancelled,
}

[JsonConverter(typeof(JsonStringEnumConverter<StepStatus>))]
public enum StepStatus
{
    Pending,
    Running,
    WaitingForInput,
    Succeeded,
    Failed,
    Cancelled,
}

[JsonConverter(typeof(JsonStringEnumConverter<InputKind>))]
public enum InputKind
{
    Select,
    Confirm,
    Text,
    /// <summary>Typed into a password box. The answer is kept in the server's memory for the run only and never stored.</summary>
    Secret,
}

public sealed record InputOption(string Value, string Label, string? Description = null);

/// <summary>What a paused run is asking the user for.</summary>
public sealed record PendingInput
{
    public InputKind Kind { get; init; }
    public required string Label { get; init; }
    public string? Message { get; init; }
    public IReadOnlyList<InputOption> Options { get; init; } = [];
    /// <summary>What the button that answers says, when the step names it; otherwise the UI says "Continue".</summary>
    public string? SubmitLabel { get; init; }
}

public sealed class SubmitInputRequest
{
    public string Value { get; set; } = "";
}

public sealed class RunSummaryDto
{
    public Guid Id { get; set; }
    public Guid OperationId { get; set; }
    public RunStatus Status { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string? Error { get; set; }
    public string? StartedBy { get; set; }
}

public sealed class RunDto
{
    public Guid Id { get; set; }
    public Guid OperationId { get; set; }
    public RunStatus Status { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string? Error { get; set; }
    public string? StartedBy { get; set; }
    public List<RunStepDto> Steps { get; set; } = [];
    public PendingInput? PendingInput { get; set; }
    public List<RunLogDto> Logs { get; set; } = [];
}

public sealed class RunStepDto
{
    public string Name { get; set; } = "";
    public string TypeName { get; set; } = "";
    public StepStatus Status { get; set; }
    /// <summary>Short text describing the step's output, e.g. "12 items" or the selected item's label.</summary>
    public string? Summary { get; set; }
}

public sealed class RunLogDto
{
    public DateTime Timestamp { get; set; }
    public int StepIndex { get; set; }
    public string Message { get; set; } = "";
    public bool IsError { get; set; }
}

public sealed class EnvironmentStatusDto
{
    public Guid EnvironmentId { get; set; }
    public string Name { get; set; } = "";
    public string HostingConnectionName { get; set; } = "";
    public string TargetTypeName { get; set; } = "";
    public string Target { get; set; } = "";
    public string? CurrentLabel { get; set; }
    /// <summary>True when what is there now only stands in for the real thing (a maintenance page).</summary>
    public bool CurrentIsStandIn { get; set; }
    public DateTime? DeployedAt { get; set; }
    public string? LastAttemptStatus { get; set; }
}
