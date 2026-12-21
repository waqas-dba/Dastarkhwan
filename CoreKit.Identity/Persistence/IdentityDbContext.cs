using CoreKit.Identity.Entities;
using Microsoft.EntityFrameworkCore;

namespace CoreKit.Identity.Persistence;

public sealed class IdentityDbContext : DbContext
{
    public IdentityDbContext(DbContextOptions<IdentityDbContext> options) : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<EmailVerificationToken> EmailVerificationTokens => Set<EmailVerificationToken>();
    public DbSet<IdentityOutboxMessage> OutboxMessages => Set<IdentityOutboxMessage>();
    public DbSet<IdentityEmailOutboxMessage> EmailOutboxMessages => Set<IdentityEmailOutboxMessage>();
    public DbSet<IdentityAuditLog> IdentityAuditLogs => Set<IdentityAuditLog>();
    public DbSet<AccountDeletionRequest> AccountDeletionRequests => Set<AccountDeletionRequest>();
    public DbSet<PlatformRevokedToken> PlatformRevokedTokens => Set<PlatformRevokedToken>();
    public DbSet<AccountActivationToken> AccountActivationTokens => Set<AccountActivationToken>();
    public DbSet<UserTutorialState> UserTutorialStates => Set<UserTutorialState>();
    public DbSet<UserTutorialProgress> UserTutorialProgress => Set<UserTutorialProgress>();
    public DbSet<ExternalLogin> ExternalLogins => Set<ExternalLogin>();
    public DbSet<PendingExternalRegistration> PendingExternalRegistrations => Set<PendingExternalRegistration>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(IdentityDbContextConfigurator.Schema);
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(IdentityDbContext).Assembly);
    }
}