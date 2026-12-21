using CoreKit.Identity.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using System;
using System.Collections.Generic;
using System.Text;

namespace CoreKit.Identity.Configuration;


public sealed class UserConfiguration : IEntityTypeConfiguration<User>
{
    public void Configure(EntityTypeBuilder<User> builder)
    {
        builder.ToTable("Identity_Users");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever(); // ids are created in code

        builder.Property(x => x.Email).IsRequired().HasMaxLength(320);
        builder.Property(x => x.NormalizedEmail).IsRequired().HasMaxLength(320);
        // Nullable: Google-only accounts have no password hash.
        builder.Property(x => x.PasswordHash).HasMaxLength(500);
        builder.Property(x => x.DisplayName).HasMaxLength(200);
        builder.Property(x => x.Mobile).HasMaxLength(50);
        builder.Property(x => x.NormalizedMobile).HasMaxLength(50);

        builder.Property(x => x.AccessFailedCount).IsRequired();

        builder.Property(x => x.LockoutEnd);

        builder.Property(x => x.SecurityVersion).IsRequired();
        builder.Property(x => x.PlatformTotpSecret).HasMaxLength(512);
        builder.Property(x => x.PlatformTotpEnabled).IsRequired().HasDefaultValue(false);
        builder.Property(x => x.PlatformTotpLastUsedStep);
        builder.Property(x => x.PlatformTotpFailedCount).IsRequired().HasDefaultValue(0);
        builder.Property(x => x.PlatformTotpLockoutEnd);
        builder.Property(x => x.EnrollmentToken).HasMaxLength(256);
        builder.Property(x => x.EnrollmentTokenExpiresAt);

        // The database itself refuses a second account with the same email,
        // even if two requests race past the application check.
        builder.HasIndex(x => x.NormalizedEmail)
            .IsUnique()
            .HasDatabaseName("UX_Identity_Users_NormalizedEmail");

        // The database itself refuses a second account with the same mobile number.
        // Nullable columns allow multiple NULLs in PostgreSQL, which is fine:
        // existing users without a mobile all share NULL.
        builder.HasIndex(x => x.NormalizedMobile)
            .IsUnique()
            .HasDatabaseName("UX_Identity_Users_NormalizedMobile")
            .HasFilter("\"NormalizedMobile\" IS NOT NULL");

        // AUTH-PL-07: one live enrollment token per hash, enforced by the
        // database — revocation/expiry lookups by hash stay unambiguous
        // even if two issuances race. NULLs (no token) are exempt.
        builder.HasIndex(x => x.EnrollmentToken)
            .IsUnique()
            .HasDatabaseName("UX_Identity_Users_EnrollmentToken")
            .HasFilter("\"EnrollmentToken\" IS NOT NULL");
    }
}
