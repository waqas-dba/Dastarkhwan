using System.Text.Json;
using CoreKit.Store.Contracts;
using Xunit;

namespace CoreKit.Store.Tests;

/// <summary>
/// ST-09 architecture pins (the ST-02/ST-06/ST-07/ST-08 source-scan and
/// reflection precedent):
/// (A) every public DTO's property set IS the §D.10 allow-list — adding a
///     field without updating the allow-list (here) fails the suite
///     (STR-API-001);
/// (B) no public DTO carries a Guid anywhere — no tenant/store/branch id can
///     leak through a future field of an id-shaped type (STR-SEC-010);
/// (C) the serialized profile JSON contains exactly the allow-listed keys
///     and none of the forbidden names (ids, entitlement legs, lifecycle,
///     audit/actor, token material) (STR-API-002);
/// (D) the alias set — filterless by design — is touched only by the
///     anchored files: the DbContext (the DbSet declaration and the
///     relationship configuration — the ST-06/ST-08 scans' convention), the
///     service (slug changes, inside the caller's tenant scope) and the
///     resolver (the sanctioned slug-resolution path);
/// (E) Integration consumes IStorePublicProfile in exactly the sanctioned
///     places: the storefront mapping (STR-SEC-017's grep-audit, brought
///     forward) and, since D-119, the Orders public-receipt handler, which
///     composes the receipt's store display name from the profile;
/// (F) the store.digital_menu literal lives only in the contracts constants
///     (the ST-07 feature-literal pin, extended to the adopted key);
/// (G) the generic storefront failure shape exists in exactly one place, so
///     no second 404 shape can grow beside it and split the oracle.
/// </summary>
public sealed class StorePublicArchitectureTests
{
    private static DirectoryInfo RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null
               && !(Directory.Exists(Path.Combine(dir.FullName, "CoreKit.Store"))
                    && Directory.Exists(Path.Combine(dir.FullName, "Dastarkhwan.Integration"))))
            dir = dir.Parent;
        Assert.True(dir is not null,
            $"Could not locate the repo root above '{AppContext.BaseDirectory}'.");
        return dir!;
    }

    private static IEnumerable<string> ProductionFiles(string projectDir)
        => Directory
            .EnumerateFiles(projectDir, "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}Migrations{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")
                           && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    private static string[] PropertyNames(Type type)
        // Ordinal, not the culture-sensitive default comparer (the CI #171
        // fix): the pin's expected lists are written in ordinal order, and a
        // culture-aware sort makes the comparison depend on the runner's
        // locale for no benefit.
        => type.GetProperties().Select(p => p.Name).OrderBy(x => x, StringComparer.Ordinal).ToArray();

    [Fact]
    public void Public_dto_property_sets_are_exactly_the_allow_list()
    {
        Assert.Equal(new[]
        {
            // Ordinal order (the CI #171 fix): "Branches" sorts before
            // "BusinessType" ('r' < 'u') under any comparer — the list as
            // originally written had the pair swapped and could never match.
            // Phase 0+1 (2026-12-21): announcement (live only), public
            // email, social links and cover visibility join.
            "AnnouncementText", "Branches", "BusinessType", "CoverUrl",
            // Q-16: public currency code (for example PKR); non-sensitive.
            "Currency", "DescriptionFull", "DescriptionShort",
            "DigitalMenuEnabled", "Email", "FacebookUrl", "HasPublishedOrderingTerms", "HasPublishedPrivacyPolicy",
            "InstagramUrl", "LogoUrl", "Name", "Phone",
            // Integration lane 2026-12-10: service-charge rate (tax precedent).
            "ServiceChargeRatePercent", "ShowCover", "Slug",
            // D-125 (B-08): the store-wide tax rate joins the allow-list.
            "TaxRatePercent",
            // Completion program (A5a): the PUBLISHED theme config joins
            // the allow-list (the draft is never projected — it is not a
            // property of this DTO at all).
            "Theme", "TiktokUrl", "WebsiteUrl", "WhatsAppNumber", "YoutubeUrl"
        }, PropertyNames(typeof(StorePublicProfileDto)));

        Assert.Equal(new[]
        {
            "Address", "Availability", "Channels", "Code",
            // D-125 (B-08): the branch's delivery fee + radius join the allow-list.
            "DeliveryAreaType", "DeliveryFeeAmount", "DeliveryPaused", "DeliveryPolygon", "DeliveryRadiusKm", "DeliveryZones",
            // Phase 0: branch public email joins.
            "Email", "IsMain",
            "Latitude", "Longitude", "Name",
            // D-146B: accepted payment methods (booleans only) join the allow-list.
            "PaymentMethods", "Phone",
            // GloriaFood mission 2026-12-13: the regular weekly hours
            // table joins the allow-list.
            "WeeklyHours",
            // Q-02 (D-171): composed WhatsApp handoff eligibility.
            "WhatsAppHandoffEnabled", "WhatsAppNumber"
        }, PropertyNames(typeof(StorePublicBranchDto)));

        Assert.Equal(new[]
        {
            "Name", "Polygon", "RadiusKm", "ShapeType"
        }, PropertyNames(typeof(StorePublicDeliveryZoneDto)));

        Assert.Equal(new[]
        {
            "Days", "Timezone"
        }, PropertyNames(typeof(StorePublicWeeklyHoursDto)));

        Assert.Equal(new[]
        {
            "Day", "Intervals", "IsClosed"
        }, PropertyNames(typeof(StorePublicDayHoursDto)));

        Assert.Equal(new[]
        {
            "CashAtCounter", "CashOnDelivery" // D-149: no manual transfer
        }, PropertyNames(typeof(StorePublicPaymentMethodsDto)));

        Assert.Equal(new[]
        {
            // E-10 special/spill/upcoming + OB-14 pause projection.
            "CurrentInterval", "IsOpen", "IsPaused", "NextClosingUtc", "NextOpeningUtc",
            "OpenFromPreviousDay", "PausedUntilUtc", "TodayHasSpecialHours",
            "TodayIntervals", "UpcomingSpecial"
        }, PropertyNames(typeof(StorePublicAvailabilityDto)));

        Assert.Equal(new[]
        {
            // E-10: no Reason — operator free text never travels.
            "Date", "Intervals", "IsClosed"
        }, PropertyNames(typeof(StorePublicSpecialDateDto)));

        Assert.Equal(new[]
        {
            "Delivery", "DineIn", "Takeaway", "WhatsAppOrdering"
        }, PropertyNames(typeof(StorePublicChannelsDto)));
    }

    [Fact]
    public void No_public_dto_carries_a_guid_anywhere()
    {
        // Recursively walk the public DTO graph: a Guid property (or a
        // collection of them) anywhere in it is an internal id waiting to
        // leak. TimeOnly/DateTime in the hours shapes are wall-clock data,
        // not identifiers, and are fine.
        var visited = new HashSet<Type>();
        var offenders = new List<string>();
        void Walk(Type type, string path)
        {
            if (!visited.Add(type)) return;
            if (type == typeof(Guid) || type == typeof(Guid?))
            {
                offenders.Add(path);
                return;
            }
            if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal)
                || type == typeof(DateTime) || type == typeof(DateTime?) || type == typeof(TimeOnly))
                return;
            if (type.IsArray) { Walk(type.GetElementType()!, path); return; }
            if (type.IsGenericType)
            {
                // ANY generic wrapper — list, enumerable, dictionary, nullable —
                // is descended into, so a Guid cannot hide inside a collection
                // shape this walk does not know by name.
                foreach (var argument in type.GetGenericArguments()) Walk(argument, path);
                return;
            }
            if (type.Namespace != "CoreKit.Store.Contracts") return;
            foreach (var property in type.GetProperties())
                Walk(property.PropertyType, $"{path}.{property.Name}");
        }

        Walk(typeof(StorePublicProfileDto), nameof(StorePublicProfileDto));
        Assert.True(offenders.Count == 0,
            $"Public DTO graph carries Guid-typed members: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void Serialized_profile_json_contains_only_allow_listed_keys()
    {
        var profile = new StorePublicProfileDto("sample-store", "Sample", StoreBusinessType.Cafe,
            "short", "full", "https://example.com/logo.png", "https://example.com/cover.png",
            "03001112222", "03009998888", "https://example.com", true,
            new[]
            {
                new StorePublicBranchDto("Main", "main", true,
                    new StoreBranchAddressDto("PK", "Punjab", "Lahore", "Lahore", null, "1 Main St", null, null, null),
                    31.5m, 74.3m, "03001112222", "03009998888",
                    new StorePublicAvailabilityDto(true,
                        new[] { new BranchHoursIntervalDto(new TimeOnly(9, 0), new TimeOnly(17, 0)) },
                        null, new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc)),
                    new StorePublicChannelsDto(true, false, false, false),
                    // GloriaFood mission 2026-12-13: weekly hours populated
                    // so its nested keys are pinned by this allow-list too.
                    WeeklyHours: new StorePublicWeeklyHoursDto("Asia/Karachi",
                        new[]
                        {
                            new StorePublicDayHoursDto(DayOfWeek.Monday, false,
                                new[] { new BranchHoursIntervalDto(new TimeOnly(9, 0), new TimeOnly(17, 0)) }),
                            new StorePublicDayHoursDto(DayOfWeek.Sunday, true,
                                Array.Empty<BranchHoursIntervalDto>())
                        }),
                    // Multiple delivery zones populated so its nested keys
                    // are pinned by this allow-list too.
                    DeliveryZones: new[]
                    {
                        new StorePublicDeliveryZoneDto("Main Market", "circle", null, 5m)
                    })
            },
            Theme: new StorefrontThemeConfig("modern", "navy", "olive", true, true,
                new[] { "menu", "about" }, 1));

        using var document = JsonDocument.Parse(JsonSerializer.Serialize(profile));
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Collect(JsonElement element)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var property in element.EnumerateObject())
                    {
                        keys.Add(property.Name);
                        Collect(property.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) Collect(item);
                    break;
            }
        }
        Collect(document.RootElement);

        var allowed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // profile
            "slug", "name", "businessType", "descriptionShort", "descriptionFull", "logoUrl", "coverUrl",
            "phone", "whatsAppNumber", "websiteUrl", "digitalMenuEnabled", "branches",
            "hasPublishedPrivacyPolicy", "hasPublishedOrderingTerms",
            // D-125 (B-08): the store-wide tax rate joins the allow-list.
            "taxRatePercent",
            // Integration lane 2026-12-10: the service-charge rate joins
            // the allow-list on the tax rate's precedent.
            "serviceChargeRatePercent",
            // Q-16 (L10-10): store currency display seam.
            "currency",
            // Completion program (A5a): the published theme config joins
            // the allow-list — the theme object itself plus its eight
            // allow-listed fields (never the draft: it is not serialized
            // here at all).
            "theme", "template", "primaryColor", "accentColor",
            // Phase 0: showCover moved to the profile (branding regime);
            // showBranches/inert sections removed; v is the config version.
            "showCover", "showHours", "showAbout", "sectionOrder", "v",
            "email", "facebookUrl", "instagramUrl", "tiktokUrl", "youtubeUrl", "announcementText",
            // branch
            "code", "isMain", "address", "latitude", "longitude", "availability", "channels",
            // D-125 (B-08): the branch's delivery fee + radius join the allow-list.
            "deliveryFeeAmount", "deliveryRadiusKm", "deliveryAreaType", "deliveryPolygon",
            // Multiple delivery zones (2026-12-16): active areas only,
            // name + shape + geometry, never ids.
            "deliveryZones", "shapeType", "polygon", "radiusKm",
            // address
            "country", "province", "district", "city", "locality", "street", "building", "landmark", "postalCode",
            // availability + interval (E-10 special/spill/upcoming keys,
            // OB-14 pause joins the allow-list)
            "isOpen", "todayIntervals", "nextOpeningUtc", "nextClosingUtc", "opensAt", "closesAt",
            "todayHasSpecialHours", "openFromPreviousDay", "currentInterval", "upcomingSpecial", "date",
            "isPaused", "pausedUntilUtc",
            // channels
            "dineIn", "takeaway", "whatsAppOrdering", "delivery",
            // Q-02 (D-171): composed handoff eligibility boolean.
            "whatsAppHandoffEnabled",
            // Delivery-channel pause (2027-01-02): plain branch state.
            "deliveryPaused",
            // D-146B payment methods
            "paymentMethods", "cashAtCounter", "cashOnDelivery", "manualTransfer",
            // GloriaFood mission 2026-12-13 weekly hours table
            "weeklyHours", "timezone", "days", "day", "isClosed", "intervals"
        };
        var unexpected = keys.Where(k => !allowed.Contains(k)).ToArray();
        Assert.True(unexpected.Length == 0,
            $"Serialized profile carries non-allow-listed keys: {string.Join(", ", unexpected)}");

        // And the forbidden names explicitly (STR-API-002): none may appear
        // even if a future allow-list edit gets sloppy.
        foreach (var forbidden in new[]
                 {
                     "id", "tenantId", "storeId", "branchId", "status", "isPublic",
                     "isEntitled", "isConfigured", "tenant", "audit", "actor",
                     "token", "hash", "reason", "concurrencyStamp", "createdAtUtc", "updatedAtUtc"
                 })
            Assert.DoesNotContain(keys, k => string.Equals(k, forbidden, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_alias_set_is_touched_only_by_the_service_and_the_resolver()
    {
        var storeDir = Path.Combine(RepoRoot().FullName, "CoreKit.Store");
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            // The DbContext belongs on the list by the ST-06/ST-08 convention
            // (the CI #171 fix): it declares the DbSet and configures the
            // relationship (HasMany(x => x.SlugAliases)) — it never queries
            // the set. The original ST-09 list omitted it and flagged the
            // declaration file itself as an offender.
            Path.Combine("Persistence", "StoreDbContext.cs"),
            Path.Combine("Services", "StoreService.cs"),
            Path.Combine("Services", "StoreResolver.cs")
        };
        var offenders = ProductionFiles(storeDir)
            .Where(path => File.ReadAllText(path).Contains(".SlugAliases", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(storeDir, path))
            .Where(rel => !allowed.Contains(rel))
            .ToArray();
        Assert.True(offenders.Length == 0,
            $"SlugAliases DbSet accessed outside the anchored files: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void Integration_consumes_the_public_profile_only_in_the_sanctioned_mappings()
    {
        var integrationDir = Path.Combine(RepoRoot().FullName, "Dastarkhwan.Integration");
        var consumers = ProductionFiles(integrationDir)
            .Where(path => File.ReadAllText(path).Contains("IStorePublicProfile", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(integrationDir, path))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
        // The storefront mapping (ST-09) and the Orders public-receipt
        // handler (D-119: the receipt's StoreName is composed from the
        // profile at the endpoint, the one place a display name may enter
        // an Orders surface). Any THIRD consumer fails this pin.
        // B9: Orders receipt/WhatsApp handlers moved to the receipt
        // identity (survives unpublishing); only the storefront mapping
        // consumes the public profile now.
        Assert.Equal(new[]
        {
            Path.Combine("Endpoints", "StoreEndpointExtensions.cs")
        }, consumers);
    }

    [Fact]
    public void The_digital_menu_literal_lives_only_in_the_contracts_constants()
    {
        var root = RepoRoot().FullName;
        var offenders = new List<string>();
        foreach (var project in new[] { "CoreKit.Store", "CoreKit.Store.Contracts", "Dastarkhwan.Integration" })
        {
            foreach (var path in ProductionFiles(Path.Combine(root, project)))
            {
                if (File.ReadAllText(path).Contains("store.digital_menu", StringComparison.Ordinal)
                    && !(project == "CoreKit.Store.Contracts" && Path.GetFileName(path) == "StoreContracts.cs"))
                    offenders.Add(Path.GetRelativePath(root, path));
            }
        }
        Assert.True(offenders.Count == 0,
            $"store.digital_menu literal outside StoreContracts.cs: {string.Join(", ", offenders)}");
    }

    [Fact]
    public void The_storefront_mapping_hands_handlers_only_the_public_profile_and_marks_every_route_anonymous_no_store()
    {
        var path = Path.Combine(RepoRoot().FullName, "Dastarkhwan.Integration",
            "Endpoints", "StoreEndpointExtensions.cs");
        var source = File.ReadAllText(path);
        var start = source.IndexOf("public static IEndpointRouteBuilder MapStorefront", StringComparison.Ordinal);
        var end = source.IndexOf("private static IResult StorefrontNotFound", StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start, "MapStorefront / StorefrontNotFound not found in the expected shape.");
        var region = source[start..end];

        // The handler discipline (STR-SEC-017 / STR-API-004): only the public
        // profile surface is injected — never the tenant-guarded service and
        // never the trusted id-based resolvers, whose inputs must not be
        // request data.
        Assert.Contains("IStorePublicProfile", region, StringComparison.Ordinal);
        Assert.DoesNotContain("IStoreService", region, StringComparison.Ordinal);
        Assert.DoesNotContain("IStoreResolver", region, StringComparison.Ordinal);
        Assert.DoesNotContain("IBranchResolver", region, StringComparison.Ordinal);
        Assert.DoesNotContain("IStoreAvailability", region, StringComparison.Ordinal);
        Assert.DoesNotContain("ITableContextResolver", region, StringComparison.Ordinal);
        // Anonymous is opted into per endpoint, the public rate-limit policy
        // rides every route, and no authorization requirement sneaks in.
        // Customer policies add one published policy route to the four
        // established profile, branch-list and menu routes.
        // routes ride the same discipline and are handed only
        // ICatalogPublicMenu.
        Assert.Equal(5, region.Split(".AllowAnonymous()").Length - 1);
        Assert.Equal(5, region.Split("RequireRateLimiting(StorePublicPolicy)").Length - 1);
        Assert.DoesNotContain("RequireAuthorization", region, StringComparison.Ordinal);
        Assert.DoesNotContain("RequireAccessPermission", region, StringComparison.Ordinal);
        // The no-store cache posture is pinned on this surface (STR-NFR-004).
        Assert.Contains("\"no-store\"", region, StringComparison.Ordinal);
    }

    [Fact]
    public void The_generic_storefront_failure_shape_exists_in_exactly_one_place()
    {
        var integrationDir = Path.Combine(RepoRoot().FullName, "Dastarkhwan.Integration");
        var offenders = ProductionFiles(integrationDir)
            .Where(path => File.ReadAllText(path).Contains("StorefrontNotFound", StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(integrationDir, path))
            .ToArray();
        Assert.Equal(new[] { Path.Combine("Endpoints", "StoreEndpointExtensions.cs") }, offenders);
    }
}
