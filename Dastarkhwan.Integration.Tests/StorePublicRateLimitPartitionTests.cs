using Dastarkhwan.Integration.Endpoints;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// FQA-018 behavioural tests for the store.public partition decision
/// (StoreEndpointExtensions.ResolveStorePublicPartition — public pure
/// helper because Dastarkhwan.Integration has no InternalsVisibleTo
/// grant). The old generous partition was 60/min per IP shared across
/// ALL stores/routes, so ~15-20 storefront loads/min from one
/// carrier-NAT IP 429'd every shop; it is now 300/min keyed by
/// store+IP (slug, or Host on the host-resolved custom-domain
/// routes), with IP-only fallback for storeless routes and malformed
/// identities. The order-credential (30/min/IP) and table-QR
/// (120/min/IP) partitions must be exactly as before.
/// </summary>
public sealed class StorePublicRateLimitPartitionTests
{
    private const string Ip = "203.0.113.7";
    private const string OtherIp = "198.51.100.9";

    private static (string Key, int Limit) Partition(string? path, string? host = null, string ip = Ip)
        => StoreEndpointExtensions.ResolveStorePublicPartition(path, host, ip);

    [Fact]
    public void Two_stores_from_the_same_ip_get_separate_generous_buckets()
    {
        var a = Partition("/s/burger-house/menu");
        var b = Partition("/s/pizza-point/menu");

        Assert.NotEqual(a.Key, b.Key);
        Assert.Equal(300, a.Limit);
        Assert.Equal(300, b.Limit);
        Assert.Contains("burger-house", a.Key, StringComparison.Ordinal);
        Assert.Contains(Ip, a.Key, StringComparison.Ordinal);
    }

    [Fact]
    public void Same_store_and_ip_share_one_bucket_across_its_routes()
    {
        // Profile, branches, menu, policies and both placement routes
        // are one shop's fan-out — one bucket, so the limit is a real
        // per-store ceiling and not per-route multiplication.
        var key = Partition("/s/burger-house").Key;
        Assert.Equal(key, Partition("/s/burger-house/branches").Key);
        Assert.Equal(key, Partition("/s/burger-house/menu").Key);
        Assert.Equal(key, Partition("/s/burger-house/branches/main/menu").Key);
        Assert.Equal(key, Partition("/s/burger-house/policies/terms").Key);
        Assert.Equal(key, Partition("/s/burger-house/orders").Key);
        Assert.Equal(key, Partition("/s/burger-house/branches/main/orders").Key);
    }

    [Fact]
    public void Same_store_from_a_different_ip_gets_its_own_bucket()
        => Assert.NotEqual(
            Partition("/s/burger-house/menu").Key,
            Partition("/s/burger-house/menu", ip: OtherIp).Key);

    [Fact]
    public void Slug_case_variants_cannot_reset_the_bucket()
    {
        // Routing is case-insensitive: /S/BURGER-House/Menu reaches the
        // same handler and must draw from the same bucket.
        Assert.Equal(
            Partition("/s/burger-house/menu").Key,
            Partition("/S/BURGER-House/Menu").Key);
    }

    [Theory]
    [InlineData("/s/bad_slug/menu")]        // underscore: not minted shape
    [InlineData("/s/bad.slug/menu")]        // dot
    [InlineData("/s/bad%20slug/menu")]      // escape garbage
    [InlineData("/s/café/menu")]            // unicode
    public void Malformed_slug_falls_back_to_the_ip_only_bucket(string path)
        => Assert.Equal(Partition("/subscription/plans").Key, Partition(path).Key);

    [Fact]
    public void Overlong_slug_falls_back_but_an_80_char_slug_is_keyed()
    {
        var ipOnly = Partition("/subscription/plans").Key;
        Assert.Equal(ipOnly, Partition($"/s/{new string('a', 81)}/menu").Key);
        Assert.NotEqual(ipOnly, Partition($"/s/{new string('a', 80)}/menu").Key);
    }

    [Fact]
    public void Host_resolved_routes_key_by_normalised_host_and_ip()
    {
        var a = Partition("/domains/current/storefront", host: "Shop.Example.COM:443");
        var b = Partition("/domains/current", host: "shop.example.com");
        var trailingDot = Partition("/domains/current/storefront", host: "shop.example.com.");
        var otherShop = Partition("/domains/current/storefront", host: "other.example.com");
        var otherIp = Partition("/domains/current/storefront", host: "shop.example.com", ip: OtherIp);

        Assert.Equal(300, a.Limit);
        Assert.Contains("shop.example.com", a.Key, StringComparison.Ordinal);
        // Case, port and trailing dot are the same host — same bucket,
        // shared between /domains/current and its storefront profile.
        Assert.Equal(a.Key, b.Key);
        Assert.Equal(a.Key, trailingDot.Key);
        Assert.NotEqual(a.Key, otherShop.Key);
        Assert.NotEqual(a.Key, otherIp.Key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bad_host.example.com")]                    // underscore
    [InlineData("shop.example.com:notaport")]               // bad port
    [InlineData("-shop.example.com")]                       // leading-hyphen label
    [InlineData("shop..example.com")]                       // empty label
    [InlineData("[::1]:8080")]                              // IPv6 literal
    public void Malformed_host_falls_back_to_the_ip_only_bucket(string? host)
        => Assert.Equal(
            Partition("/subscription/plans").Key,
            Partition("/domains/current/storefront", host: host).Key);

    [Fact]
    public void Overlong_host_falls_back_to_the_ip_only_bucket()
    {
        var host = string.Join(".", Enumerable.Repeat(new string('a', 63), 5)) + ".com"; // >253
        Assert.Equal(
            Partition("/subscription/plans").Key,
            Partition("/domains/current", host: host).Key);
    }

    [Theory]
    [InlineData("/subscription/plans")]                     // anonymous plans: no store
    [InlineData("/qr/some-token-value")]                    // store/branch QR resolve
    [InlineData("/domains/resolve")]                        // host rides the query, not the header
    public void Storeless_routes_stay_ip_only_at_the_generous_limit(string path)
    {
        var partition = Partition(path, host: "shop.example.com");
        Assert.Equal($"store-public:ip:{Ip}", partition.Key);
        Assert.Equal(300, partition.Limit);
    }

    [Theory]
    [InlineData("/s/burger-house/orders/DK-main-1/status")]
    [InlineData("/s/burger-house/orders/DK-main-1/receipt")]
    [InlineData("/s/burger-house/orders/DK-main-1/cancel")]
    [InlineData("/s/burger-house/orders/DK-main-1/whatsapp-link")]
    [InlineData("/S/BURGER-HOUSE/ORDERS/DK-main-1/STATUS")] // capitalisation cannot slip partitions
    public void Order_credential_routes_keep_the_unchanged_30_per_ip_partition(string path)
    {
        var partition = Partition(path);
        Assert.Equal(30, partition.Limit);
        Assert.Equal($"store-public:order-access:ip:{Ip}", partition.Key);
    }

    [Fact]
    public void Credential_bucket_cannot_be_rotated_by_changing_the_slug()
        => Assert.Equal(
            Partition("/s/burger-house/orders/DK-main-1/status").Key,
            Partition("/s/any-other-shop/orders/DK-main-1/status").Key);

    [Theory]
    [InlineData("/qr/table/validate")]
    [InlineData("/qr/table/menu")]
    [InlineData("/qr/table/policy")]
    [InlineData("/QR/TABLE/VALIDATE")]
    public void Table_qr_routes_keep_the_unchanged_120_per_ip_partition(string path)
    {
        var partition = Partition(path);
        Assert.Equal(120, partition.Limit);
        Assert.Equal($"store-public:qr:ip:{Ip}", partition.Key);
    }

    [Fact]
    public void Qr_table_prefix_is_segment_exact()
    {
        // /qr/tableXYZ is a store/branch QR token that happens to start
        // with "table" — generous IP bucket, not the strict partition.
        var partition = Partition("/qr/tableXYZ");
        Assert.Equal($"store-public:ip:{Ip}", partition.Key);
        Assert.Equal(300, partition.Limit);
    }
}
