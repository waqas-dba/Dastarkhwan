using CoreKit.Identity.Entities;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoreKit.Identity.Configuration;

public sealed class AccountDeletionRequestConfiguration : IEntityTypeConfiguration<AccountDeletionRequest>
{
    public void Configure(EntityTypeBuilder<AccountDeletionRequest> builder)
    {
        builder.ToTable("Identity_AccountDeletionRequests");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();

        builder.Property(x => x.Status).HasConversion<string>().HasMaxLength(16).IsRequired();

        // At most one Pending request per user (B-21(b)): the service checks
        // first; this filtered unique index is the race backstop. No FK to
        // the user — the request row is the execution record and must survive
        // the user's deletion.
        builder.HasIndex(x => x.UserId)
            .IsUnique()
            .HasFilter("\"Status\" = 'Pending'")
            .HasDatabaseName("UX_Identity_AccountDeletionRequests_PendingUser");

        builder.HasIndex(x => x.Status);
    }
}
