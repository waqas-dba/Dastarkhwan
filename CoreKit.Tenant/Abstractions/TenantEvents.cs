namespace CoreKit.Tenant.Abstractions;

public interface ITenantEvent
{
    Guid TenantId { get; }
    DateTime OccurredAt { get; }
}

public interface ITenantEventHandler<TEvent> where TEvent : ITenantEvent
{
    Task HandleAsync(TEvent tenantEvent, CancellationToken ct = default);
}

public interface ITenantIntegrationEvent
{
    DateTime OccurredAt { get; }
}

public interface ITenantIntegrationEventHandler<TEvent> where TEvent : ITenantIntegrationEvent
{
    Task HandleAsync(TEvent integrationEvent, CancellationToken ct = default);
}

public sealed record TenantCreated(Guid TenantId, DateTime OccurredAt) : ITenantIntegrationEvent;

public sealed record TenantDeleted(Guid TenantId, DateTime OccurredAt) : ITenantIntegrationEvent;

public sealed record TenantMemberRemoved(Guid TenantId, Guid UserId, DateTime OccurredAt) : ITenantIntegrationEvent;

public sealed record TenantMemberAdded(Guid TenantId, Guid UserId, bool IsOwner, DateTime OccurredAt)
    : ITenantIntegrationEvent;

public sealed record TenantStatusChanged(Guid TenantId, string Status, DateTime OccurredAt)
    : ITenantIntegrationEvent;

public sealed record TenantMemberOwnershipChanged(
    Guid TenantId, Guid UserId, bool IsOwner, DateTime OccurredAt) : ITenantIntegrationEvent;

public sealed record TenantCreatedEvent(
    Guid TenantId, string Slug, string Name, TenantStatus Status, DateTime OccurredAt) : ITenantEvent;

public sealed record TenantUpdatedEvent(
    Guid TenantId, string Slug, string Name, DateTime OccurredAt) : ITenantEvent;

public sealed record TenantStatusChangedEvent(
    Guid TenantId, TenantStatus From, TenantStatus To, string? Reason, DateTime OccurredAt) : ITenantEvent;

public sealed record TenantDeletedEvent(
    Guid TenantId, string Slug, DateTime OccurredAt) : ITenantEvent;

public sealed record TenantMemberAddedEvent(
    Guid TenantId, Guid UserId, bool IsOwner, DateTime OccurredAt) : ITenantEvent;

public sealed record TenantMemberRemovedEvent(
    Guid TenantId, Guid UserId, DateTime OccurredAt) : ITenantEvent;

public sealed record TenantMemberOwnershipChangedEvent(
    Guid TenantId, Guid UserId, bool IsOwner, DateTime OccurredAt) : ITenantEvent;

public sealed record TenantSettingChangedEvent(
    Guid TenantId, string Key, bool Removed, DateTime OccurredAt) : ITenantEvent;
