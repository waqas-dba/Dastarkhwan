namespace CoreKit.Orders.Services;

/// <summary>Tunable Orders behaviour, bound from the "Orders" configuration
/// section (mirrors SubscriptionOptions).</summary>
public sealed class OrdersOptions
{
    public const string SectionName = "Orders";

    /// <summary>
    /// The shop-local timezone daily report buckets are counted in
    /// (D-146C). Orders are stored in UTC; a trading day is the local
    /// calendar day in this zone, so an order placed at 01:00 PKT counts
    /// on that PKT date, not the previous UTC date. Defaults to
    /// Asia/Karachi (the product's market, UTC+5, no DST).
    /// </summary>
    public string ReportingTimeZoneId { get; set; } = "Asia/Karachi";

    /// <summary>MVP-04: an order whose total item quantity reaches this is
    /// flagged "very large quantity — please check" (never refused).
    /// 0 or negative disables the quantity reason.</summary>
    public int SuspiciousQuantityThreshold { get; set; } = 50;

    /// <summary>MVP-04: an order whose total reaches this amount is
    /// flagged "very large total — please check" (never refused).
    /// 0 or negative disables the total reason.</summary>
    public decimal SuspiciousTotalThreshold { get; set; } = 20000m;
}
