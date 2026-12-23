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
    public string SourceProviderKey { get; set; } = "";
    public string SourceConfigJson { get; set; } = "{}";
    public Guid? SourceCredentialId { get; set; }
    public Credential? SourceCredential { get; set; }
    public List<DeploymentEnvironment> Environments { get; set; } = [];
    public List<Operation> Operations { get; set; } = [];
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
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
    /// <summary>The ordered steps, as a JSON array of <see cref="StepDto"/>.</summary>
    public string StepsJson { get; set; } = "[]";
    public int SortOrder { get; set; }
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
    public DeploymentStatus Status { get; set; }
    public string? Message { get; set; }
    public DateTime StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}
