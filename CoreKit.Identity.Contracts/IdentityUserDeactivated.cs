namespace CoreKit.Identity.Contracts;

public sealed record IdentityUserDeactivated(Guid UserId, DateTime OccurredAt)
    : IIdentityIntegrationEvent;
