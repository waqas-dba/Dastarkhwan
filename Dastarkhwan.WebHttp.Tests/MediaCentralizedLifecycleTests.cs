using System.Net;
using Dastarkhwan.Web.Media;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace Dastarkhwan.WebHttp.Tests;

/// <summary>
/// Media lifecycle Phase A+D (centralized naming/metadata, global
/// quota, separation, serving): focused unit coverage for the
/// display-name generator, ".meta.json" sidecar, quota reservation
/// coordinator, weak ETag comparison, bracketed-IPv6 SSRF edge and
/// storage delete/stat behaviour. Written under the owner gate
/// (no test execution in that program) — run with the suite.
/// </summary>
public sealed class MediaCentralizedLifecycleTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), $"dastarkhwan-media-central-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private LocalFileStorage CreateStorage()
        => new(Options.Create(new MediaOptions { StoragePath = _root }),
            new TestHostEnvironment(_root));

    // ---- slug / filename generation --------------------------------

    [Theory]
    [InlineData("Karachi Biryani House!", "karachi-biryani-house")]
    [InlineData("Café Münchën", "cafe-munchen")]
    [InlineData("  --Spicy__Wings--  ", "spicy-wings")]
    [InlineData("!!!", "")]
    [InlineData(null, "")]
    public void Slugify_is_lowercase_ascii_hyphen(string? input, string expected)
        => Assert.Equal(expected, MediaFileNameGenerator.Slugify(input, 40));

    [Fact]
    public void Slug_is_capped_at_40_without_trailing_hyphen()
    {
        var slug = MediaFileNameGenerator.TenantSlug(
            new string('a', 39) + " bbbb", null);
        Assert.True(slug.Length <= 40);
        Assert.False(slug.EndsWith('-'));
    }

    [Fact]
    public void Tenant_slug_prefers_store_slug_then_tenant_name_then_shop()
    {
        Assert.Equal("my-shop", MediaFileNameGenerator.TenantSlug("my-shop", "Other Name"));
        Assert.Equal("other-name", MediaFileNameGenerator.TenantSlug(null, "Other Name"));
        Assert.Equal("other-name", MediaFileNameGenerator.TenantSlug("!!!", "Other Name"));
        Assert.Equal("shop", MediaFileNameGenerator.TenantSlug(null, null));
    }

    [Fact]
    public void Display_name_shape_is_slug_purpose_descriptive_suffix_ext()
    {
        var name = MediaFileNameGenerator.BuildDisplayName(
            "karachi-biryani", "product", "Chicken Biryani!", ".jpg",
            DateTime.UtcNow, "a1b2c3");
        Assert.Equal("karachi-biryani-product-chicken-biryani-a1b2c3.jpg", name);
    }

    [Fact]
    public void Descriptive_purposes_map_from_stored_purposes()
    {
        Assert.Equal("logo", MediaFileNameGenerator.DescriptivePurposeOf("store-logo"));
        Assert.Equal("cover", MediaFileNameGenerator.DescriptivePurposeOf("store-cover"));
        Assert.Equal("product", MediaFileNameGenerator.DescriptivePurposeOf("menu-item"));
        Assert.Equal("deal", MediaFileNameGenerator.DescriptivePurposeOf("menu-item", "deal"));
        Assert.Equal("payment-proof",
            MediaFileNameGenerator.DescriptivePurposeOf("payment-proof"));
    }

    [Fact]
    public void Payment_proof_default_name_carries_date_only()
    {
        var name = MediaFileNameGenerator.BuildDisplayName(
            "my-shop", "payment-proof", null, ".pdf",
            new DateTime(2026, 12, 31, 0, 0, 0, DateTimeKind.Utc), "abc123");
        Assert.Equal("my-shop-payment-proof-receipt-2026-12-31-abc123.pdf", name);
    }

    [Fact]
    public void Unique_display_name_never_collides_with_existing()
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < 50; i++)
        {
            var name = MediaFileNameGenerator.BuildUniqueDisplayName(
                "my-shop", "product", "Biryani", ".jpg", DateTime.UtcNow, existing);
            Assert.True(existing.Add(name), $"collision: {name}");
        }
    }

    [Fact]
    public void Legacy_fallback_name_is_tenant_prefixed_and_stable()
    {
        var stem = Guid.NewGuid().ToString("N");
        var name = MediaFileNameGenerator.FallbackDisplayName(
            "my-shop", "menu-item", stem + ".png");
        Assert.StartsWith("my-shop-product-saved-photo-", name);
        Assert.EndsWith(".png", name);
        Assert.Equal(name, MediaFileNameGenerator.FallbackDisplayName(
            "my-shop", "menu-item", stem + ".png"));
    }

    // ---- rename prefix lock -----------------------------------------

    [Fact]
    public void Rename_locks_tenant_prefix_purpose_and_extension()
    {
        var renamed = MediaFileNameGenerator.BuildRenamedDisplayName(
            "my-shop", "product", "my-shop-product-old-name-a1b2c3.jpg",
            "other-shop-product-new-name-a1b2c3.jpg", ".jpg");
        Assert.NotNull(renamed);
        Assert.StartsWith("my-shop-product-", renamed);
        Assert.EndsWith(".jpg", renamed);
        Assert.False(renamed!.StartsWith("other-shop", StringComparison.Ordinal));
    }

    [Fact]
    public void Rename_accepts_plain_descriptive_words()
    {
        var renamed = MediaFileNameGenerator.BuildRenamedDisplayName(
            "my-shop", "deal", "my-shop-deal-old-a1b2c3.webp",
            "Family Feast", ".webp");
        Assert.Equal("my-shop-deal-family-feast-a1b2c3.webp", renamed);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("!!!")]
    [InlineData("new-name.png")] // extension mismatch vs .jpg physical
    public void Rename_refuses_unusable_names(string requested)
        => Assert.Null(MediaFileNameGenerator.BuildRenamedDisplayName(
            "my-shop", "product", "my-shop-product-old-a1b2c3.jpg",
            requested, ".jpg"));

    // ---- metadata sidecar -------------------------------------------

    [Fact]
    public async Task Metadata_sidecar_roundtrips_and_deletes_with_file()
    {
        var storage = CreateStorage();
        var scope = Guid.NewGuid().ToString("N");
        var key = $"{scope}/{Guid.NewGuid():N}.jpg";
        var meta = new MediaFileMetadata(
            "my-shop-product-biryani-a1b2c3.jpg", "product", 700, 500,
            new DateTime(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc));
        await storage.SaveAsync(key, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 },
            "menu-item", meta);

        var read = await storage.ReadMetadataAsync(key);
        Assert.Equal(meta, read);
        Assert.True(File.Exists(Path.Combine(_root, key + ".meta.json")));

        // Rename leg: atomic replace, physical key unchanged.
        var renamed = meta with { DisplayName = "my-shop-product-new-a1b2c3.jpg" };
        await storage.WriteMetadataAsync(key, renamed);
        Assert.Equal(renamed, await storage.ReadMetadataAsync(key));
        Assert.True(await storage.ExistsAsync(key));

        var result = await storage.DeleteWithResultAsync(key);
        Assert.True(result.FullyRemoved);
        Assert.False(File.Exists(Path.Combine(_root, key)));
        Assert.False(File.Exists(Path.Combine(_root, key + ".purpose")));
        Assert.False(File.Exists(Path.Combine(_root, key + ".meta.json")));
        // Idempotent retry still reports fully removed.
        Assert.True((await storage.DeleteWithResultAsync(key)).FullyRemoved);
    }

    [Fact]
    public async Task Missing_or_malformed_metadata_reads_as_legacy()
    {
        var storage = CreateStorage();
        var scope = Guid.NewGuid().ToString("N");
        var key = $"{scope}/{Guid.NewGuid():N}.png";
        await storage.SaveAsync(key,
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A },
            "menu-item");
        Assert.Null(await storage.ReadMetadataAsync(key));

        await File.WriteAllTextAsync(
            Path.Combine(_root, key + ".meta.json"), "{not json");
        Assert.Null(await storage.ReadMetadataAsync(key));

        await File.WriteAllTextAsync(
            Path.Combine(_root, key + ".meta.json"),
            """{"displayName":"x.jpg","descriptivePurpose":"bogus","width":1,"height":1,"uploadedAtUtc":"2026-12-31T00:00:00Z"}""");
        Assert.Null(await storage.ReadMetadataAsync(key));

        // Listing still works and carries no metadata (fallback name
        // is computed by the endpoint).
        var files = await storage.ListTenantFilesAsync(scope);
        Assert.NotNull(files);
        Assert.Single(files!);
        Assert.Null(files![0].Metadata);
    }

    [Theory]
    [InlineData("my-shop-product-biryani-a1b2c3.jpg", true)]
    [InlineData("my-shop-payment-proof-receipt-2026-12-31-abc123.pdf", true)]
    [InlineData("\"evil.jpg\"", false)]                 // quote / header injection
    [InlineData("evil.jpg\r\nX-Injected: 1", false)]     // CR/LF
    [InlineData("../evil.jpg", false)]                    // path separator
    [InlineData("My-Shop-Product-Biryani.jpg", false)]    // not generator shape
    [InlineData("my--shop-product.jpg", false)]           // double hyphen
    [InlineData("my-shop-product-biryani.exe", false)]    // foreign extension
    [InlineData("my-shop-product-biryani", false)]        // no extension
    [InlineData("café-product-biryani.jpg", false)]       // non-ASCII
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Safe_display_name_is_exact_generator_shape(string? name, bool expected)
        => Assert.Equal(expected, MediaFileNameGenerator.IsSafeDisplayName(name));

    [Fact]
    public void Tampered_sidecar_name_reads_as_legacy_and_prefix_is_not_trusted()
    {
        // Unsafe name in the sidecar JSON: whole sidecar reads as
        // legacy (null), so no reader can emit it (review M4).
        var tampered = System.Text.Encoding.UTF8.GetBytes(
            "{\"displayName\":\"x.jpg\\r\\nX-Injected: 1\"," +
            "\"descriptivePurpose\":\"product\",\"width\":1,\"height\":1," +
            "\"uploadedAtUtc\":\"2026-12-31T00:00:00Z\"}");
        Assert.Null(MediaFileMetadata.TryParse(tampered));

        // Safe-shaped with a previous slug (shop slug changed
        // since upload): the existing name is preserved — the
        // file is already in this tenant's own directory and the
        // name is display text only. Purpose segment, extension
        // and suffix shape must still cohere (below).
        var foreign = new MediaFileMetadata(
            "other-shop-product-biryani-a1b2c3.jpg", "product", 1, 1,
            DateTime.UtcNow);
        var stem = Guid.NewGuid().ToString("N");
        var shown = MediaFileNameGenerator.TrustedDisplayName(
            foreign, "my-shop", "menu-item", stem + ".jpg");
        Assert.Equal("other-shop-product-biryani-a1b2c3.jpg", shown);

        // Own prefix + matching descriptive purpose: trusted.
        var own = foreign with { DisplayName = "my-shop-product-biryani-a1b2c3.jpg" };
        Assert.Equal(own.DisplayName, MediaFileNameGenerator.TrustedDisplayName(
            own, "my-shop", "menu-item", stem + ".jpg"));

        // Descriptive-purpose tamper: a proof sidecar claiming
        // "product" is read as the proof it is.
        var proofClaimingProduct = new MediaFileMetadata(
            "my-shop-product-secret-a1b2c3.pdf", "product", null, null,
            DateTime.UtcNow);
        Assert.Equal("payment-proof", MediaFileNameGenerator
            .TrustedDescriptivePurpose(proofClaimingProduct, "payment-proof"));
        Assert.StartsWith("my-shop-payment-proof-saved-photo-",
            MediaFileNameGenerator.TrustedDisplayName(
                proofClaimingProduct, "my-shop", "payment-proof", stem + ".pdf"));
    }

    [Fact]
    public void Slug_change_name_preserved_unsafe_or_incoherent_falls_back()
    {
        var stem = Guid.NewGuid().ToString("N");
        MediaFileMetadata Meta(string name, string purpose) => new(
            name, purpose, 1, 1, DateTime.UtcNow);

        // Previous slug + matching purpose segment/ext/suffix:
        // preserved exactly (list display and download name).
        Assert.Equal("old-shop-product-biryani-a1b2c3.jpg",
            MediaFileNameGenerator.TrustedDisplayName(
                Meta("old-shop-product-biryani-a1b2c3.jpg", "product"),
                "new-shop", "menu-item", stem + ".jpg"));
        Assert.Equal("old-shop-payment-proof-receipt-2026-12-31-abc123.pdf",
            MediaFileNameGenerator.TrustedDisplayName(
                Meta("old-shop-payment-proof-receipt-2026-12-31-abc123.pdf",
                    "payment-proof"),
                "new-shop", "payment-proof", stem + ".pdf"));

        // Purpose segment does not match the trusted descriptive
        // purpose: fallback under the current slug.
        Assert.StartsWith("new-shop-product-saved-photo-",
            MediaFileNameGenerator.TrustedDisplayName(
                Meta("old-shop-deal-feast-a1b2c3.jpg", "product"),
                "new-shop", "menu-item", stem + ".jpg"));

        // Extension incoherent with the physical file (M4):
        // fallback, and the sidecar fields are untrusted.
        var incoherent = Meta("old-shop-product-biryani-a1b2c3.png", "product");
        Assert.False(MediaFileNameGenerator.MetadataMatchesPhysical(
            incoherent, stem + ".jpg"));
        Assert.StartsWith("new-shop-product-saved-photo-",
            MediaFileNameGenerator.TrustedDisplayName(
                incoherent, "new-shop", "menu-item", stem + ".jpg"));

        // Unsafe shape / no generated suffix: fallback, never the
        // claimed text.
        Assert.StartsWith("new-shop-product-saved-photo-",
            MediaFileNameGenerator.TrustedDisplayName(
                Meta("old-shop-product-biryani.jpg", "product"),
                "new-shop", "menu-item", stem + ".jpg"));
        Assert.StartsWith("new-shop-product-saved-photo-",
            MediaFileNameGenerator.TrustedDisplayName(
                Meta("Old Shop-product-biryani-a1b2c3.jpg", "product"),
                "new-shop", "menu-item", stem + ".jpg"));
    }

    [Fact]
    public void Rename_after_slug_change_reapplies_current_locked_prefix()
    {
        // Sending the full old-slug name back (edited words) must
        // not embed the old prefix inside the new name.
        var renamed = MediaFileNameGenerator.BuildRenamedDisplayName(
            "new-shop", "product", "old-shop-product-biryani-a1b2c3.jpg",
            "old-shop-product-special-biryani-a1b2c3.jpg", ".jpg");
        Assert.Equal("new-shop-product-special-biryani-a1b2c3.jpg", renamed);
        Assert.Equal("new-shop-product-",
            MediaFileNameGenerator.LockedPrefix("new-shop", "product"));
        Assert.Equal("new-shop-payment-proof-",
            MediaFileNameGenerator.LockedPrefix("new-shop", "payment-proof"));
        Assert.Equal("shop-menu-item-",
            MediaFileNameGenerator.LockedPrefix("!!!", "bogus"));
    }

    [Fact]
    public void Sidecar_missing_uploaded_at_is_null_and_dimensions_are_capped()
    {
        static MediaFileMetadata? Parse(string json)
            => MediaFileMetadata.TryParse(
                System.Text.Encoding.UTF8.GetBytes(json));

        // Missing uploadedAtUtc: null, never year 1.
        var missing = Parse(
            """{"displayName":"my-shop-product-biryani-a1b2c3.jpg","descriptivePurpose":"product","width":700,"height":500}""");
        Assert.NotNull(missing);
        Assert.Null(missing!.UploadedAtUtc);
        Assert.Equal(700, missing.Width);
        Assert.Equal(500, missing.Height);

        // Insane dimensions (over the decode caps, or a lone leg):
        // the pair nulls together.
        var huge = Parse(
            """{"displayName":"my-shop-product-biryani-a1b2c3.jpg","descriptivePurpose":"product","width":99999,"height":500,"uploadedAtUtc":"2026-12-31T00:00:00Z"}""");
        Assert.Null(huge!.Width);
        Assert.Null(huge.Height);
        Assert.NotNull(huge.UploadedAtUtc);
        var lone = Parse(
            """{"displayName":"my-shop-product-biryani-a1b2c3.jpg","descriptivePurpose":"product","width":700}""");
        Assert.Null(lone!.Width);
        Assert.Null(lone.Height);

        // Default/future upload times are not sane: null.
        var yearOne = Parse(
            """{"displayName":"my-shop-product-biryani-a1b2c3.jpg","descriptivePurpose":"product","uploadedAtUtc":"0001-01-01T00:00:00Z"}""");
        Assert.Null(yearOne!.UploadedAtUtc);
    }

    [Fact]
    public async Task Delete_keeps_sidecars_when_content_cannot_be_removed()
    {
        // Review M3: content first; a kept file keeps its purpose/
        // metadata classification. A non-empty directory at the
        // content path makes File.Delete fail deterministically.
        var storage = CreateStorage();
        var scope = Guid.NewGuid().ToString("N");
        var name = $"{Guid.NewGuid():N}.jpg";
        var key = $"{scope}/{name}";
        var dir = Path.Combine(_root, scope);
        Directory.CreateDirectory(Path.Combine(dir, name));
        await File.WriteAllTextAsync(Path.Combine(dir, name, "blocker"), "x");
        await File.WriteAllTextAsync(Path.Combine(dir, name + ".purpose"), "menu-item");
        await File.WriteAllTextAsync(Path.Combine(dir, name + ".meta.json"), "{}");

        var result = await storage.DeleteWithResultAsync(key);
        Assert.False(result.ContentRemoved);
        Assert.False(result.PurposeRemoved);
        Assert.False(result.MetadataRemoved);
        Assert.True(File.Exists(Path.Combine(dir, name + ".purpose")));
        Assert.True(File.Exists(Path.Combine(dir, name + ".meta.json")));
        Assert.Equal("menu-item", await storage.ReadPurposeAsync(key));
    }

    [Fact]
    public async Task Stat_and_open_read_without_full_read_semantics()
    {
        var storage = CreateStorage();
        var scope = Guid.NewGuid().ToString("N");
        var key = $"{scope}/{Guid.NewGuid():N}.png";
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3 };
        await storage.SaveAsync(key, png, "menu-item");
        var stat = await storage.StatAsync(key);
        Assert.NotNull(stat);
        Assert.Equal(png.Length, stat!.Length);
        Assert.Equal("image/png", stat.ContentType);
        Assert.StartsWith("W/\"", stat.ETag);
        await using var stream = await storage.OpenReadAsync(key);
        Assert.NotNull(stream);
        using var copy = new MemoryStream();
        await stream!.CopyToAsync(copy);
        Assert.Equal(png, copy.ToArray());
        Assert.Null(await storage.StatAsync($"{scope}/{Guid.NewGuid():N}.png"));
    }

    [Fact]
    public async Task Root_usage_splits_public_private_and_per_tenant()
    {
        var storage = CreateStorage();
        var a = Guid.NewGuid().ToString("N");
        var b = Guid.NewGuid().ToString("N");
        await storage.SaveAsync($"{a}/x.jpg", new byte[1000], "menu-item",
            new MediaFileMetadata("a-product-x-abc123.jpg", "product", 1, 1, DateTime.UtcNow));
        await storage.SaveAsync($"{a}/y.pdf", new byte[500], "payment-proof");
        await storage.SaveAsync($"{b}/z.jpg", new byte[300], "store-logo");
        var usage = await storage.GetRootUsageAsync();
        Assert.NotNull(usage);
        Assert.Equal(1800, usage!.TotalBytes);
        Assert.Equal(1300, usage.PublicBytes);
        Assert.Equal(500, usage.PrivateBytes);
        Assert.Equal(3, usage.FileCount);
        Assert.Equal(2, usage.TenantCount);
        var tenantA = usage.Tenants!.Single(t => t.TenantScope == a);
        Assert.Equal(1500, tenantA.UsedBytes);
        Assert.Equal(1000, tenantA.PublicBytes);
        Assert.Equal(500, tenantA.PrivateBytes);
    }

    // ---- quota coordinator ------------------------------------------

    [Fact]
    public async Task Concurrent_reservations_never_overshoot_tenant_quota()
    {
        var gate = new MediaQuotaCoordinator();
        var scope = Guid.NewGuid().ToString("N");
        var attempts = Enumerable.Range(0, 20).Select(_ => Task.Run(async () =>
            await gate.TryReserveAsync(scope, 100, tenantQuotaBytes: 1000,
                globalQuotaBytes: null,
                () => Task.FromResult<long?>(0),
                () => Task.FromResult<long?>(0)))).ToArray();
        var results = await Task.WhenAll(attempts);
        var admitted = results.Where(r => r.Reservation is not null).ToArray();
        Assert.Equal(10, admitted.Length);
        Assert.All(results.Where(r => r.Reservation is null),
            r => Assert.Equal(MediaQuotaRefusal.TenantQuotaExceeded, r.Refusal));
        foreach (var r in admitted) r.Reservation!.Dispose();
        Assert.Equal((0L, 0L), gate.ReservedSnapshot(scope));
        // Released space admits again.
        var (again, refusal, _, _) = await gate.TryReserveAsync(scope, 1000,
            1000, null, () => Task.FromResult<long?>(0),
            () => Task.FromResult<long?>(0));
        Assert.Equal(MediaQuotaRefusal.None, refusal);
        again!.Dispose();
    }

    [Fact]
    public async Task Global_quota_coordinates_across_tenants()
    {
        var gate = new MediaQuotaCoordinator();
        var a = Guid.NewGuid().ToString("N");
        var b = Guid.NewGuid().ToString("N");
        var (first, _, _, _) = await gate.TryReserveAsync(a, 800,
            tenantQuotaBytes: 10_000, globalQuotaBytes: 1000,
            () => Task.FromResult<long?>(0), () => Task.FromResult<long?>(0));
        Assert.NotNull(first);
        var (second, refusal, _, _) = await gate.TryReserveAsync(b, 300,
            tenantQuotaBytes: 10_000, globalQuotaBytes: 1000,
            () => Task.FromResult<long?>(0), () => Task.FromResult<long?>(0));
        Assert.Null(second);
        Assert.Equal(MediaQuotaRefusal.GlobalQuotaExceeded, refusal);
        first!.Dispose();
        var (third, thirdRefusal, _, _) = await gate.TryReserveAsync(b, 300,
            tenantQuotaBytes: 10_000, globalQuotaBytes: 1000,
            () => Task.FromResult<long?>(0), () => Task.FromResult<long?>(0));
        Assert.Equal(MediaQuotaRefusal.None, thirdRefusal);
        third!.Dispose();
    }

    [Fact]
    public async Task Unconfigured_global_quota_never_refuses_and_unknown_usage_refuses()
    {
        var gate = new MediaQuotaCoordinator();
        var scope = Guid.NewGuid().ToString("N");
        // Global reader must not even be consulted when unconfigured.
        var (reservation, refusal, _, _) = await gate.TryReserveAsync(scope, 500,
            tenantQuotaBytes: 1000, globalQuotaBytes: null,
            () => Task.FromResult<long?>(0),
            () => throw new InvalidOperationException("must not be read"));
        Assert.Equal(MediaQuotaRefusal.None, refusal);
        reservation!.Dispose();

        // Unknown usage refuses (cold cache: the scan is consulted
        // and its failure is never cached as a guess — the next
        // attempt re-scans and admits once usage is known).
        var cold = new MediaQuotaCoordinator();
        var reads = 0;
        Func<Task<long?>> flakyTenant = () =>
            Task.FromResult<long?>(++reads == 1 ? null : 0);
        var (none, unknownRefusal, _, _) = await cold.TryReserveAsync(scope, 1,
            tenantQuotaBytes: 1000, globalQuotaBytes: 1000,
            flakyTenant,
            () => Task.FromResult<long?>(0));
        Assert.Null(none);
        Assert.Equal(MediaQuotaRefusal.UsageUnknown, unknownRefusal);
        var (retry, retryRefusal, _, _) = await cold.TryReserveAsync(scope, 1,
            tenantQuotaBytes: 1000, globalQuotaBytes: 1000,
            flakyTenant,
            () => Task.FromResult<long?>(0));
        Assert.Equal(MediaQuotaRefusal.None, retryRefusal);
        retry!.Dispose();
    }

    [Fact]
    public async Task Committed_bytes_reconcile_cache_without_rescan_and_delete_frees()
    {
        // Review M5: after the first scan, usage is cached and
        // reconciled by commit/delete — readers are not consulted
        // again, yet quota accounting stays exact.
        var gate = new MediaQuotaCoordinator();
        var scope = Guid.NewGuid().ToString("N");
        var tenantReads = 0;
        var globalReads = 0;
        Func<Task<long?>> tenantReader = () =>
        { tenantReads++; return Task.FromResult<long?>(0); };
        Func<Task<long?>> globalReader = () =>
        { globalReads++; return Task.FromResult<long?>(0); };

        var (first, _, _, _) = await gate.TryReserveAsync(scope, 900,
            tenantQuotaBytes: 1000, globalQuotaBytes: 1000,
            tenantReader, globalReader);
        Assert.NotNull(first);
        first!.Commit();
        first.Dispose(); // disposal after commit is a no-op
        Assert.Equal((0L, 0L), gate.ReservedSnapshot(scope));

        // 900 committed bytes count from cache: 200 more refuses
        // even though a fresh scan would (wrongly, in this stub)
        // still say 0 — and no scan happens.
        var (refused, refusal, tenantUsage, _) = await gate.TryReserveAsync(
            scope, 200, 1000, 1000, tenantReader, globalReader);
        Assert.Null(refused);
        Assert.Equal(MediaQuotaRefusal.TenantQuotaExceeded, refusal);
        Assert.Equal(900, tenantUsage);
        Assert.Equal(1, tenantReads);
        Assert.Equal(1, globalReads);

        // An explicit delete frees exactly its bytes, still with
        // no re-scan; invalidation forces the next scan.
        gate.NotifyDeleted(scope, 900);
        var (again, againRefusal, _, _) = await gate.TryReserveAsync(
            scope, 1000, 1000, 1000, tenantReader, globalReader);
        Assert.Equal(MediaQuotaRefusal.None, againRefusal);
        again!.Dispose(); // uncommitted: releases, cache unchanged
        Assert.Equal(1, tenantReads);
        gate.Invalidate(scope);
        var (rescanned, rescanRefusal, _, _) = await gate.TryReserveAsync(
            scope, 10, 1000, 1000, tenantReader, globalReader);
        Assert.Equal(MediaQuotaRefusal.None, rescanRefusal);
        Assert.Equal(2, tenantReads);
        Assert.Equal(2, globalReads);
        rescanned!.Dispose();
    }

    [Fact]
    public async Task Invalidation_between_check_and_reserve_retries_and_rescans()
    {
        // Re-review race: tenant usage is cached/fresh at the
        // first check, then invalidated while the global scan
        // runs (partial delete/rollback on another act). The
        // second lock must recheck presence/version, discard the
        // stale snapshot, retry and re-scan — never throw on the
        // vanished cache entry, never reserve on a guess.
        var gate = new MediaQuotaCoordinator();
        var scope = Guid.NewGuid().ToString("N");
        var tenantReads = 0;
        Func<Task<long?>> tenantReader = () =>
        { tenantReads++; return Task.FromResult<long?>(100); };

        // Warm only the tenant cache (global unconfigured).
        var (warm, _, _, _) = await gate.TryReserveAsync(scope, 1,
            tenantQuotaBytes: 1000, globalQuotaBytes: null,
            tenantReader, () => Task.FromResult<long?>(0));
        warm!.Dispose();
        Assert.Equal(1, tenantReads);

        var invalidated = false;
        Func<Task<long?>> globalReader = () =>
        {
            if (!invalidated)
            {
                invalidated = true;
                gate.Invalidate(scope); // cache vanishes mid-flight
            }
            return Task.FromResult<long?>(100);
        };
        var (reservation, refusal, tenantUsage, globalUsage) =
            await gate.TryReserveAsync(scope, 100,
                tenantQuotaBytes: 1000, globalQuotaBytes: 1000,
                tenantReader, globalReader);
        Assert.Equal(MediaQuotaRefusal.None, refusal);
        Assert.NotNull(reservation);
        Assert.Equal(100, tenantUsage);
        Assert.Equal(100, globalUsage);
        Assert.Equal(2, tenantReads); // retry re-scanned tenant usage
        reservation!.Dispose();
    }

    [Fact]
    public async Task Concurrent_invalidation_and_reservation_never_throws()
    {
        // The no-scan window between the two ledger locks: an
        // invalidation landing there used to leave the reserve
        // reading a vanished cache entry. Under churn every
        // attempt must answer a reservation or a plain refusal
        // (UsageUnknown when bounded retries exhaust) — never an
        // exception, never an overshoot.
        var gate = new MediaQuotaCoordinator();
        var scope = Guid.NewGuid().ToString("N");
        using var stop = new CancellationTokenSource();
        var invalidator = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                gate.Invalidate(scope);
                Thread.Yield();
            }
        });
        try
        {
            var attempts = Enumerable.Range(0, 50).Select(_ => Task.Run(
                async () => await gate.TryReserveAsync(scope, 10,
                    tenantQuotaBytes: 1000, globalQuotaBytes: 1000,
                    () => Task.FromResult<long?>(0),
                    () => Task.FromResult<long?>(0)))).ToArray();
            var results = await Task.WhenAll(attempts);
            Assert.All(results, r => Assert.True(
                r.Reservation is not null
                || r.Refusal is MediaQuotaRefusal.UsageUnknown
                    or MediaQuotaRefusal.TenantQuotaExceeded
                    or MediaQuotaRefusal.GlobalQuotaExceeded));
            foreach (var r in results) r.Reservation?.Dispose();
        }
        finally
        {
            stop.Cancel();
            await invalidator;
        }
    }

    [Fact]
    public async Task Throwing_usage_scan_refuses_unknown_never_throws()
    {
        var gate = new MediaQuotaCoordinator();
        var scope = Guid.NewGuid().ToString("N");
        var (reservation, refusal, _, _) = await gate.TryReserveAsync(
            scope, 1, tenantQuotaBytes: 1000, globalQuotaBytes: null,
            () => throw new IOException("disk gone"),
            () => Task.FromResult<long?>(0));
        Assert.Null(reservation);
        Assert.Equal(MediaQuotaRefusal.UsageUnknown, refusal);
    }

    [Fact]
    public void Global_quota_health_distinguishes_unknown_from_not_configured()
    {
        // Not configured: quota null, everything null.
        Assert.Equal<(long?, double?, int?)>((null, null, null),
            MediaQuotaCoordinator.GlobalQuotaHealth(500, null));
        // Configured but usage unknown: remaining/percent/warning
        // null WHILE the reported quota stays non-null — the
        // "could not check" signal, never warning level 0.
        long? configuredQuota = 1000;
        var unknown = MediaQuotaCoordinator.GlobalQuotaHealth(
            null, configuredQuota);
        Assert.NotNull(configuredQuota);
        Assert.Equal<(long?, double?, int?)>((null, null, null), unknown);
        // Known usage: remaining/percent/warning all present.
        Assert.Equal((100L, 90.0, 90),
            MediaQuotaCoordinator.GlobalQuotaHealth(900, configuredQuota));
        Assert.Equal((0L, 120.0, 100),
            MediaQuotaCoordinator.GlobalQuotaHealth(1200, configuredQuota));
    }

    [Theory]
    [InlineData(79.9, 0)] [InlineData(80, 80)] [InlineData(89.9, 80)]
    [InlineData(90, 90)] [InlineData(95, 95)] [InlineData(99.9, 95)]
    [InlineData(100, 100)] [InlineData(140, 100)]
    public void Warning_levels_are_80_90_95_100(double percent, int expected)
        => Assert.Equal(expected, MediaQuotaCoordinator.WarningLevelFor(percent));

    [Fact]
    public void Percent_used_is_null_when_global_not_configured()
    {
        Assert.Null(MediaQuotaCoordinator.PercentUsed(500, null));
        Assert.Null(MediaQuotaCoordinator.PercentUsed(500, 0));
        Assert.Equal(50.0, MediaQuotaCoordinator.PercentUsed(500, 1000));
        Assert.Null(new MediaOptions().ConfiguredGlobalQuotaBytes);
        Assert.Equal(123, new MediaOptions { GlobalQuotaBytes = 123 }
            .ConfiguredGlobalQuotaBytes);
    }

    // ---- ETag ---------------------------------------------------------

    [Theory]
    [InlineData("W/\"abc\"", true)]
    [InlineData("\"abc\"", true)]            // weak comparison both ways
    [InlineData("\"zzz\", W/\"abc\"", true)] // comma list
    [InlineData("*", true)]
    [InlineData("\"zzz\"", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void If_none_match_weak_list_and_star(string? header, bool expected)
        => Assert.Equal(expected,
            MediaEndpoints.IfNoneMatchMatches(header, "W/\"abc\""));

    // ---- SSRF bracketed IPv6 ------------------------------------------

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }

    [Theory]
    [InlineData("https://[::1]/x.png")]
    [InlineData("https://[fe80::1]/x.png")]
    [InlineData("https://[fd00::1]/x.png")]
    [InlineData("https://[::ffff:127.0.0.1]/x.png")]
    public async Task Bracketed_private_ipv6_literal_is_refused_without_dns(string url)
    {
        var fetcher = new RemoteImageFetcher(
            resolve: (_, _) => throw new InvalidOperationException(
                "DNS must not be consulted for an IP literal"),
            handlerFactory: (_, _) => throw new InvalidOperationException(
                "fetch must not be attempted"));
        var result = await fetcher.FetchAsync(url, 5L * 1024 * 1024);
        Assert.False(result.IsValid);
        Assert.Equal("media.link_private", result.ErrorCode);
    }

    [Fact]
    public async Task Bracketed_public_ipv6_literal_is_fetched_pinned()
    {
        IPAddress[]? pinned = null;
        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0 };
        var fetcher = new RemoteImageFetcher(
            resolve: (_, _) => throw new InvalidOperationException(
                "DNS must not be consulted for an IP literal"),
            handlerFactory: (_, addresses) =>
            {
                pinned = addresses;
                return new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(png)
                    {
                        Headers =
                        {
                            ContentType =
                                new System.Net.Http.Headers.MediaTypeHeaderValue("image/png")
                        }
                    }
                });
            });
        var result = await fetcher.FetchAsync(
            "https://[2606:4700:4700::1111]/x.png", 5L * 1024 * 1024);
        Assert.True(result.IsValid, result.ErrorMessage);
        Assert.Equal(IPAddress.Parse("2606:4700:4700::1111"), pinned!.Single());
    }

    [Fact]
    public async Task Overlong_picture_link_refuses_at_2048()
    {
        var fetcher = new RemoteImageFetcher();
        var url = "https://cdn.example.com/" + new string('a', 2100) + ".png";
        var result = await fetcher.FetchAsync(url, 5L * 1024 * 1024);
        Assert.False(result.IsValid);
        Assert.Equal("media.link_invalid", result.ErrorCode);
        Assert.Equal(2048, RemoteImageFetcher.MaxUrlLength);
    }

    private sealed class TestHostEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
