using CoreKit.Identity.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoreKit.Identity.Configuration;

public sealed class PendingExternalRegistrationConfiguration
    : IEntityTypeConfiguration<PendingExternalRegistration>
{
    public void Configure(EntityTypeBuilder<PendingExternalRegistration> builder)
    {
        builder.ToTable("Identity_PendingExternalRegistrations");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();

        builder.Property(x => x.Kind).IsRequired().HasMaxLength(16);
        builder.Property(x => x.Provider).IsRequired().HasMaxLength(32);
        builder.Property(x => x.Intent).IsRequired().HasMaxLength(16);
        builder.Property(x => x.StateHash).HasMaxLength(128);
        builder.Property(x => x.NonceHash).HasMaxLength(128);
        builder.Property(x => x.TokenHash).HasMaxLength(128);
        builder.Property(x => x.BrowserBindingHash).HasMaxLength(128);
        builder.Property(x => x.ProviderSubject).HasMaxLength(255);
        builder.Property(x => x.Email).HasMaxLength(320);
        builder.Property(x => x.NormalizedEmail).HasMaxLength(320);
        builder.Property(x => x.DisplayName).HasMaxLength(200);
        builder.Property(x => x.HostedDomain).HasMaxLength(255);
        builder.Property(x => x.ReturnTo).HasMaxLength(512);

        // Lookup keys are unique when present; NULLs (the other
        // kinds) are exempt, the enrollment-token precedent.
        builder.HasIndex(x => x.StateHash)
            .IsUnique()
            .HasDatabaseName("UX_Identity_PendingExternalRegistrations_StateHash")
            .HasFilter("\"StateHash\" IS NOT NULL");
        builder.HasIndex(x => x.TokenHash)
            .IsUnique()
            .HasDatabaseName("UX_Identity_PendingExternalRegistrations_TokenHash")
            .HasFilter("\"TokenHash\" IS NOT NULL");

        // Link-resume lookup: the correlation cookie (never a URL
        // state) finds the password-proved link record.
        builder.HasIndex(x => x.BrowserBindingHash)
            .IsUnique()
            .HasDatabaseName("UX_Identity_PendingExternalRegistrations_BrowserBindingHash")
            .HasFilter("\"BrowserBindingHash\" IS NOT NULL");

        builder.HasIndex(x => x.ExpiresAtUtc); // retention purge
    }
}
