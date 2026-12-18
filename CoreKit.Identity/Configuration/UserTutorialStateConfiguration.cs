using CoreKit.Identity.Entities;
using CoreKit.Identity.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace CoreKit.Identity.Configuration;

public sealed class UserTutorialStateConfiguration : IEntityTypeConfiguration<UserTutorialState>
{
    public void Configure(EntityTypeBuilder<UserTutorialState> builder)
    {
        // The vocabularies are closed at the database too (RefreshToken
        // purpose precedent), so a stray writer can never store a language
        // or welcome state no client understands. No RLS policy: like
        // Identity_Users this is global identity data with no tenant leg —
        // rows must be readable pre-tenant and across tenant switch;
        // protection is app-layer sub-claim scoping, and the table is
        // inventoried unpolicied-by-design in the StartupComposition probe.
        builder.ToTable("Identity_UserTutorialStates", t =>
        {
            t.HasCheckConstraint(
                "CK_Identity_UserTutorialStates_Language",
                "\"Language\" IS NULL OR \"Language\" IN ('en', 'ur')");
            t.HasCheckConstraint(
                "CK_Identity_UserTutorialStates_WelcomeState",
                "\"WelcomeState\" IN ('unseen', 'remind', 'dismissed')");
        });

        builder.HasKey(x => x.UserId);
        builder.Property(x => x.UserId).ValueGeneratedNever(); // the account id, created in code

        builder.Property(x => x.Language).HasMaxLength(8);
        builder.Property(x => x.WelcomeState).IsRequired().HasMaxLength(16)
            .HasDefaultValue(TutorialWelcomeStates.Unseen);

        builder.HasOne(x => x.User)
            .WithMany()
            .HasForeignKey(x => x.UserId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
