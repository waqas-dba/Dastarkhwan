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
/// </summary>
public sealed class TenantOutboxTransport : ITenantOutboxTransport
{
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

        try
        {
            switch (envelope.EventType)
            {
                case TenantOutboxEventTypes.TenantCreated:
                {
                    var p = Read<TenantLifecycleEventPayload>(envelope);
                    if (p is null) return Unreadable(envelope);
                    return await RunAsync(new TenantCreated(p.TenantId, p.OccurredAt), envelope, ct);
                }
                case TenantOutboxEventTypes.TenantDeleted:
                {
                    var p = Read<TenantLifecycleEventPayload>(envelope);
                    if (p is null) return Unreadable(envelope);
                    return await RunAsync(new TenantDeleted(p.TenantId, p.OccurredAt), envelope, ct);
                }
                case TenantOutboxEventTypes.MemberRemoved:
                {
                    var p = Read<TenantMembershipEventPayload>(envelope);
                    if (p is null) return Unreadable(envelope);
                    return await RunAsync(new TenantMemberRemoved(p.TenantId, p.UserId, p.OccurredAt), envelope, ct);
                }
                case TenantOutboxEventTypes.MemberAdded:
                case TenantOutboxEventTypes.MemberReactivated:
                {
                    var p = Read<TenantMembershipEventPayload>(envelope);
                    if (p is null) return Unreadable(envelope);
                    return p.IsActive
                        ? await RunAsync(new TenantMemberAdded(p.TenantId, p.UserId, p.IsOwner, p.OccurredAt), envelope, ct)
                        : await RunAsync(new TenantMemberRemoved(p.TenantId, p.UserId, p.OccurredAt), envelope, ct);
                }
                case TenantOutboxEventTypes.MemberOwnershipChanged:
                {
                    var p = Read<TenantMembershipEventPayload>(envelope);
                    if (p is null) return Unreadable(envelope);
                    return await RunAsync(
                        new TenantMemberOwnershipChanged(p.TenantId, p.UserId, p.IsOwner, p.OccurredAt), envelope, ct);
                }
                case TenantOutboxEventTypes.TenantStatusChanged:
                {
                    var p = Read<TenantLifecycleEventPayload>(envelope);
                    if (p is null || string.IsNullOrWhiteSpace(p.Status))
                        return Unreadable(envelope);
                    return await RunAsync(new TenantStatusChanged(p.TenantId, p.Status, p.OccurredAt), envelope, ct);
                }

                default:
                    // An unknown type must not dead-letter (that would block every later event of the
                    // shop). Log it loudly and move on.
                    _logger.LogWarning(
                        "Tenant outbox event {EventId} has unknown type '{EventType}' and was skipped.",
                        envelope.EventId, envelope.EventType);
                    return TenantOutboxDeliveryResult.Accepted();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Tenant outbox event {EventId} ({EventType}) failed.", envelope.EventId, envelope.EventType);
            var message = $"{ex.GetType().Name}: {ex.Message}";
            return TenantOutboxDeliveryResult.RetryLater(message.Length > 500 ? message[..500] : message);
        }
    }

    private async Task<TenantOutboxDeliveryResult> RunAsync<TEvent>(
        TEvent integrationEvent, TenantOutboxEnvelope envelope, CancellationToken ct)
        where TEvent : ITenantIntegrationEvent
    {
        var failures = new List<string>();

        foreach (var handler in _services.GetServices<ITenantIntegrationEventHandler<TEvent>>())
        {
            try
            {
                await handler.HandleAsync(integrationEvent, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Handler {Handler} failed for tenant outbox event {EventId} ({EventType}).",
                    handler.GetType().Name, envelope.EventId, envelope.EventType);
                failures.Add($"{handler.GetType().Name}: {ex.Message}");
            }
        }

        if (failures.Count == 0)
            return TenantOutboxDeliveryResult.Accepted();

        var text = string.Join("; ", failures);
        return TenantOutboxDeliveryResult.RetryLater(text.Length > 500 ? text[..500] : text);
    }

    private static T? Read<T>(TenantOutboxEnvelope envelope) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(envelope.PayloadJson);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private TenantOutboxDeliveryResult Unreadable(TenantOutboxEnvelope envelope)
    {
        _logger.LogError(
            "Tenant outbox event {EventId} ({EventType}) has an unreadable payload.", envelope.EventId, envelope.EventType);
        return TenantOutboxDeliveryResult.Rejected("Failed to deserialize the event payload.");
    }
}
