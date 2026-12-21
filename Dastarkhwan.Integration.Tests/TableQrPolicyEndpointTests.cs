using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CoreKit.Catalog.Contracts;
using CoreKit.Orders.Contracts;
using CoreKit.Store.Contracts;
using Dastarkhwan.Integration.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Dastarkhwan.Integration.Tests;

/// <summary>
/// Table/QR terms consent, executed over HTTP (in-memory TestServer
/// transport — no socket) against a minimal host
/// carrying ONLY MapStoreQrValidation with scripted contract fakes (the
/// WebHttp harness cannot seed a table QR + entitlements, so the happy
/// paths execute here; WebHttp pins the failure shape on the real
/// pipeline). Contract under test:
///  - POST /qr/table/validate appends hasPublishedOrderingTerms /
///    orderingTermsVersion / orderingTermsContentSha256 /
///    hasPublishedPrivacyPolicy from the token-resolved store's
///    PUBLISHED policies; failure stays the identical QrInvalid.
///  - POST /qr/table/policy {token, kind:"terms"|"privacy"} returns
///    {kind, version, content, contentSha256, publishedAtUtc} with NO
///    versionId/internal Guid; every failure — malformed, oversized,
///    non-object, bad token, bad/missing/non-string kind, unpublished,
///    digital-menu leg — is the one identical QrInvalid, no-store.
/// </summary>
public sealed class TableQrPolicyEndpointTests : IAsyncLifetime
{
    private const string GoodToken = "good-table-token";
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid StoreId = Guid.NewGuid();
    private static readonly Guid BranchId = Guid.NewGuid();
    private static readonly Guid TableId = Guid.NewGuid();
    private static readonly Guid TermsVersionId = Guid.NewGuid();
    private static readonly Guid PrivacyVersionId = Guid.NewGuid();
    private const string TermsHash =
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string PrivacyHash =
        "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private static readonly DateTime PublishedAt = new(2026, 12, 20, 10, 30, 0, DateTimeKind.Utc);

    private readonly FakeTableContextResolver _resolver = new();
    private readonly FakePolicies _policies = new();
    private WebApplication _app = null!;
    private HttpClient _client = null!;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddStorePublicRateLimiting(builder.Configuration);
        builder.Services.AddSingleton(TimeProvider.System);
        builder.Services.AddSingleton<ITableContextResolver>(_resolver);
        builder.Services.AddSingleton<IStorePublishedOrderingTermsReader>(_policies);
        builder.Services.AddSingleton<IOrderPublicService>(new FakeOrders());
        builder.Services.AddSingleton<IBranchOrderingSettingsReader>(new FakeSettings());
        builder.Services.AddSingleton<IStoreAvailability>(new FakeAvailability());
        builder.Services.AddSingleton<ICatalogPublicMenu>(new FakeMenu());
        _app = builder.Build();
        _app.UseRateLimiter();
        _app.MapStoreQrValidation();
        await _app.StartAsync();
        _client = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private void PublishBoth()
    {
        _policies.ByKind[CustomerPolicyKind.OrderingTerms] = new PublishedCustomerPolicyDto(
            TermsVersionId, CustomerPolicyKind.OrderingTerms, 3,
            "Table orders are paid in cash.", TermsHash, PublishedAt);
        _policies.ByKind[CustomerPolicyKind.PrivacyPolicy] = new PublishedCustomerPolicyDto(
            PrivacyVersionId, CustomerPolicyKind.PrivacyPolicy, 2,
            "We keep your phone number for your order only.", PrivacyHash, PublishedAt);
    }

    private async Task<(HttpStatusCode Status, string Body, string? CacheControl)> PostAsync(
        string path, string json)
    {
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await _client.PostAsync(path, content);
        return (response.StatusCode, await response.Content.ReadAsStringAsync(),
            response.Headers.CacheControl?.ToString());
    }

    private static string NormalizeTraceId(string problemJson)
        => Regex.Replace(problemJson, "\"traceId\":\"[^\"]*\"", "\"traceId\":\"<per-request>\"");

    private static void AssertNoInternalGuids(string body)
    {
        foreach (var id in new[] { TenantId, StoreId, BranchId, TableId, TermsVersionId, PrivacyVersionId })
            Assert.DoesNotContain(id.ToString(), body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("versionId", body, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Validate_with_published_policies_exposes_terms_version_hash_and_privacy_flag()
    {
        PublishBoth();
        var (status, body, cache) = await PostAsync("/qr/table/validate",
            $"{{\"token\":\"{GoodToken}\"}}");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("no-store", cache);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("hasPublishedOrderingTerms").GetBoolean());
        Assert.Equal(3, root.GetProperty("orderingTermsVersion").GetInt32());
        Assert.Equal(TermsHash, root.GetProperty("orderingTermsContentSha256").GetString());
        Assert.True(root.GetProperty("hasPublishedPrivacyPolicy").GetBoolean());
        AssertNoInternalGuids(body);
        // The reader was asked for exactly the token-resolved store.
        Assert.All(_policies.Calls, c => Assert.Equal((TenantId, StoreId), (c.TenantId, c.StoreId)));
    }

    [Fact]
    public async Task Validate_with_nothing_published_exposes_false_and_nulls()
    {
        var (status, body, _) = await PostAsync("/qr/table/validate",
            $"{{\"token\":\"{GoodToken}\"}}");
        Assert.Equal(HttpStatusCode.OK, status);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.False(root.GetProperty("hasPublishedOrderingTerms").GetBoolean());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("orderingTermsVersion").ValueKind);
        Assert.Equal(JsonValueKind.Null, root.GetProperty("orderingTermsContentSha256").ValueKind);
        Assert.False(root.GetProperty("hasPublishedPrivacyPolicy").GetBoolean());

        // Validate behaviour is unchanged by the policy leg: an unknown
        // property of any type (here a non-string "kind") is still ignored.
        var (status2, _, _) = await PostAsync("/qr/table/validate",
            $"{{\"token\":\"{GoodToken}\",\"kind\":123}}");
        Assert.Equal(HttpStatusCode.OK, status2);
    }

    [Fact]
    public async Task Policy_terms_and_privacy_return_published_content_without_guids()
    {
        PublishBoth();
        var (status, body, cache) = await PostAsync("/qr/table/policy",
            $"{{\"token\":\"{GoodToken}\",\"kind\":\"terms\"}}");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("no-store", cache);
        using (var doc = JsonDocument.Parse(body))
        {
            var root = doc.RootElement;
            Assert.Equal("terms", root.GetProperty("kind").GetString());
            Assert.Equal(3, root.GetProperty("version").GetInt32());
            Assert.Equal("Table orders are paid in cash.", root.GetProperty("content").GetString());
            Assert.Equal(TermsHash, root.GetProperty("contentSha256").GetString());
            Assert.Equal(PublishedAt, root.GetProperty("publishedAtUtc").GetDateTime());
            // Exactly the five contract fields — nothing else rides along.
            Assert.Equal(
                new[] { "content", "contentSha256", "kind", "publishedAtUtc", "version" },
                root.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal));
        }
        AssertNoInternalGuids(body);

        var (status2, body2, _) = await PostAsync("/qr/table/policy",
            $"{{\"token\":\"{GoodToken}\",\"kind\":\"privacy\"}}");
        Assert.Equal(HttpStatusCode.OK, status2);
        using var doc2 = JsonDocument.Parse(body2);
        Assert.Equal("privacy", doc2.RootElement.GetProperty("kind").GetString());
        Assert.Equal(2, doc2.RootElement.GetProperty("version").GetInt32());
        Assert.Equal(PrivacyHash, doc2.RootElement.GetProperty("contentSha256").GetString());
        AssertNoInternalGuids(body2);
    }

    [Fact]
    public async Task Policy_every_failure_is_the_one_identical_qr_invalid()
    {
        // Only terms published: privacy is the unpublished leg.
        _policies.ByKind[CustomerPolicyKind.OrderingTerms] = new PublishedCustomerPolicyDto(
            TermsVersionId, CustomerPolicyKind.OrderingTerms, 3,
            "Table orders are paid in cash.", TermsHash, PublishedAt);

        var cases = new[]
        {
            $"{{\"token\":\"{GoodToken}\",\"kind\":\"privacy\"}}",   // unpublished
            "{\"token\":\"no-such-token\",\"kind\":\"terms\"}",       // bad token
            $"{{\"token\":\"{GoodToken}\",\"kind\":\"refund\"}}",    // bad kind
            $"{{\"token\":\"{GoodToken}\"}}",                          // missing kind
            $"{{\"token\":\"{GoodToken}\",\"kind\":123}}",            // non-string kind
            "{\"token\":123,\"kind\":\"terms\"}",                      // non-string token
            "{ this is not json",                                      // malformed
            "[\"terms\"]",                                             // non-object
            "\"terms\"",                                               // non-object
            "",                                                        // empty
            $"{{\"token\":\"{new string('x', 5000)}\",\"kind\":\"terms\"}}", // oversized
        };

        string? expected = null;
        foreach (var json in cases)
        {
            var (status, body, cache) = await PostAsync("/qr/table/policy", json);
            Assert.Equal(HttpStatusCode.NotFound, status);
            Assert.Equal("no-store", cache);
            using var doc = JsonDocument.Parse(body);
            Assert.Equal("store.qr_invalid", doc.RootElement.GetProperty("errorCode").GetString());
            expected ??= NormalizeTraceId(body);
            Assert.Equal(expected, NormalizeTraceId(body));
        }

        // And identical to validate's failure for a bad token.
        var (vStatus, vBody, _) = await PostAsync("/qr/table/validate",
            "{\"token\":\"no-such-token\"}");
        Assert.Equal(HttpStatusCode.NotFound, vStatus);
        Assert.Equal(expected, NormalizeTraceId(vBody));
    }

    [Fact]
    public async Task Digital_menu_leg_refuses_validate_and_policy_identically()
    {
        PublishBoth();
        _resolver.DigitalMenuEnabled = false;
        var (vStatus, vBody, _) = await PostAsync("/qr/table/validate",
            $"{{\"token\":\"{GoodToken}\"}}");
        var (pStatus, pBody, _) = await PostAsync("/qr/table/policy",
            $"{{\"token\":\"{GoodToken}\",\"kind\":\"terms\"}}");
        Assert.Equal(HttpStatusCode.NotFound, vStatus);
        Assert.Equal(HttpStatusCode.NotFound, pStatus);
        Assert.Equal(NormalizeTraceId(vBody), NormalizeTraceId(pBody));
        // The policy reader is never reached past the digital-menu leg.
        Assert.Empty(_policies.Calls);
    }

    // -- Scripted contract fakes -------------------------------------------

    private sealed class FakeTableContextResolver : ITableContextResolver
    {
        public bool DigitalMenuEnabled { get; set; } = true;

        public Task<TableContextDto?> ResolveTableContextAsync(string? token, CancellationToken ct = default)
            => Task.FromResult(token == GoodToken
                ? new TableContextDto(TenantId, StoreId, "al-noor", "Al Noor",
                    BranchId, "main", "Main Branch", TableId, "Table 1", null, null,
                    DigitalMenuEnabled)
                : null);
    }

    private sealed class FakePolicies : IStorePublishedOrderingTermsReader
    {
        public Dictionary<CustomerPolicyKind, PublishedCustomerPolicyDto> ByKind { get; } = new();
        public List<(Guid TenantId, Guid StoreId, CustomerPolicyKind Kind)> Calls { get; } = new();

        public Task<PublishedCustomerPolicyDto?> GetPublishedOrderingTermsAsync(
            Guid tenantId, Guid storeId, CancellationToken ct = default)
            => GetPublishedCustomerPolicyByStoreAsync(tenantId, storeId, CustomerPolicyKind.OrderingTerms, ct);

        public Task<PublishedCustomerPolicyDto?> GetPublishedCustomerPolicyByStoreAsync(
            Guid tenantId, Guid storeId, CustomerPolicyKind kind, CancellationToken ct = default)
        {
            Calls.Add((tenantId, storeId, kind));
            return Task.FromResult(ByKind.GetValueOrDefault(kind));
        }
    }

    private sealed class FakeOrders : IOrderPublicService
    {
        public Task<TableSessionStatus?> GetPublicTableSessionStateAsync(string? token,
            bool allowAutoOpen = true, CancellationToken ct = default)
            => Task.FromResult<TableSessionStatus?>(null);

        public Task<OrdersResult<PublicOrderPlacementDto>> PlacePublicOrderAsync(string? slug,
            string? branchCode, PublicOrderRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<OrdersResult<PublicOrderPlacementDto>> PlacePublicOrderAtMainBranchAsync(
            string? slug, PublicOrderRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<OrdersResult<PublicOrderStatusDto>> GetPublicOrderStatusAsync(string? slug,
            string? orderNumber, string? phone, string? accessToken, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<OrdersResult<PublicOrderReceiptDto>> GetPublicReceiptAsync(string? slug,
            string? orderNumber, string? phone, string? accessToken, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<OrdersResult<PublicOrderStatusDto>> CancelPublicOrderAsync(string? slug,
            string? orderNumber, PublicOrderCancelRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<OrdersResult<PublicOrderPlacementDto>> PlacePublicDineInOrderAsync(
            PublicDineInOrderRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
        public Task<OrdersResult<PublicTableSessionBillDto>> GetPublicTableSessionBillAsync(
            PublicTableBillRequest request, CancellationToken ct = default)
            => throw new NotImplementedException();
    }

    private sealed class FakeSettings : IBranchOrderingSettingsReader
    {
        public Task<BranchOrderingSettingsDto?> GetBranchOrderingSettingsAsync(
            Guid tenantId, Guid branchId, CancellationToken ct = default)
            => Task.FromResult<BranchOrderingSettingsDto?>(null);
    }

    private sealed class FakeAvailability : IStoreAvailability
    {
        public Task<BranchAvailabilityDto?> GetBranchAvailabilityAsync(Guid tenantId, Guid branchId,
            DateTime utcInstant, CancellationToken ct = default)
            => Task.FromResult<BranchAvailabilityDto?>(null);

        public Task<BranchChannelEligibilityDto?> GetBranchChannelEligibilityAsync(Guid tenantId,
            Guid branchId, BranchChannel channel, DateTime utcInstant, CancellationToken ct = default)
            => Task.FromResult<BranchChannelEligibilityDto?>(null);
    }

    private sealed class FakeMenu : ICatalogPublicMenu
    {
        public Task<CatalogPublicMenuDto?> GetPublicMenuAsync(string? slug,
            CatalogChannel? channel = null, CancellationToken ct = default)
            => Task.FromResult<CatalogPublicMenuDto?>(null);

        public Task<CatalogPublicMenuDto?> GetPublicBranchMenuAsync(string? slug, string? branchCode,
            CatalogChannel? channel = null, CancellationToken ct = default)
            => Task.FromResult<CatalogPublicMenuDto?>(null);
    }
}
