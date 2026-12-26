using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Deployer.Data;

/// <summary>
/// The one model, shared by every database engine. Keep it portable: no HasColumnType, no raw SQL, no
/// engine-specific functions, DateTime (UTC) rather than DateTimeOffset, and a max length on every
/// string that is indexed. Engine-specific code belongs in Deployer.Data.Sqlite / Deployer.Data.MySql.
/// </summary>
public class DeployerDbContext(DbContextOptions<DeployerDbContext> options)
    : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<Credential> Credentials => Set<Credential>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<HostingConnection> HostingConnections => Set<HostingConnection>();
    public DbSet<DeploymentEnvironment> Environments => Set<DeploymentEnvironment>();
    public DbSet<Operation> Operations => Set<Operation>();
    public DbSet<OperationRun> Runs => Set<OperationRun>();
    public DbSet<RunLogEntry> RunLogs => Set<RunLogEntry>();
    public DbSet<DeploymentRecord> Deployments => Set<DeploymentRecord>();
    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();
    public DbSet<User> Users => Set<User>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<UserRole> UserRoles => Set<UserRole>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configuration)
    {
        // Not every engine keeps DateTimeKind. Everything stored is UTC, so say so when reading.
        configuration.Properties<DateTime>().HaveConversion<UtcConverter>();
        configuration.Properties<Enum>().HaveConversion<string>().HaveMaxLength(32);
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        const int name = 200, key = 100;

        model.Entity<Credential>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Name).HasMaxLength(name);
            e.Property(x => x.TypeKey).HasMaxLength(key);
        });

        model.Entity<Project>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Name).HasMaxLength(name);
            e.Property(x => x.SourceProviderKey).HasMaxLength(key);
            e.HasOne(x => x.SourceCredential).WithMany().HasForeignKey(x => x.SourceCredentialId)
                .OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Environments).WithOne().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Operations).WithOne().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<HostingConnection>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Name).HasMaxLength(name);
            e.Property(x => x.ProviderKey).HasMaxLength(key);
            e.HasOne(x => x.Credential).WithMany().HasForeignKey(x => x.CredentialId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<DeploymentEnvironment>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Name).HasMaxLength(name);
            e.Property(x => x.TargetTypeKey).HasMaxLength(key);
            e.HasOne(x => x.HostingConnection).WithMany().HasForeignKey(x => x.HostingConnectionId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        model.Entity<Operation>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Name).HasMaxLength(name);
            e.HasIndex(x => x.NextRunAt);
        });

        model.Entity<OperationRun>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.HasOne<Operation>().WithMany().HasForeignKey(x => x.OperationId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.OperationId, x.StartedAt });
            e.HasIndex(x => x.Status);
        });

        model.Entity<ApiToken>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Name).HasMaxLength(name);
            e.Property(x => x.Prefix).HasMaxLength(32);
            e.Property(x => x.SecretHash).HasMaxLength(64);
            e.Property(x => x.Scopes).HasMaxLength(1000);
            e.HasIndex(x => x.SecretHash).IsUnique();
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<User>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.UserName).HasMaxLength(key);
            e.Property(x => x.DisplayName).HasMaxLength(name);
            e.Property(x => x.PasswordHash).HasMaxLength(300);
            e.HasIndex(x => x.UserName).IsUnique();
        });

        model.Entity<Role>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Name).HasMaxLength(key);
            e.Property(x => x.Description).HasMaxLength(500);
            e.Property(x => x.Scopes).HasMaxLength(1000);
            e.HasIndex(x => x.Name).IsUnique();
            // Every database has this role from the start; it cannot be changed or deleted.
            e.HasData(new Role
            {
                Id = Role.AdministratorId, Name = "Administrator", IsBuiltIn = true, Scopes = "*",
                Description = "Everything, including managing users and roles.",
            });
        });

        model.Entity<UserRole>(e =>
        {
            e.HasKey(x => new { x.UserId, x.RoleId });
            e.HasOne<User>().WithMany(u => u.Roles).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Role).WithMany(r => r.Users).HasForeignKey(x => x.RoleId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<OperationRun>().Property(x => x.StartedBy).HasMaxLength(name);
        model.Entity<Project>().Property(x => x.ApprovedBy).HasMaxLength(name);
        model.Entity<Project>().Property(x => x.ChangedBy).HasMaxLength(name);
        model.Entity<Operation>().Property(x => x.ScheduleApprovedBy).HasMaxLength(name);
        model.Entity<Operation>().Property(x => x.ScheduleRequestedBy).HasMaxLength(name);

        model.Entity<RunLogEntry>(e =>
        {
            e.HasOne<OperationRun>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<DeploymentRecord>(e =>
        {
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.ItemKind).HasMaxLength(key);
            e.Property(x => x.ItemId).HasMaxLength(name);
            e.HasOne<DeploymentEnvironment>().WithMany().HasForeignKey(x => x.EnvironmentId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.EnvironmentId, x.ItemKind, x.ItemId });
        });
    }

    private sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(
        v => v.ToUniversalTime(),
        v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
}
