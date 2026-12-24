using System.Diagnostics;
using CoreKit.Identity.Entities;
using CoreKit.Identity.Contracts;
using CoreKit.Identity.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System.Text.Json;

namespace CoreKit.Identity.Outbox;

public sealed class IdentityOutboxPublisher : IIdentityEventPublisher
{
    private readonly IdentityDbContext _db;
    private readonly ILogger<IdentityOutboxPublisher> _logger;
    private readonly TimeProvider _time;

    public IdentityOutboxPublisher(
        IdentityDbContext db,
        ILogger<IdentityOutboxPublisher> logger,
        TimeProvider? time = null)
    {
        _db = db;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task PublishAsync<TEvent>(TEvent integrationEvent, CancellationToken ct = default)
        where TEvent : IIdentityIntegrationEvent
    {
        var eventType = typeof(TEvent).Name;
        var payloadJson = JsonSerializer.Serialize(integrationEvent);
        var occurredAt = integrationEvent.OccurredAt;
        var now = _time.GetUtcNow().UtcDateTime;

        var message = new IdentityOutboxMessage
        {
            EventId = Guid.NewGuid(),
            EventType = eventType,
            SchemaVersion = 1,
            SubjectUserId = GetSubjectUserId(integrationEvent),
            PayloadJson = payloadJson,
            OccurredAt = occurredAt,
            CreatedAt = now,
            NextAttemptAt = now,
        };

        _db.OutboxMessages.Add(message);
        var stopwatch = Stopwatch.StartNew();
        await _db.SaveChangesAsync(ct);
        stopwatch.Stop();

        _logger.LogInformation(
            "[OUTBOX] Message persisted | MessageId={MessageId} | Type={Type} | SubjectUserId={SubjectUserId} | DurationMs={DurationMs}",
            message.EventId, eventType, message.SubjectUserId, stopwatch.ElapsedMilliseconds);
    }

    private static Guid? GetSubjectUserId(IIdentityIntegrationEvent evt)
    {
        var prop = evt.GetType().GetProperty("UserId");
        if (prop != null && prop.PropertyType == typeof(Guid))
            return (Guid?)prop.GetValue(evt);
        return null;
    }
}
