using CoreKit.Identity.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoreKit.Identity.Configuration;

public sealed class UserTutorialProgressConfiguration : IEntityTypeConfiguration<UserTutorialProgress>
{
    public void Configure(EntityTypeBuilder<UserTutorialProgress> builder)
    {
        // Step bounds closed at the database too; the key format itself is
        // validated in the service (FluentValidation) — varchar(64) is the
        // storage backstop. No RLS policy, same reasoning as
        // UserTutorialStateConfiguration (Identity_Users precedent,
        // inventoried unpolicied-by-design in StartupComposition).
        builder.ToTable("Identity_UserTutorialProgress", t => t.HasCheckConstraint(
            "CK_Identity_UserTutorialProgress_CurrentStep",
            "\"CurrentStep\" >= 0 AND \"CurrentStep\" <= 200"));

        builder.HasKey(x => new { x.UserId, x.TutorialKey });

        builder.Property(x => x.TutorialKey).IsRequired().HasMaxLength(64);
        builder.Property(x => x.CurrentStep).IsRequired().HasDefaultValue(0);

        builder.HasOne(x => x.User)
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
