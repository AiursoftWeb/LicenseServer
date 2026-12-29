using System.Diagnostics.CodeAnalysis;
using Aiursoft.DbTools;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.LicenseServer.Entities;

[ExcludeFromCodeCoverage]
public abstract class TemplateDbContext(DbContextOptions options) : IdentityDbContext<User>(options), ICanMigrate
{
    public const int MigrationCommandTimeoutSeconds = 1800;

    public DbSet<GlobalSetting> GlobalSettings => Set<GlobalSetting>();
    public DbSet<LicensePoolState> LicensePoolStates => Set<LicensePoolState>();
    public DbSet<LicenseCode> LicenseCodes => Set<LicenseCode>();
    public DbSet<LicenseActivation> LicenseActivations => Set<LicenseActivation>();
    public DbSet<PreviewActivation> PreviewActivations => Set<PreviewActivation>();
    public DbSet<LicenseAuditLog> LicenseAuditLogs => Set<LicenseAuditLog>();
    public DbSet<SupportTicket> SupportTickets => Set<SupportTicket>();
    public DbSet<SupportTicketMessage> SupportTicketMessages => Set<SupportTicketMessage>();
    public DbSet<CommerceOrder> CommerceOrders => Set<CommerceOrder>();
    public DbSet<CommerceWebhookEvent> CommerceWebhookEvents => Set<CommerceWebhookEvent>();
    public DbSet<OrderClaimChallenge> OrderClaimChallenges => Set<OrderClaimChallenge>();
    public DbSet<UserDismissedOrderClaim> UserDismissedOrderClaims => Set<UserDismissedOrderClaim>();
    public DbSet<RefundFeedback> RefundFeedbacks => Set<RefundFeedback>();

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
            .HasIndex(c => c.CommerceOrderId);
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
        builder.Entity<LicenseCode>()
            .HasOne(c => c.CommerceOrder)
            .WithMany(o => o.LicenseCodes)
            .HasForeignKey(c => c.CommerceOrderId)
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

        builder.Entity<PreviewActivation>()
            .HasIndex(p => p.HardwareFingerprintHash)
            .IsUnique();
        builder.Entity<PreviewActivation>()
            .HasIndex(p => p.FirstActivatedAtUtc);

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

        builder.Entity<SupportTicket>()
            .HasIndex(t => t.TicketNumber)
            .IsUnique();
        builder.Entity<SupportTicket>()
            .HasIndex(t => new { t.UserId, t.SupportYearStartUtc, t.Priority });
        builder.Entity<SupportTicket>()
            .HasIndex(t => new { t.UserId, t.Category, t.CreatedAtUtc });
        builder.Entity<SupportTicket>()
            .HasIndex(t => new { t.UserId, t.Category, t.Status });
        builder.Entity<SupportTicket>()
            .HasIndex(t => new { t.Status, t.IsEscalated, t.AwaitingSupportSinceUtc });
        builder.Entity<SupportTicket>()
            .HasIndex(t => t.AlertCenterIncidentId);
        builder.Entity<SupportTicket>()
            .HasOne(t => t.User)
            .WithMany()
            .HasForeignKey(t => t.UserId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.Entity<SupportTicket>()
            .HasOne(t => t.AssignedToUser)
            .WithMany()
            .HasForeignKey(t => t.AssignedToUserId)
            .OnDelete(DeleteBehavior.SetNull);
        builder.Entity<SupportTicket>()
            .HasOne(t => t.LicenseActivation)
            .WithMany()
            .HasForeignKey(t => t.LicenseActivationId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Entity<SupportTicketMessage>()
            .HasIndex(m => new { m.SupportTicketId, m.CreatedAtUtc });
        builder.Entity<SupportTicketMessage>()
            .HasOne(m => m.SupportTicket)
            .WithMany(t => t.Messages)
            .HasForeignKey(m => m.SupportTicketId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.Entity<SupportTicketMessage>()
            .HasOne(m => m.AuthorUser)
            .WithMany()
            .HasForeignKey(m => m.AuthorUserId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Entity<CommerceOrder>()
            .HasIndex(o => new { o.Environment, o.Channel, o.ProviderTransactionId })
            .IsUnique();
        builder.Entity<CommerceOrder>()
            .HasIndex(o => o.UserId);
        builder.Entity<CommerceOrder>()
            .HasIndex(o => o.CustomerEmail);
        builder.Entity<CommerceOrder>()
            .HasIndex(o => o.PayerEmail);
        builder.Entity<CommerceOrder>()
            .HasIndex(o => o.RefundFeedbackTokenHash);
        builder.Entity<CommerceOrder>()
            .HasIndex(o => new { o.Environment, o.Status, o.CreatedAtUtc });
        builder.Entity<CommerceOrder>()
            .HasOne(o => o.User)
            .WithMany()
            .HasForeignKey(o => o.UserId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.Entity<OrderClaimChallenge>()
            .HasIndex(c => new { c.CommerceOrderId, c.UserId, c.CreatedAtUtc });
        builder.Entity<OrderClaimChallenge>()
            .HasIndex(c => new { c.UserId, c.CreatedAtUtc });
        builder.Entity<OrderClaimChallenge>()
            .HasOne(c => c.CommerceOrder)
            .WithMany()
            .HasForeignKey(c => c.CommerceOrderId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.Entity<OrderClaimChallenge>()
            .HasOne(c => c.User)
            .WithMany()
            .HasForeignKey(c => c.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<RefundFeedback>()
            .HasIndex(f => f.SubmittedAtUtc);

        builder.Entity<UserDismissedOrderClaim>()
            .HasIndex(d => new { d.UserId, d.CommerceOrderId })
            .IsUnique();
        builder.Entity<UserDismissedOrderClaim>()
            .HasOne(d => d.User)
            .WithMany()
            .HasForeignKey(d => d.UserId)
            .OnDelete(DeleteBehavior.Cascade);
        builder.Entity<UserDismissedOrderClaim>()
            .HasOne(d => d.CommerceOrder)
            .WithMany()
            .HasForeignKey(d => d.CommerceOrderId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.Entity<CommerceWebhookEvent>()
            .HasIndex(e => new { e.Environment, e.Channel, e.EventId })
            .IsUnique();
        builder.Entity<CommerceWebhookEvent>()
            .HasIndex(e => e.ProviderTransactionId);
        builder.Entity<CommerceWebhookEvent>()
            .HasIndex(e => new { e.Environment, e.Status, e.ReceivedAtUtc });
    }

    public virtual async Task MigrateAsync(CancellationToken cancellationToken)
    {
        if (!Database.IsRelational())
        {
            await Database.MigrateAsync(cancellationToken);
            return;
        }

        var previousTimeout = Database.GetCommandTimeout();
        var timeoutOverridden = previousTimeout is null || MigrationCommandTimeoutSeconds > previousTimeout.Value;
        if (timeoutOverridden)
        {
            Database.SetCommandTimeout(MigrationCommandTimeoutSeconds);
        }

        try
        {
            await Database.MigrateAsync(cancellationToken);
        }
        finally
        {
            if (timeoutOverridden)
            {
                Database.SetCommandTimeout(previousTimeout);
            }
        }
    }

    public virtual Task<bool> CanConnectAsync() =>
        Database.CanConnectAsync();
}
