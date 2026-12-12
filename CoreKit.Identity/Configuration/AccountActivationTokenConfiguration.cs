using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoreKit.Identity.Configuration;

public sealed class AccountActivationTokenConfiguration
    : IEntityTypeConfiguration<AccountActivationToken>
{
    public void Configure(EntityTypeBuilder<AccountActivationToken> builder)
    {
        builder.ToTable("Identity_AccountActivationTokens");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();
        builder.Property(x => x.TokenHash).IsRequired().HasMaxLength(128);
        builder.HasOne(x => x.User).WithMany()
            .HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(x => x.TokenHash).IsUnique()
            .HasDatabaseName("UX_Identity_AccountActivationTokens_TokenHash");
        builder.HasIndex(x => x.UserId);
        builder.HasIndex(x => x.ExpiresAt);
    }
}
