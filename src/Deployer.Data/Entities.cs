using Deployer.Shared;

namespace Deployer.Data;

// Provider-specific settings are never columns. They live in the *Json columns as string dictionaries
// whose shape is defined by the provider's FieldDescriptors, so adding a provider needs no migration.

public class Credential
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string TypeKey { get; set; } = "";
    /// <summary>Non-secret values, as a JSON string dictionary.</summary>
    public string ConfigJson { get; set; } = "{}";
    /// <summary>Secret values: a JSON string dictionary encrypted with ASP.NET Core Data Protection.</summary>
    public string? ProtectedSecrets { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

public class Project
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Notes { get; set; }
    public string SourceProviderKey { get; set; } = "";
    public string SourceConfigJson { get; set; } = "{}";
    public Guid? SourceCredentialId { get; set; }
    public Credential? SourceCredential { get; set; }
    public List<DeploymentEnvironment> Environments { get; set; } = [];
    public List<Operation> Operations { get; set; } = [];
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// Everything that decides what this project's runs do (source, environments and their hosting
    /// connections, operations) as someone who may run operations last saved or approved it, as JSON.
    /// Null when nobody who may has yet. Rejecting waiting changes puts this state back.
    /// </summary>
    public string? ApprovedJson { get; set; }
    public string? ApprovedBy { get; set; }
    public DateTime? ApprovedAt { get; set; }

    /// <summary>True while the project differs from what was approved. Nothing in it can be edited until that is approved or rejected.</summary>
    public bool ApprovalPending { get; set; }
    public string? ChangedBy { get; set; }
    public DateTime? ChangedAt { get; set; }
}

/// <summary>
/// A connection to a hosting service: which provider, its account-level settings, and the credential.
/// Belongs to no project. Environments point at it, so this is configured once however many use it.
/// </summary>
public class HostingConnection
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string ProviderKey { get; set; } = "";
    public string ConfigJson { get; set; } = "{}";
    public Guid? CredentialId { get; set; }
    public Credential? Credential { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// The mapping of a project onto a hosting connection. Holds only what is particular to this project in
/// that hosting service (the target type and its settings); never account details or credentials.
/// </summary>
public class DeploymentEnvironment
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public string Name { get; set; } = "";
    public Guid HostingConnectionId { get; set; }
    public HostingConnection? HostingConnection { get; set; }
    public string TargetTypeKey { get; set; } = "";
    public string ConfigJson { get; set; } = "{}";
    public int SortOrder { get; set; }
}

public class Operation
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string? Notes { get; set; }
    /// <summary>The ordered steps, as a JSON array of <see cref="StepDto"/>.</summary>
    public string StepsJson { get; set; } = "[]";
    public int SortOrder { get; set; }

    /// <summary>The operation's schedule (a ScheduleDto) as JSON; null when it only starts by hand.</summary>
    public string? ScheduleJson { get; set; }

    /// <summary>When the schedule starts it next (UTC); null when there is no enabled schedule, or it waits for approval.</summary>
    public DateTime? NextRunAt { get; set; }

    /// <summary>From before whole projects were approved; read once, when such a database is first opened.</summary>
    public string? ScheduleApprovedJson { get; set; }
    public string? ScheduleApprovedBy { get; set; }
    public DateTime? ScheduleApprovedAt { get; set; }

    /// <summary>
    /// True while changes that touch this operation wait for approval (or nothing in the project was ever
    /// approved): it then starts neither by hand nor by its schedule. Kept in step by ApprovalService.
    /// </summary>
    public bool SchedulePending { get; set; }
    /// <summary>Who made the change that is waiting, and when.</summary>
    public string? ScheduleRequestedBy { get; set; }
    public DateTime? ScheduleRequestedAt { get; set; }
}

public class OperationRun
{
    public Guid Id { get; set; }
    public Guid OperationId { get; set; }
    public Guid ProjectId { get; set; }
    public RunStatus Status { get; set; }
    /// <summary>The operation's steps as they were when the run started; edits do not affect a run in flight.</summary>
    public string StepsJson { get; set; } = "[]";
    /// <summary>Step outputs so far, as a JSON object keyed by step name.</summary>
    public string VariablesJson { get; set; } = "{}";
    /// <summary>Per-step summary text, as a JSON array.</summary>
    public string SummariesJson { get; set; } = "[]";
    public int CurrentStepIndex { get; set; }
    public string? PendingInputJson { get; set; }
    public string? SubmittedInput { get; set; }
    public string? Error { get; set; }
    /// <summary>Name of the access token (or "local") that started the run.</summary>
    public string? StartedBy { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}

/// <summary>An access token for the API. Only a hash of the secret is stored.</summary>
public class ApiToken
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Prefix { get; set; } = "";
    /// <summary>SHA-256 of the secret, hex.</summary>
    public string SecretHash { get; set; } = "";
    /// <summary>Space-separated scope keys.</summary>
    public string Scopes { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime? ExpiresAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    /// <summary>The user the token acts as. A token with no user is not valid.</summary>
    public Guid? UserId { get; set; }
    /// <summary>True for the token a sign-in creates; those are not listed among a user's access tokens.</summary>
    public bool IsSession { get; set; }
}

public class User
{
    public Guid Id { get; set; }
    public string UserName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    /// <summary>See PasswordHasher. Never the password.</summary>
    public string PasswordHash { get; set; } = "";
    public bool IsDisabled { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastSignInAt { get; set; }
    public List<UserRole> Roles { get; set; } = [];
}

/// <summary>A named set of permissions. Users get permissions only through roles.</summary>
public class Role
{
    /// <summary>The built-in role that grants everything.</summary>
    public static readonly Guid AdministratorId = new("00000000-0000-0000-0000-0000000000a1");

    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Space-separated scope keys.</summary>
    public string Scopes { get; set; } = "";
    public bool IsBuiltIn { get; set; }
    public List<UserRole> Users { get; set; } = [];
}

public class UserRole
{
    public Guid UserId { get; set; }
    public Guid RoleId { get; set; }
    public Role? Role { get; set; }
}

public class RunLogEntry
{
    public long Id { get; set; }
    public Guid RunId { get; set; }
    public int StepIndex { get; set; }
    public DateTime Timestamp { get; set; }
    public string Message { get; set; } = "";
    public bool IsError { get; set; }
}

public enum DeploymentStatus
{
    InProgress,
    Succeeded,
    Failed,
}

/// <summary>One attempt to deploy one item to one environment. Gating and "what is deployed where" read this.</summary>
public class DeploymentRecord
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public Guid EnvironmentId { get; set; }
    public Guid? RunId { get; set; }
    public string ItemKind { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string ItemLabel { get; set; } = "";
    /// <summary>The full item as it was when deployed, so it can be listed and redeployed later.</summary>
    public string ItemJson { get; set; } = "{}";
    public string ArtifactName { get; set; } = "";
    /// <summary>
    /// True for something that only took the item's place for a while (a maintenance page). It shows as what
    /// is there, but gating and "items deployed here" leave it out.
    /// </summary>
    public bool StandIn { get; set; }
    public DeploymentStatus Status { get; set; }
    public string? Message { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}
