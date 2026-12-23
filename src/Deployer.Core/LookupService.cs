using Deployer.Abstractions;
using Deployer.Core.Engine;
using Deployer.Data;
using Deployer.Shared;
using Microsoft.EntityFrameworkCore;

namespace Deployer.Core;

/// <summary>
/// Fetches the live choices for a field from whichever provider owns it, so forms can offer names to pick
/// instead of identifiers to paste. Works on unsaved forms: the request carries the values typed so far.
/// A failed lookup is an answer, not an error: the form falls back to typing.
/// </summary>
public sealed class LookupService(DeployerDbContext db, ProviderRegistry registry, CredentialService credentials)
{
    public Task<LookupResultDto> SourceAsync(LookupRequest request, CancellationToken ct) => Guard(async () =>
    {
        var provider = registry.FindSource(request.Key) ?? throw new ProviderException("Unknown source provider.");
        Require(provider.Descriptor.Fields, request);
        return await provider.LookupAsync(new ProviderContext(request.Values, await credentials.ResolveAsync(request.CredentialId, ct)), request.Field, ct);
    });

    public Task<LookupResultDto> HostingAsync(LookupRequest request, CancellationToken ct) => Guard(async () =>
    {
        var provider = registry.FindHosting(request.Key) ?? throw new ProviderException("Unknown hosting provider.");
        Require(provider.Descriptor.Fields, request);
        return await provider.LookupAsync(new ProviderContext(request.Values, await credentials.ResolveAsync(request.CredentialId, ct)), request.Field, ct);
    });

    public Task<LookupResultDto> TargetAsync(LookupRequest request, CancellationToken ct) => Guard(async () =>
    {
        var target = registry.FindDeployment(request.Key) ?? throw new ProviderException("Unknown target type.");
        Require(target.Descriptor.Fields, request);
        var connection = await db.HostingConnections.AsNoTracking().FirstOrDefaultAsync(h => h.Id == request.HostingConnectionId, ct)
                         ?? throw new ProviderException("Choose a hosting connection first.");
        if (connection.ProviderKey != target.Descriptor.HostingProviderKey)
            throw new ProviderException("That kind of target does not belong to the chosen hosting connection.");
        return await target.LookupAsync(new DeploymentContext(
            new ProviderContext(CoreJson.ReadConfig(connection.ConfigJson), await credentials.ResolveAsync(connection.CredentialId, ct)),
            request.Values), request.Field, ct);
    });

    public Task<LookupResultDto> StepAsync(LookupRequest request, CancellationToken ct) => Guard(async () =>
    {
        var step = registry.FindStep(request.Key) ?? throw new ProviderException("Unknown step type.");
        Require(step.Descriptor.Fields, request);
        var source = request.Source is { ProviderKey.Length: > 0 }
            ? request.Source
            : throw new ProviderException("Configure the project's source first.");
        return await step.LookupAsync(
            new StepLookupContext(request.Values, new SourceAccess(source.ProviderKey, source.Config, source.CredentialId, registry, credentials)),
            request.Field, ct);
    });

    private sealed record StepLookupContext(IReadOnlyDictionary<string, string?> Values, ISourceAccess Source) : IStepLookupContext;

    private static void Require(IReadOnlyList<FieldDescriptor> fields, LookupRequest request)
    {
        var field = fields.FirstOrDefault(f => f.Key == request.Field && f.Lookup) ?? throw new ProviderException("This field has no choices to look up.");
        var missing = field.DependsOn.Where(k => string.IsNullOrWhiteSpace(request.Values.GetValueOrDefault(k)))
            .Select(k => fields.FirstOrDefault(f => f.Key == k)?.Label ?? k).ToList();
        if (missing.Count > 0) throw new ProviderException($"Fill in {string.Join(" and ", missing)} first.");
    }

    private static async Task<LookupResultDto> Guard(Func<Task<IReadOnlyList<FieldOption>>> lookup)
    {
        try
        {
            var options = await lookup();
            return new LookupResultDto(true, options.Count == 0 ? "Nothing was found to choose from." : null, options);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new LookupResultDto(false, ex.Message, []);
        }
    }
}
