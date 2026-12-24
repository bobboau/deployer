using System.Text.Json.Serialization;

namespace Deployer.Shared;

// Descriptors are how the server tells the UI what exists. The client never knows a provider,
// credential type or step type by name: it renders whatever /api/catalog returns.

[JsonConverter(typeof(JsonStringEnumConverter<FieldKind>))]
public enum FieldKind
{
    Text,
    Multiline,
    Number,
    Boolean,
    Select,
    /// <summary>Write-only value. Stored encrypted, never returned by the API.</summary>
    Secret,
    /// <summary>Picks one of the project's deployment environments; the value is the environment id.</summary>
    Environment,
    /// <summary>Never shown. Holds a value the UI stores on the provider's behalf (see FieldDescriptor.StoreLabelAs).</summary>
    Hidden,
    /// <summary>Text that normally holds a <c>${step.path}</c> reference to an earlier step's output.</summary>
    Expression,
}

/// <param name="Value">What is stored.</param>
/// <param name="Label">What a person recognises it by. Always shown in preference to the value.</param>
/// <param name="Description">Secondary detail to tell similar choices apart: an id, a location, a path.</param>
public sealed record FieldOption(string Value, string Label, string? Description = null);

/// <summary>One configurable value. Every value is carried as a string, whatever its kind.</summary>
public sealed record FieldDescriptor
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public FieldKind Kind { get; init; } = FieldKind.Text;
    public bool Required { get; init; }
    public string? Help { get; init; }
    public string? Default { get; init; }
    public string? Placeholder { get; init; }
    public IReadOnlyList<FieldOption> Options { get; init; } = [];

    /// <summary>
    /// True when the choices for this field can be fetched live from the provider (its LookupAsync). The UI
    /// then shows a combobox of human-readable names instead of a box to paste an identifier into. Typing a
    /// value by hand stays possible, because a lookup can fail or be incomplete.
    /// Make every field a lookup whose valid values the provider is able to list.
    /// </summary>
    public bool Lookup { get; init; }

    /// <summary>Keys of the fields in the same form whose values the lookup needs first (e.g. app needs resource group).</summary>
    public IReadOnlyList<string> DependsOn { get; init; } = [];

    /// <summary>
    /// When a looked-up choice is made, also store its label under this key (declare that key as a Hidden
    /// field). Lets a stored identifier be shown by name later without asking the provider again.
    /// </summary>
    public string? StoreLabelAs { get; init; }
}

public sealed record CredentialTypeDescriptor
{
    public required string Key { get; init; }
    public required string DisplayName { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<FieldDescriptor> Fields { get; init; } = [];
}

/// <summary>
/// Describes something that is connected to with settings and a credential: a source provider, or a
/// hosting provider (the settings of one connection to it).
/// </summary>
public sealed record ProviderDescriptor
{
    public required string Key { get; init; }
    public required string DisplayName { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<FieldDescriptor> Fields { get; init; } = [];
    /// <summary>Keys of the credential types this provider can authenticate with.</summary>
    public IReadOnlyList<string> CredentialTypeKeys { get; init; } = [];
    /// <summary>True when the provider can work without any credential.</summary>
    public bool AllowsAnonymous { get; init; }
}

/// <summary>
/// One kind of thing that can be deployed to within a hosting provider. Its fields are what differs from
/// one environment to the next; everything shared lives on the hosting connection.
/// </summary>
public sealed record TargetTypeDescriptor
{
    public required string Key { get; init; }
    public required string DisplayName { get; init; }
    /// <summary>The hosting provider whose connections this target type deploys through.</summary>
    public required string HostingProviderKey { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<FieldDescriptor> Fields { get; init; } = [];
}

public sealed record StepTypeDescriptor
{
    public required string Key { get; init; }
    public required string DisplayName { get; init; }
    public required string Category { get; init; }
    public string? Description { get; init; }
    public IReadOnlyList<FieldDescriptor> Fields { get; init; } = [];
    /// <summary>What later steps can read from <c>${stepName}</c>; null when the step has no output.</summary>
    public string? Output { get; init; }
}

public sealed record CatalogDto
{
    public IReadOnlyList<ProviderDescriptor> SourceProviders { get; init; } = [];
    public IReadOnlyList<ProviderDescriptor> HostingProviders { get; init; } = [];
    public IReadOnlyList<TargetTypeDescriptor> TargetTypes { get; init; } = [];
    public IReadOnlyList<CredentialTypeDescriptor> CredentialTypes { get; init; } = [];
    public IReadOnlyList<StepTypeDescriptor> StepTypes { get; init; } = [];

    /// <summary>The zone schedule times of day are in, as the server names it (for example America/Chicago).</summary>
    public string ServerTimeZone { get; init; } = "";
}
