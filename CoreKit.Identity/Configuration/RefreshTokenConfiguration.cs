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
        builder.ToTable("Identity_RefreshTokens");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();

        builder.Property(x => x.TokenHash).IsRequired().HasMaxLength(128);

        builder.Property(x => x.FamilyId).IsRequired();

        builder.Property(x => x.RevokedReason);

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
