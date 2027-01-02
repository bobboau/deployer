using Deployer.Abstractions;
using Deployer.Shared;

namespace Deployer.Core;

/// <summary>
/// Everything pluggable, looked up by key. This is the only way Core, the API and (via the catalog) the UI
/// learn what providers, credential types and step types exist. Code must not branch on a particular key.
/// </summary>
public sealed class ProviderRegistry
{
    private readonly Dictionary<string, ISourceProvider> _sources;
    private readonly Dictionary<string, IHostingProvider> _hosting;
    private readonly Dictionary<string, IDeploymentProvider> _deployments;
    private readonly Dictionary<string, IExportProvider> _exports;
    private readonly Dictionary<string, IFileSourceProvider> _fileSources;
    private readonly Dictionary<string, IPublishProvider> _publishers;
    private readonly Dictionary<string, IDataProvider> _data;
    private readonly Dictionary<string, ICredentialType> _credentialTypes;
    private readonly Dictionary<string, IOperationStep> _steps;

    public ProviderRegistry(
        IEnumerable<ISourceProvider> sources,
        IEnumerable<IHostingProvider> hosting,
        IEnumerable<IDeploymentProvider> deployments,
        IEnumerable<IExportProvider> exports,
        IEnumerable<IFileSourceProvider> fileSources,
        IEnumerable<IPublishProvider> publishers,
        IEnumerable<IDataProvider> data,
        IEnumerable<ICredentialType> credentialTypes,
        IEnumerable<IOperationStep> steps)
    {
        _sources = Index(sources, x => x.Descriptor.Key, "source provider");
        _hosting = Index(hosting, x => x.Descriptor.Key, "hosting provider");
        _deployments = Index(deployments, x => x.Descriptor.Key, "target type");
        foreach (var target in _deployments.Values.Where(t => !_hosting.ContainsKey(t.Descriptor.HostingProviderKey)))
            throw new InvalidOperationException(
                $"Target type '{target.Descriptor.Key}' belongs to hosting provider '{target.Descriptor.HostingProviderKey}', which is not registered.");
        _exports = Index(exports, x => x.TargetTypeKey, "export provider");
        foreach (var export in _exports.Keys.Where(k => !_deployments.ContainsKey(k)))
            throw new InvalidOperationException($"An export provider is registered for target type '{export}', which is not registered.");
        _fileSources = Index(fileSources, x => x.TargetTypeKey, "file source provider");
        foreach (var files in _fileSources.Keys.Where(k => !_deployments.ContainsKey(k)))
            throw new InvalidOperationException($"A file source provider is registered for target type '{files}', which is not registered.");
        _publishers = Index(publishers, x => x.TargetTypeKey, "publish provider");
        foreach (var publisher in _publishers.Keys.Where(k => !_deployments.ContainsKey(k)))
            throw new InvalidOperationException($"A publish provider is registered for target type '{publisher}', which is not registered.");
        _data = Index(data, x => x.TargetTypeKey, "data provider");
        foreach (var held in _data.Keys.Where(k => !_deployments.ContainsKey(k)))
            throw new InvalidOperationException($"A data provider is registered for target type '{held}', which is not registered.");
        _credentialTypes = Index(credentialTypes, x => x.Descriptor.Key, "credential type");
        // Every step type, whoever wrote it, can be made to run only when an earlier step's result says so.
        _steps = Index(steps.Select(IOperationStep (s) => new Steps.ConditionalStep(s)), x => x.Descriptor.Key, "step type");
    }

    public ISourceProvider? FindSource(string key) => _sources.GetValueOrDefault(key);
    public IHostingProvider? FindHosting(string key) => _hosting.GetValueOrDefault(key);
    public IDeploymentProvider? FindDeployment(string key) => _deployments.GetValueOrDefault(key);
    public IExportProvider? FindExport(string key) => _exports.GetValueOrDefault(key);
    public IFileSourceProvider? FindFileSource(string key) => _fileSources.GetValueOrDefault(key);
    public IPublishProvider? FindPublish(string key) => _publishers.GetValueOrDefault(key);
    public IDataProvider? FindData(string key) => _data.GetValueOrDefault(key);
    public ICredentialType? FindCredentialType(string key) => _credentialTypes.GetValueOrDefault(key);
    public IOperationStep? FindStep(string key) => _steps.GetValueOrDefault(key);

    public ISourceProvider RequireSource(string key) =>
        FindSource(key) ?? throw new StepFailedException($"Source provider '{key}' is not installed.");

    public IDeploymentProvider RequireDeployment(string key) =>
        FindDeployment(key) ?? throw new StepFailedException($"Target type '{key}' is not installed.");

    public IHostingProvider RequireHosting(string key) =>
        FindHosting(key) ?? throw new StepFailedException($"Hosting provider '{key}' is not installed.");

    public CatalogDto Catalog { get => field ??= BuildCatalog(); private set; }

    private CatalogDto BuildCatalog() => new()
    {
        SourceProviders = [.. _sources.Values.Select(x => x.Descriptor).OrderBy(x => x.DisplayName)],
        HostingProviders = [.. _hosting.Values.Select(x => x.Descriptor).OrderBy(x => x.DisplayName)],
        TargetTypes = [.. _deployments.Values.Select(x => x.Descriptor).OrderBy(x => x.DisplayName)],
        CredentialTypes = [.. _credentialTypes.Values.Select(x => x.Descriptor).OrderBy(x => x.DisplayName)],
        StepTypes = [.. _steps.Values.Select(x => x.Descriptor).OrderBy(x => x.Category).ThenBy(x => x.DisplayName)],
        ServerTimeZone = TimeZoneInfo.Local.Id,
    };

    private static Dictionary<string, T> Index<T>(IEnumerable<T> items, Func<T, string> key, string what)
    {
        var result = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (!result.TryAdd(key(item), item))
                throw new InvalidOperationException($"Two {what}s are registered with the key '{key(item)}'.");
        }
        return result;
    }
}
