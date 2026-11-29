namespace CoreKit.Access.Entities;

public sealed class AccessCacheInvalidation
{
    public Guid Id { get; set; }
    public string ScopeType { get; set; } = null!;
    public Guid ScopeId { get; set; }
    public Guid? UserId { get; set; }
    public DateTime OccurredAt { get; set; }
}
