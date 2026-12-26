using Deployer.Abstractions;
using Deployer.Data;
using Deployer.Shared;
using Microsoft.EntityFrameworkCore;

namespace Deployer.Core;

/// <summary>
/// Connections to hosting services. A connection belongs to no project: it is set up once (account-level
/// settings plus a credential) and any number of environments, in any projects, deploy through it.
/// </summary>
public sealed class HostingConnectionService(DeployerDbContext db, ProviderRegistry registry, CredentialService credentials, ApprovalService approvals)
{
    public async Task<List<HostingConnectionDto>> ListAsync(CancellationToken ct)
    {
        var connections = await db.HostingConnections.AsNoTracking().OrderBy(h => h.Name).ToListAsync(ct);
        var uses = await db.Environments.GroupBy(e => e.HostingConnectionId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        return [.. connections.Select(h => ToDto(h, uses.GetValueOrDefault(h.Id)))];
    }

    public async Task<HostingConnectionDto> GetAsync(Guid id, CancellationToken ct)
    {
        var entity = await db.HostingConnections.AsNoTracking().FirstOrDefaultAsync(h => h.Id == id, ct)
                     ?? throw new NotFoundException("Hosting connection");
        return ToDto(entity, await db.Environments.CountAsync(e => e.HostingConnectionId == id, ct));
    }

    /// <param name="editor">
    /// Who is saving. A connection decides where the projects that use it deploy, so a change by someone who
    /// may not run operations makes those projects wait for approval. Null: the server itself.
    /// </param>
    public async Task<HostingConnectionDto> SaveAsync(Guid? id, HostingConnectionDto dto, CancellationToken ct, Editor? editor = null)
    {
        if (id is { } existing) await approvals.EnsureConnectionOpenAsync(existing, ct);
        var provider = registry.FindHosting(dto.ProviderKey)?.Descriptor
                       ?? throw new ValidationFailedException("Choose a hosting provider.");

        HostingConnection entity;
        if (id is null)
        {
            entity = new HostingConnection { Id = Guid.NewGuid(), ProviderKey = provider.Key, CreatedAt = DateTime.UtcNow };
            db.HostingConnections.Add(entity);
        }
        else
        {
            entity = await db.HostingConnections.FirstOrDefaultAsync(h => h.Id == id, ct) ?? throw new NotFoundException("Hosting connection");
            if (entity.ProviderKey != provider.Key)
                throw new ValidationFailedException("A connection's hosting provider cannot be changed. Create a new connection instead.");
        }

        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(dto.Name)) errors.Add("Name is required.");
        foreach (var field in provider.Fields.Where(f => f.Required && string.IsNullOrWhiteSpace(dto.Config.GetValueOrDefault(f.Key))))
            errors.Add($"{field.Label} is required.");

        if (dto.CredentialId is null)
        {
            if (!provider.AllowsAnonymous) errors.Add($"{provider.DisplayName} needs a credential.");
        }
        else
        {
            var typeKey = await db.Credentials.Where(c => c.Id == dto.CredentialId).Select(c => c.TypeKey).FirstOrDefaultAsync(ct);
            if (typeKey is null) errors.Add("The selected credential no longer exists.");
            else if (!provider.CredentialTypeKeys.Contains(typeKey)) errors.Add($"The selected credential is not of a type {provider.DisplayName} can use.");
        }
        if (errors.Count > 0) throw new ValidationFailedException(errors);

        entity.Name = dto.Name.Trim();
        entity.ConfigJson = CoreJson.Write(provider.Fields
            .Where(f => !string.IsNullOrWhiteSpace(dto.Config.GetValueOrDefault(f.Key)))
            .ToDictionary(f => f.Key, f => dto.Config[f.Key]?.Trim()));
        entity.CredentialId = dto.CredentialId;
        entity.UpdatedAt = DateTime.UtcNow;
        if (id is not null) await approvals.ReviewConnectionAsync(entity.Id, editor ?? Editor.System, ct);
        await db.SaveChangesAsync(ct);
        return await GetAsync(entity.Id, ct);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var entity = await db.HostingConnections.FirstOrDefaultAsync(h => h.Id == id, ct) ?? throw new NotFoundException("Hosting connection");
        var users = await db.Projects.Where(p => p.Environments.Any(e => e.HostingConnectionId == id)).Select(p => p.Name).ToListAsync(ct);
        if (users.Count > 0)
            throw new ValidationFailedException($"This connection is used by environments of: {string.Join(", ", users)}.");
        await approvals.EnsureConnectionNotNeededAsync(id, ct);
        db.HostingConnections.Remove(entity);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Tries a connection's settings and credential, before or after saving.</summary>
    public async Task<TestResultDto> TestAsync(TestSourceRequest request, CancellationToken ct)
    {
        var provider = registry.FindHosting(request.ProviderKey);
        if (provider is null) return new TestResultDto(false, "Choose a hosting provider.");
        try
        {
            var result = await provider.TestAsync(
                new ProviderContext(request.Config, await credentials.ResolveAsync(request.CredentialId, ct)), ct);
            return new TestResultDto(result.Ok, result.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new TestResultDto(false, ex.Message);
        }
    }

    private HostingConnectionDto ToDto(HostingConnection entity, int environmentCount)
    {
        var config = CoreJson.ReadConfig(entity.ConfigJson);
        return new HostingConnectionDto
        {
            Id = entity.Id,
            Name = entity.Name,
            ProviderKey = entity.ProviderKey,
            Config = config,
            CredentialId = entity.CredentialId,
            Summary = registry.FindHosting(entity.ProviderKey)?.Summarize(config) ?? "",
            EnvironmentCount = environmentCount,
        };
    }
}
