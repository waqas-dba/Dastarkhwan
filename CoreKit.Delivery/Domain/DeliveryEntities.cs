using CoreKit.Delivery.Contracts;

namespace CoreKit.Delivery.Domain;

/// <summary>One branch's delivery settings (enabled, flat fee, radius XOR
/// polygon area). Exactly one row per (tenant, branch); created lazily by
/// the first settings write (absent row = disabled defaults).</summary>
public sealed class BranchDeliverySettings
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid BranchId { get; set; }
    public bool Enabled { get; set; }
    public decimal FeeAmount { get; set; }
    public decimal? RadiusKm { get; set; }
    public string AreaType { get; set; } = DeliveryAreaTypes.Radius;
    public string? PolygonJson { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>The delivery fulfilment job for one Delivery order. Created
/// AwaitingDispatch at placement so rider assignment before Ready works.
/// Dispatched/Delivered stamps mirror the latest history moves (the
/// former Orders detail projection), maintained in the same save.</summary>
public sealed class DeliveryJob
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid OrderId { get; set; }
    public Guid BranchId { get; set; }
    public DeliveryStatus Status { get; set; } = DeliveryStatus.AwaitingDispatch;
    public Guid? AssignedRiderUserId { get; set; }
    public DateTime? AssignedRiderAtUtc { get; set; }
    public Guid? AssignedRiderByUserId { get; set; }
    public DateTime? DispatchedAtUtc { get; set; }
    public DateTime? DeliveredAtUtc { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    /// <summary>D-08: voided by order cancellation/rejection. Terminal
    /// presentation; rider cleared at void time.</summary>
    public bool IsVoid { get; set; }
    public DateTime? VoidedAtUtc { get; set; }
    public ICollection<DeliveryHistory> History { get; set; } = new List<DeliveryHistory>();
    public ICollection<DeliveryAssignmentHistory> AssignmentHistory { get; set; } = new List<DeliveryAssignmentHistory>();
}

/// <summary>Append-only delivery transition history (actor/time/reason).</summary>
public sealed class DeliveryHistory
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid JobId { get; set; }
    public Guid OrderId { get; set; }
    public DeliveryStatus? FromStatus { get; set; }
    public DeliveryStatus ToStatus { get; set; }
    public string? Reason { get; set; }
    public Guid? ActorUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DeliveryJob Job { get; set; } = null!;
}

/// <summary>Delivery audit entry, mirroring Store's audit shape.</summary>
public sealed class DeliveryAuditLog
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid? BranchId { get; set; }
    public string Operation { get; set; } = null!;
    public string EntityType { get; set; } = null!;
    public string EntityId { get; set; } = null!;
    public Guid? ActorId { get; set; }
    public string? Reason { get; set; }
    public DateTime OccurredAtUtc { get; set; }
}

/// <summary>Append-only rider-assignment history (D-02).</summary>
public sealed class DeliveryAssignmentHistory
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid JobId { get; set; }
    public Guid OrderId { get; set; }
    public Guid? RiderUserId { get; set; }
    public Guid? PreviousRiderUserId { get; set; }
    public Guid? AssignedByUserId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DeliveryJob Job { get; set; } = null!;
}

/// <summary>One named delivery area (zone) of a branch — a branch may have
/// many. Polygon zones store the [lat,lng] ring as JSON (the existing
/// representation); circle zones store RadiusKm measured from the branch
/// pin (the former single radius area migrated into this shape).
/// IsLegacyOrigin marks the zone backfilled from the former single
/// radius/polygon setting. Orders snapshot zone id+name by value — no FK
/// from orders, so deleting a zone never touches order history.</summary>
public sealed class DeliveryZone
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid BranchId { get; set; }
    public string Name { get; set; } = null!;
    public string ShapeType { get; set; } = DeliveryZoneShapeTypes.Polygon;
    public string? PolygonJson { get; set; }
    public decimal? RadiusKm { get; set; }
    public bool IsActive { get; set; } = true;
    public bool IsLegacyOrigin { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}
