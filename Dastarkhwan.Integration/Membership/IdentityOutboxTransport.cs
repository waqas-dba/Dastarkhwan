using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Outbox;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Dastarkhwan.Integration.Membership;

/// <summary>
/// Delivers identity outbox messages to <see cref="IIdentityEventHandler{TEvent}"/> implementations.
/// Delivery is at-least-once: if any handler fails the message is retried and handlers that already
/// succeeded run again, so every handler MUST be idempotent. All handlers are still attempted on each pass
/// so one failing handler cannot starve the others.
/// </summary>
public sealed partial class IdentityOutboxTransport : IIdentityOutboxTransport
{
    [GeneratedRegex("^[A-Za-z0-9_]{1,100}$")]
    private static partial Regex SafeTypeName();

    private static readonly ConcurrentDictionary<string, Type?> EventTypes = new();
    private static readonly ConcurrentDictionary<Type, MethodInfo> HandleMethods = new();

    private readonly IServiceProvider _services;
    private readonly ILogger<IdentityOutboxTransport> _logger;

    public IdentityOutboxTransport(IServiceProvider services, ILogger<IdentityOutboxTransport> logger)
    {
        _services = services;
        _logger = logger;
    }

    public async Task<IdentityOutboxDeliveryResult> DeliverAsync(IdentityOutboxEnvelope envelope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);

        var eventType = ResolveEventType(envelope.EventType);
        if (eventType is null)
        {
            _logger.LogWarning("Unknown Identity event type: {EventType}", envelope.EventType);
            return IdentityOutboxDeliveryResult.Rejected($"Unknown event type: {envelope.EventType}");
        }

        object? integrationEvent;
        try
        {
            integrationEvent = JsonSerializer.Deserialize(envelope.PayloadJson, eventType);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Identity event {EventType} has an unreadable payload.", envelope.EventType);
            return IdentityOutboxDeliveryResult.Rejected("Failed to deserialize event payload");
        }

        if (integrationEvent is null)
            return IdentityOutboxDeliveryResult.Rejected("Failed to deserialize event payload");

        var handlerType = typeof(IIdentityEventHandler<>).MakeGenericType(eventType);
        var handleMethod = HandleMethods.GetOrAdd(handlerType, t => t.GetMethod("HandleAsync")!);
        var handlers = _services.GetServices(handlerType).Where(h => h is not null).ToList();

        if (handlers.Count == 0)
        {
            // Retry with backoff rather than terminally dropping immediately so rolling deploys or
            // delayed handler registration do not permanently discard valid events on attempt 1.
            _logger.LogError("No handlers registered for Identity event {EventType}.", envelope.EventType);
            return IdentityOutboxDeliveryResult.RetryLater($"No handlers registered for event {envelope.EventType}");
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
                _logger.LogError(tie.InnerException, "Handler {Handler} failed for Identity event {EventType}",
                    handler!.GetType().Name, envelope.EventType);
                failures.Add($"{handler.GetType().Name}: {tie.InnerException.Message}");
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Handler {Handler} failed for Identity event {EventType}",
                    handler!.GetType().Name, envelope.EventType);
                failures.Add($"{handler.GetType().Name}: {ex.Message}");
            }
        }

        if (failures.Count > 0)
        {
            var message = string.Join("; ", failures);
            return IdentityOutboxDeliveryResult.RetryLater(message.Length > 500 ? message[..500] : message);
        }

        return IdentityOutboxDeliveryResult.Accepted();
    }

    private static Type? ResolveEventType(string eventType)
    {
        if (string.IsNullOrWhiteSpace(eventType) || !SafeTypeName().IsMatch(eventType))
            return null;

        return EventTypes.GetOrAdd(eventType,
            name => Type.GetType($"CoreKit.Identity.Contracts.{name}, CoreKit.Identity.Contracts"));
    }
}
