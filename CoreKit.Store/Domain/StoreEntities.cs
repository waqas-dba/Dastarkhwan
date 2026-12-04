using CoreKit.Store.Contracts;

namespace CoreKit.Store.Domain;

/// <summary>
/// The tenant's one store (D-048): business identity shared by all of its branches.
/// Exactly one row per tenant — enforced by the UNIQUE(TenantId) index and the
/// advisory-locked creation path, never by convention.
/// </summary>
public sealed class Store
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public string Name { get; set; } = null!;
    /// <summary>Normalized public slug (lowercase, hyphenated). Globally unique: the
    /// public namespace is global even though ownership is per-tenant.</summary>
    public string Slug { get; set; } = null!;
    public string? DescriptionShort { get; set; }
    public string? DescriptionFull { get; set; }
    /// <summary>URL reference only — the platform has no file storage (D-048).</summary>
    public string? LogoUrl { get; set; }
    /// <summary>URL reference only — see <see cref="LogoUrl"/>.</summary>
    public string? CoverUrl { get; set; }
    /// <summary>Public contact phone. Not unique: the same number may serve as the
    /// owner's registration number, this store's number and several branches' numbers
    /// (owner's contact-number model, D-048).</summary>
    public string? Phone { get; set; }
    /// <summary>Public WhatsApp number; same non-uniqueness rule as <see cref="Phone"/>.</summary>
    public string? WhatsAppNumber { get; set; }
    public string? Email { get; set; }
    public string? WebsiteUrl { get; set; }
    public string DefaultCurrency { get; set; } = "PKR";
    public string DefaultLocale { get; set; } = "en-PK";
    public bool IsPublic { get; set; }
    public StoreStatus Status { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public Guid? CreatedBy { get; set; }
    public DateTime? UpdatedAtUtc { get; set; }
    public Guid? UpdatedBy { get; set; }
    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();
    public ICollection<StoreSlugAlias> SlugAliases { get; set; } = new List<StoreSlugAlias>();
}

/// <summary>
/// A slug the store used to own. Kept forever so links and printed QR codes issued
/// under the old slug keep resolving (the public surface that resolves them is ST-09);
/// the old slug stays unavailable to every other store via UNIQUE(OldSlug).
/// </summary>
public sealed class StoreSlugAlias
{
    public Guid Id { get; set; }
    public Guid StoreId { get; set; }
    public Store Store { get; set; } = null!;
    public string OldSlug { get; set; } = null!;
    public DateTime CreatedAtUtc { get; set; }
}

/// <summary>
/// Store audit entry, mirroring Subscription's audit shape. BranchId is carried from
/// the foundation so branch operations (ST-03 onward) audit into the same table
/// without a later migration; it stays null for store-level entries.
/// </summary>
public sealed class StoreAuditLog
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public Guid StoreId { get; set; }
    public Guid? BranchId { get; set; }
    public string Operation { get; set; } = null!;
    public string EntityType { get; set; } = null!;
    public string EntityId { get; set; } = null!;
    public Guid? ActorId { get; set; }
    public string? Reason { get; set; }
    public DateTime OccurredAtUtc { get; set; }
}
