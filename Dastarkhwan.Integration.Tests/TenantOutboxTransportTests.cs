using System.Text.Json;
using CoreKit.Tenant.Abstractions;
using CoreKit.Tenant.Events;
using CoreKit.Tenant.Outbox;
using Dastarkhwan.Integration.Membership;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// Regression pin for the tenant outbox transport: outbox rows carry the WIRE contract
/// (dotted event names plus schema-1 payload records), so the transport must map them to
/// the same integration events the in-process publisher dispatches. An unmapped wire name
/// must be retried, never acknowledged: acknowledging it drains the retry safety net.
/// </summary>
public sealed class TenantOutboxTransportTests
{
    private sealed class RecordingHandler<T> : ITenantIntegrationEventHandler<T>
        where T : ITenantIntegrationEvent
    {
        public List<T> Events { get; } = new();

        public Task HandleAsync(T integrationEvent, CancellationToken ct = default)
        {
            Events.Add(integrationEvent);
            return Task.CompletedTask;
        }
    }

    private static (TenantOutboxTransport Transport, RecordingHandler<TenantMemberAdded> Added)
        BuildTransport()
    {
        var added = new RecordingHandler<TenantMemberAdded>();
        var services = new ServiceCollection();
        services.AddSingleton<ITenantIntegrationEventHandler<TenantMemberAdded>>(added);
        var provider = services.BuildServiceProvider();
        return (new TenantOutboxTransport(provider, NullLogger<TenantOutboxTransport>.Instance), added);
    }

    private static TenantOutboxEnvelope Envelope(string eventType, object payload, DateTime occurredAt)
        => new(Guid.NewGuid(), Guid.NewGuid(), 1, eventType, TenantOutboxEventTypes.CurrentSchemaVersion,
            null, 1, JsonSerializer.Serialize(payload, payload.GetType()), occurredAt, 0);

    [Fact]
    public async Task Member_added_wire_event_reaches_the_integration_handler()
    {
        var (transport, added) = BuildTransport();
        var tenantId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var occurredAt = new DateTime(2027, 1, 5, 10, 0, 0, DateTimeKind.Utc);

        var result = await transport.DeliverAsync(
            Envelope(TenantOutboxEventTypes.MemberAdded,
                new TenantMembershipEventPayload(tenantId, userId, 2, IsOwner: true, IsActive: true, occurredAt),
                occurredAt),
            CancellationToken.None);

        Assert.Equal(TenantOutboxDeliveryOutcome.Accepted, result.Outcome);
        var handled = Assert.Single(added.Events);
        Assert.Equal(tenantId, handled.TenantId);
        Assert.Equal(userId, handled.UserId);
        Assert.True(handled.IsOwner);
        Assert.Equal(occurredAt, handled.OccurredAt);
    }

    [Fact]
    public async Task Unknown_wire_event_is_retried_not_acknowledged()
    {
        var (transport, added) = BuildTransport();

        var result = await transport.DeliverAsync(
            Envelope("tenant.member.some_future_event", new { TenantId = Guid.NewGuid() }, DateTime.UtcNow),
            CancellationToken.None);

        Assert.Equal(TenantOutboxDeliveryOutcome.RetryLater, result.Outcome);
        Assert.Empty(added.Events);
    }

    [Fact]
    public async Task Unreadable_payload_is_rejected()
    {
        var (transport, _) = BuildTransport();
        var envelope = new TenantOutboxEnvelope(
            Guid.NewGuid(), Guid.NewGuid(), 1, TenantOutboxEventTypes.MemberAdded,
            TenantOutboxEventTypes.CurrentSchemaVersion, null, null, "{not-json", DateTime.UtcNow, 0);

        var result = await transport.DeliverAsync(envelope, CancellationToken.None);

        Assert.Equal(TenantOutboxDeliveryOutcome.Rejected, result.Outcome);
    }
}
