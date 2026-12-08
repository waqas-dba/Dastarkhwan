using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Events;
using CoreKit.Tenant.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// Delivers rows from the tenant outbox to the same in-process integration handlers that
/// TenantEventPublisher calls right after a commit (role provisioning, role cleanup, ...).
///
/// The in-process call is fast but a failing handler is only logged. This transport is the safety
/// net: the outbox row stays Pending and is retried with back-off until every handler succeeds.
/// All handlers are idempotent (provisioning is a no-op when roles exist, removals are no-ops when
/// nothing is left), so receiving an event twice is harmless.
///
/// Outbox rows carry the WIRE contract (<see cref="TenantOutboxEventTypes"/> plus the schema-1
/// payload records in <see cref="TenantOutboxEventTypes"/>' namespace), not CLR domain-event names.
/// This transport therefore maps each wire name to the SAME integration event the in-process
/// publisher dispatches (<c>TenantEventPublisher</c>), and an unmapped wire name is a
/// retryable failure, never an acknowledged delivery: acknowledging an unknown event would drain
/// the safety net silently.
/// </summary>
public sealed class TenantOutboxTransport : ITenantOutboxTransport
{
    private static readonly ConcurrentDictionary<Type, MethodInfo> HandleMethods = new();

    private readonly IServiceProvider _services;
    private readonly ILogger<TenantOutboxTransport> _logger;

    public TenantOutboxTransport(IServiceProvider services, ILogger<TenantOutboxTransport> logger)
    {
        _services = services;
        _logger = logger;
    }

    public async Task<TenantOutboxDeliveryResult> DeliverAsync(TenantOutboxEnvelope envelope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        var (eventType, integrationEvent) = ResolveEvent(envelope.EventType, envelope.PayloadJson);
        if (eventType is null)
        {
            // Could be a typo or a rolling deploy where Tenant ships a new event type before
            // Integration knows it. Retry (bounded by MaxAttempts) rather than acknowledge.
            _logger.LogWarning("Unknown Tenant event type: {EventType}", envelope.EventType);
            return TenantOutboxDeliveryResult.RetryLater($"Unknown Tenant event type '{envelope.EventType}'");
        }

        if (integrationEvent is null)
        {
            _logger.LogError("Tenant event {EventType} has an unreadable payload.", envelope.EventType);
            return TenantOutboxDeliveryResult.Rejected("Failed to deserialize event payload");
        }

        var handlerType = typeof(ITenantIntegrationEventHandler<>).MakeGenericType(eventType);
        var handleMethod = HandleMethods.GetOrAdd(handlerType, t => t.GetMethod("HandleAsync")!);
        var handlers = _services.GetServices(handlerType).Where(h => h is not null).ToList();

        if (handlers.Count == 0)
        {
            _logger.LogError("No handlers registered for Tenant event {EventType}.", envelope.EventType);
            return TenantOutboxDeliveryResult.RetryLater($"No handlers registered for event {envelope.EventType}");
        }

        var failures = new List<string>();
        foreach (var handler in handlers)
        {
            try
            {
                await (Task)handleMethod.Invoke(handler, [integrationEvent, ct])!;
            }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                if (tie.InnerException is OperationCanceledException)
                    throw tie.InnerException;
                _logger.LogError(tie.InnerException, "Handler {Handler} failed for Tenant event {EventType}",
                    handler!.GetType().Name, envelope.EventType);
                failures.Add($"{handler.GetType().Name}: {tie.InnerException.Message}");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Handler {Handler} failed for Tenant event {EventType}",
                    handler!.GetType().Name, envelope.EventType);
                failures.Add($"{handler.GetType().Name}: {ex.Message}");
            }
        }

        if (failures.Count > 0)
        {
            var message = string.Join("; ", failures);
            return TenantOutboxDeliveryResult.RetryLater(message.Length > 500 ? message[..500] : message);
        }

        return TenantOutboxDeliveryResult.Accepted();
    }

    /// <summary>
    /// Maps one outbox wire event to the integration event type its handlers consume. Mirrors
    /// <c>TenantEventPublisher</c>: reactivation is an add (the member became active again),
    /// and each payload record is projected onto the integration record with the same fields.
    /// Returns (null, null) for an unknown wire name and (type, null) for an unreadable payload.
    /// </summary>
    private static (Type? EventType, object? Event) ResolveEvent(string eventType, string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(eventType))
            return (null, null);

        switch (eventType)
        {
            case TenantOutboxEventTypes.MemberAdded:
            case TenantOutboxEventTypes.MemberReactivated:
            {
                var payload = Deserialize<TenantMembershipEventPayload>(payloadJson);
                return (typeof(TenantMemberAdded), payload is null
                    ? null
                    : new TenantMemberAdded(payload.TenantId, payload.UserId, payload.IsOwner, payload.OccurredAt));
            }

            case TenantOutboxEventTypes.MemberRemoved:
            {
                var payload = Deserialize<TenantMembershipEventPayload>(payloadJson);
                return (typeof(TenantMemberRemoved), payload is null
                    ? null
                    : new TenantMemberRemoved(payload.TenantId, payload.UserId, payload.OccurredAt));
            }

            case TenantOutboxEventTypes.MemberOwnershipChanged:
            {
                var payload = Deserialize<TenantMembershipEventPayload>(payloadJson);
                return (typeof(TenantMemberOwnershipChanged), payload is null
                    ? null
                    : new TenantMemberOwnershipChanged(payload.TenantId, payload.UserId, payload.IsOwner, payload.OccurredAt));
            }

            case TenantOutboxEventTypes.TenantCreated:
            {
                var payload = Deserialize<TenantLifecycleEventPayload>(payloadJson);
                return (typeof(TenantCreated), payload is null
                    ? null
                    : new TenantCreated(payload.TenantId, payload.OccurredAt));
            }

            case TenantOutboxEventTypes.TenantStatusChanged:
            {
                var payload = Deserialize<TenantLifecycleEventPayload>(payloadJson);
                return (typeof(TenantStatusChanged), payload is null
                    ? null
                    : new TenantStatusChanged(payload.TenantId, payload.Status, payload.OccurredAt));
            }

            case TenantOutboxEventTypes.TenantDeleted:
            {
                var payload = Deserialize<TenantLifecycleEventPayload>(payloadJson);
                return (typeof(TenantDeleted), payload is null
                    ? null
                    : new TenantDeleted(payload.TenantId, payload.OccurredAt));
            }

            default:
                return (null, null);
        }
    }

    private static T? Deserialize<T>(string payloadJson) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(payloadJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
