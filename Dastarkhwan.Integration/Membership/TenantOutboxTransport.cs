using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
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
/// Event types are resolved by reflection against CoreKit.Tenant.Events so adding a new
/// tenant event type never requires editing this transport — matching the pattern used by
/// IdentityOutboxTransport for Identity events.
/// </summary>
public sealed partial class TenantOutboxTransport : ITenantOutboxTransport
{
    private static readonly ConcurrentDictionary<string, Type?> EventTypes = new();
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

        var eventType = ResolveEventType(envelope.EventType);
        if (eventType is null)
        {
            _logger.LogWarning("Unknown Tenant event type: {EventType}", envelope.EventType);
            return TenantOutboxDeliveryResult.Accepted();
        }

        object? integrationEvent;
        try
        {
            integrationEvent = JsonSerializer.Deserialize(envelope.PayloadJson, eventType);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Tenant event {EventType} has an unreadable payload.", envelope.EventType);
            return TenantOutboxDeliveryResult.Rejected("Failed to deserialize event payload");
        }

        if (integrationEvent is null)
            return TenantOutboxDeliveryResult.Rejected("Failed to deserialize event payload");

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

    private static Type? ResolveEventType(string eventType)
    {
        if (string.IsNullOrWhiteSpace(eventType) || !SafeTypeName().IsMatch(eventType))
            return null;

        return EventTypes.GetOrAdd(eventType,
            name => Type.GetType($"CoreKit.Tenant.Events.{name}, CoreKit.Tenant"));
    }

    [GeneratedRegex("^[A-Za-z0-9_]{1,100}$")]
    private static partial Regex SafeTypeName();
}
