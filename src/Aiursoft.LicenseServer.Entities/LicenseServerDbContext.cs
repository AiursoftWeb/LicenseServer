using System.Diagnostics.CodeAnalysis;
using Aiursoft.DbTools;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.LicenseServer.Entities;

[ExcludeFromCodeCoverage]
public abstract class TemplateDbContext(DbContextOptions options) : IdentityDbContext<User>(options), ICanMigrate
{
    public DbSet<GlobalSetting> GlobalSettings => Set<GlobalSetting>();
    public DbSet<LicensePoolState> LicensePoolStates => Set<LicensePoolState>();
    public DbSet<LicenseCode> LicenseCodes => Set<LicenseCode>();
    public DbSet<LicenseActivation> LicenseActivations => Set<LicenseActivation>();
    public DbSet<LicenseAuditLog> LicenseAuditLogs => Set<LicenseAuditLog>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);

        builder.Entity<LicenseCode>()
            .HasIndex(c => c.Code)
            .IsUnique();
        builder.Entity<LicenseCode>()
            .HasIndex(c => c.Status);
        builder.Entity<LicenseCode>()
            .HasIndex(c => c.OwnerUserId);
        builder.Entity<LicenseCode>()
            .HasIndex(c => c.ExternalOrderId);
        builder.Entity<LicenseCode>()
            .HasOne(c => c.OwnerUser)
            .WithMany()
            .HasForeignKey(c => c.OwnerUserId)
            .OnDelete(DeleteBehavior.SetNull);
        builder.Entity<LicenseCode>()
            .HasOne(c => c.IssuedByUser)
            .WithMany()
            .HasForeignKey(c => c.IssuedByUserId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Entity<LicenseActivation>()
            .HasIndex(a => new { a.LicenseCodeId, a.HardwareFingerprintHash })
            .IsUnique();
        builder.Entity<LicenseActivation>()
            .HasIndex(a => new { a.LicenseCodeId, a.IsActive });
        builder.Entity<LicenseActivation>()
            .HasOne(a => a.LicenseCode)
            .WithMany(c => c.Activations)
            .HasForeignKey(a => a.LicenseCodeId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<LicenseAuditLog>()
            .HasIndex(l => new { l.LicenseCodeId, l.CreatedAtUtc });
        builder.Entity<LicenseAuditLog>()
            .HasOne(l => l.LicenseCode)
            .WithMany(c => c.AuditLogs)
            .HasForeignKey(l => l.LicenseCodeId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.Entity<LicenseAuditLog>()
            .HasOne(l => l.ActorUser)
            .WithMany()
            .HasForeignKey(l => l.ActorUserId)
            .OnDelete(DeleteBehavior.SetNull);
    }

    public virtual Task MigrateAsync(CancellationToken cancellationToken) =>
        Database.MigrateAsync(cancellationToken);

    public virtual Task<bool> CanConnectAsync() =>
        Database.CanConnectAsync();
}
