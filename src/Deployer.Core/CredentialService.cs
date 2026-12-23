using Deployer.Abstractions;
using Deployer.Data;
using Deployer.Shared;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Deployer.Core;

/// <summary>
/// Stores credentials and hands decrypted values to providers. Secret fields are encrypted with Data
/// Protection before they reach the database and are never returned through the API.
/// </summary>
public sealed class CredentialService(DeployerDbContext db, ProviderRegistry registry, IDataProtectionProvider protection)
{
    private readonly IDataProtector _protector = protection.CreateProtector("Deployer.Credentials.v1");

    public async Task<List<CredentialDto>> ListAsync(CancellationToken ct) =>
        [.. (await db.Credentials.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct)).Select(ToDto)];

    public async Task<CredentialDto> GetAsync(Guid id, CancellationToken ct) =>
        ToDto(await db.Credentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct)
              ?? throw new NotFoundException("Credential"));

    public async Task<CredentialDto> SaveAsync(Guid? id, CredentialDto dto, CancellationToken ct)
    {
        var type = registry.FindCredentialType(dto.TypeKey)?.Descriptor
                   ?? throw new ValidationFailedException($"Unknown credential type '{dto.TypeKey}'.");

        Credential entity;
        if (id is null)
        {
            entity = new Credential { Id = Guid.NewGuid(), TypeKey = type.Key, CreatedAt = DateTime.UtcNow };
            db.Credentials.Add(entity);
        }
        else
        {
            entity = await db.Credentials.FirstOrDefaultAsync(c => c.Id == id, ct) ?? throw new NotFoundException("Credential");
            if (entity.TypeKey != type.Key)
                throw new ValidationFailedException("A credential's type cannot be changed. Create a new credential instead.");
        }

        var secrets = ReadSecrets(entity);
        var config = new Dictionary<string, string?>();
        foreach (var field in type.Fields)
        {
            var value = dto.Values.GetValueOrDefault(field.Key)?.Trim();
            if (field.Kind == FieldKind.Secret)
            {
                // Blank means "keep what is stored": the UI never receives secrets, so it cannot send them back.
                if (!string.IsNullOrEmpty(value)) secrets[field.Key] = value;
            }
            else
            {
                config[field.Key] = value;
            }
        }

        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(dto.Name)) errors.Add("Name is required.");
        foreach (var field in type.Fields.Where(f => f.Required))
        {
            var value = field.Kind == FieldKind.Secret ? secrets.GetValueOrDefault(field.Key) : config.GetValueOrDefault(field.Key);
            if (string.IsNullOrWhiteSpace(value)) errors.Add($"{field.Label} is required.");
        }
        if (errors.Count > 0) throw new ValidationFailedException(errors);

        entity.Name = dto.Name.Trim();
        entity.ConfigJson = CoreJson.Write(config);
        entity.ProtectedSecrets = secrets.Count == 0 ? null : _protector.Protect(CoreJson.Write(secrets));
        entity.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return ToDto(entity);
    }

    public async Task DeleteAsync(Guid id, CancellationToken ct)
    {
        var entity = await db.Credentials.FirstOrDefaultAsync(c => c.Id == id, ct) ?? throw new NotFoundException("Credential");
        var users = await db.Projects.Where(p => p.SourceCredentialId == id).Select(p => p.Name)
            .Union(db.HostingConnections.Where(h => h.CredentialId == id).Select(h => h.Name))
            .ToListAsync(ct);
        if (users.Count > 0)
            throw new ValidationFailedException($"This credential is used by: {string.Join(", ", users)}.");
        db.Credentials.Remove(entity);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Decrypts a credential for a provider call. Null id means anonymous.</summary>
    public async Task<ResolvedCredential?> ResolveAsync(Guid? id, CancellationToken ct)
    {
        if (id is null) return null;
        var entity = await db.Credentials.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct)
                     ?? throw new StepFailedException("The configured credential no longer exists.");
        var values = CoreJson.ReadConfig(entity.ConfigJson);
        foreach (var (key, value) in ReadSecrets(entity)) values[key] = value;
        return new ResolvedCredential(entity.TypeKey, values);
    }

    private Dictionary<string, string?> ReadSecrets(Credential entity)
    {
        if (string.IsNullOrEmpty(entity.ProtectedSecrets)) return [];
        try
        {
            return CoreJson.ReadConfig(_protector.Unprotect(entity.ProtectedSecrets));
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            throw new StepFailedException(
                $"The secrets of credential '{entity.Name}' cannot be decrypted. The data protection keys have changed; enter the secrets again.");
        }
    }

    private CredentialDto ToDto(Credential entity)
    {
        var type = registry.FindCredentialType(entity.TypeKey)?.Descriptor;
        var secretKeys = type?.Fields.Where(f => f.Kind == FieldKind.Secret).Select(f => f.Key).ToHashSet() ?? [];
        Dictionary<string, string?> stored;
        try { stored = ReadSecrets(entity); }
        catch (StepFailedException) { stored = []; }

        return new CredentialDto
        {
            Id = entity.Id,
            Name = entity.Name,
            TypeKey = entity.TypeKey,
            Values = CoreJson.ReadConfig(entity.ConfigJson).Where(kv => !secretKeys.Contains(kv.Key)).ToDictionary(),
            SecretsSet = [.. stored.Where(kv => !string.IsNullOrEmpty(kv.Value)).Select(kv => kv.Key)],
        };
    }
}
