using CoreKit.Identity.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoreKit.Identity.Configuration;

public sealed class PlatformRevokedTokenConfiguration : IEntityTypeConfiguration<PlatformRevokedToken>
{
    public void Configure(EntityTypeBuilder<PlatformRevokedToken> builder)
    {
        builder.ToTable("Identity_PlatformRevokedTokens");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.JtiHash).IsRequired().HasMaxLength(64);
        builder.HasIndex(x => x.JtiHash).IsUnique()
            .HasDatabaseName("UX_Identity_PlatformRevokedTokens_JtiHash");
        builder.HasIndex(x => x.ExpiresAtUtc);
    }
}
