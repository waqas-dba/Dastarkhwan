using CoreKit.Identity.Entities;
using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoreKit.Identity.Configuration;

public sealed class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    public void Configure(EntityTypeBuilder<RefreshToken> builder)
    {
        // AUTH-PL-07: the purpose vocabulary is closed at the database too,
        // so a stray writer can never mint a family neither surface owns.
        builder.ToTable("Identity_RefreshTokens", t => t.HasCheckConstraint(
            "CK_Identity_RefreshTokens_Purpose",
            "\"Purpose\" IN ('tenant', 'platform')"));

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();

        builder.Property(x => x.TokenHash).IsRequired().HasMaxLength(128);

        builder.Property(x => x.FamilyId).IsRequired();

        // AUTH-PL-07: bounded reason vocabulary (RefreshTokenRevokedReasons).
        builder.Property(x => x.RevokedReason).HasMaxLength(64);

        // T5 remember-me. Deliberately NO HasDefaultValue here: EF treats
        // the CLR default as the "unset" sentinel for a store-defaulted
        // property, so HasDefaultValue(true) would make Persistent=false
        // (the CLR default) look unset and the database default would
        // silently flip session-mode families back to persistent. The
        // defaults for pre-T5 rows live in the migration's AddColumn
        // defaultValue instead; every insert sends both values explicitly
        // (entity defaults: tenant / persistent).
        builder.Property(x => x.Purpose).IsRequired().HasMaxLength(16);
        builder.Property(x => x.Persistent).IsRequired();

        builder.HasOne(x => x.User)
            .WithMany(x => x.RefreshTokens)
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => x.TokenHash)
            .IsUnique()
            .HasDatabaseName("UX_Identity_RefreshTokens_TokenHash");

        builder.HasIndex(x => x.UserId);
        builder.HasIndex(x => x.ExpiresAt); // for deleting old tokens
        // Family-wide probes and revocations (reuse detection: HasActiveTokenInFamilyAsync,
        // RevokeAllInFamilyAsync and the replay path in RefreshTokenRepository) filter on
        // FamilyId alone; without this index every refresh/reuse event scans the token
        // history (DBA-4).
        builder.HasIndex(x => x.FamilyId);
    }
}
