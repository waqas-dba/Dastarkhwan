using CoreKit.Identity.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoreKit.Identity.Configuration;

public sealed class IdentityEmailOutboxMessageConfiguration
    : IEntityTypeConfiguration<IdentityEmailOutboxMessage>
{
    public void Configure(EntityTypeBuilder<IdentityEmailOutboxMessage> builder)
    {
        builder.ToTable("Identity_EmailOutboxMessages");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();

        // Base64 AES-GCM over a small JSON payload (address, name, token):
        // a few hundred bytes in practice; the cap is a backstop.
        builder.Property(x => x.PayloadCiphertext).HasMaxLength(4000);
        builder.Property(x => x.LeaseOwner).HasMaxLength(128);
        builder.Property(x => x.LastError).HasMaxLength(128);

        builder.HasIndex(x => new { x.Status, x.NextAttemptAt })
            .HasDatabaseName("IX_Identity_EmailOutboxMessages_Status_NextAttemptAt");

        builder.HasIndex(x => x.UserId)
            .HasDatabaseName("IX_Identity_EmailOutboxMessages_UserId");

        builder.HasIndex(x => x.CreatedAt)
            .HasDatabaseName("IX_Identity_EmailOutboxMessages_CreatedAt");
    }
}
