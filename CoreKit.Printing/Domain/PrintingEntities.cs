namespace CoreKit.Printing.Domain;

/// <summary>One branch's print policy (D-173, extracted from the
/// Store branch columns of D-172). Exactly one row per (tenant,
/// branch), created lazily by the first settings write or the
/// extraction backfill; absent row = defaults (receipt/kitchen
/// enabled, logo on, no footer). BranchId is a plain value validated
/// through the branch-facts port at write time (no cross-schema FK).</summary>
public sealed class BranchPrintSettings
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid BranchId { get; set; }
    public bool ReceiptPrintingEnabled { get; set; } = true;
    public bool KitchenPrintingEnabled { get; set; } = true;
    public bool ShowLogoOnReceipt { get; set; } = true;
    public string? ReceiptFooterText { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
}

/// <summary>Printing audit entry, mirroring the Delivery/Store audit
/// shape. Preserves the D-172 settings-update audit behaviour
/// (operation branch.print_settings_updated, one row per actual
/// change) now that the policy lives in this module. Individual
/// prints are never audited — printing is presentation, and no
/// print-event record exists.</summary>
public sealed class PrintingAuditLog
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
