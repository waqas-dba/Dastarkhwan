using CoreKit.Identity.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoreKit.Identity.Configuration;

public sealed class IdentityOutboxMessageConfiguration : IEntityTypeConfiguration<IdentityOutboxMessage>
{
    public void Configure(EntityTypeBuilder<IdentityOutboxMessage> builder)
    {
        builder.ToTable("Identity_OutboxMessages");

        builder.HasKey(x => x.EventId);
        builder.Property(x => x.EventId).ValueGeneratedNever();

        builder.Property(x => x.EventType).IsRequired().HasMaxLength(128);
        // Capped at 4000 like Tenant's outbox payload (N-25): the only Identity
        // integration events are IdentityUserDeactivated / IdentityUserDeleted —
        // a Guid plus a timestamp, ~90 bytes of JSON — so the cap is a backstop
        // against a future unbounded producer, never a live constraint.
        builder.Property(x => x.PayloadJson).IsRequired().HasMaxLength(4000);
        builder.Property(x => x.LeaseOwner).HasMaxLength(128);
        builder.Property(x => x.LastError).HasMaxLength(512);

        builder.HasIndex(x => new { x.Status, x.NextAttemptAt })
            .HasDatabaseName("IX_Identity_OutboxMessages_Status_NextAttemptAt");

        builder.HasIndex(x => x.SubjectUserId)
            .HasDatabaseName("IX_Identity_OutboxMessages_SubjectUserId");

        builder.HasIndex(x => x.CreatedAt)
            .HasDatabaseName("IX_Identity_OutboxMessages_CreatedAt");
    }
}