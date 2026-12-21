using CoreKit.Identity.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoreKit.Identity.Configuration;

public sealed class ExternalLoginConfiguration : IEntityTypeConfiguration<ExternalLogin>
{
    public void Configure(EntityTypeBuilder<ExternalLogin> builder)
    {
        builder.ToTable("Identity_ExternalLogins");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).ValueGeneratedNever();

        builder.Property(x => x.Provider).IsRequired().HasMaxLength(32);
        // Google sub is at most 255 ASCII characters (OIDC spec).
        builder.Property(x => x.ProviderSubject).IsRequired().HasMaxLength(255);
        builder.Property(x => x.EmailAtLink).HasMaxLength(320);
        builder.Property(x => x.DisplayNameAtLink).HasMaxLength(200);

        builder.HasOne(x => x.User)
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        // One subject -> exactly one user, enforced by the database
        // even when two callbacks race.
        builder.HasIndex(x => new { x.Provider, x.ProviderSubject })
            .IsUnique()
            .HasDatabaseName("UX_Identity_ExternalLogins_Provider_Subject");

        // MVP: at most one Google link per user.
        builder.HasIndex(x => new { x.UserId, x.Provider })
            .IsUnique()
            .HasDatabaseName("UX_Identity_ExternalLogins_User_Provider");
    }
}
