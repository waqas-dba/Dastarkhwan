using CoreKit.Identity.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoreKit.Identity.Configuration;

public sealed class IdentityAuditLogConfiguration : IEntityTypeConfiguration<IdentityAuditLog>
{
    public void Configure(EntityTypeBuilder<IdentityAuditLog> builder)
    {
        builder.ToTable("Identity_AuditLogs");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();

        // No foreign key on UserId by design: forensic rows must survive user
        // deletion, and unknown-identifier failures have no user (see the entity).
        builder.Property(x => x.UserId);

        builder.Property(x => x.EventType).IsRequired().HasMaxLength(64);

        // Same bound as the login identifier itself (AuthService.MaxEmailLength).
        builder.Property(x => x.AttemptedIdentifier).HasMaxLength(320);

        builder.Property(x => x.CreatedAtUtc).IsRequired();

        // Forensic queries: one account's history in time order, and the whole
        // trail in time order (for example every lockout in a window).
        builder.HasIndex(x => new { x.UserId, x.CreatedAtUtc })
            .HasDatabaseName("IX_Identity_AuditLogs_UserId_CreatedAtUtc");

        builder.HasIndex(x => x.CreatedAtUtc)
            .HasDatabaseName("IX_Identity_AuditLogs_CreatedAtUtc");
    }
}
