namespace CoreKit.PostgresSecurity.Tests.Support;

/// <summary>
/// The two-tenant fixture every scenario runs against (RLS plan §7): tenants A and B, each
/// with a store, a branch, a catalog (product, menu, item, modifier chain, published
/// snapshot), a subscription with an invoice and line, Tenant-registry rows, and Access
/// rows in tenant and platform scopes. Inserted as the owner before any scenario runs;
/// the scenarios themselves connect as <c>dastarkhwan_app</c>.
/// </summary>
public static class SeedData
{
    public static readonly Guid TenantA = Guid.Parse("10000000-0000-0000-0000-00000000000a");
    public static readonly Guid TenantB = Guid.Parse("10000000-0000-0000-0000-00000000000b");
    public static readonly Guid UserA = Guid.Parse("20000000-0000-0000-0000-00000000000a");
    public static readonly Guid PlatformUser = Guid.Parse("20000000-0000-0000-0000-0000000000ff");
    public static readonly Guid PlatformScopeId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    public static readonly Guid StoreA = Guid.Parse("30000000-0000-0000-0000-00000000000a");
    public static readonly Guid StoreB = Guid.Parse("30000000-0000-0000-0000-00000000000b");
    public static readonly Guid BranchA = Guid.Parse("31000000-0000-0000-0000-00000000000a");
    public static readonly Guid BranchB = Guid.Parse("31000000-0000-0000-0000-00000000000b");

    public static readonly Guid ProductA = Guid.Parse("40000000-0000-0000-0000-00000000000a");
    public static readonly Guid ProductB = Guid.Parse("40000000-0000-0000-0000-00000000000b");
    public static readonly Guid MenuA = Guid.Parse("41000000-0000-0000-0000-00000000000a");
    public static readonly Guid MenuB = Guid.Parse("41000000-0000-0000-0000-00000000000b");
    public static readonly Guid MenuItemA = Guid.Parse("42000000-0000-0000-0000-00000000000a");
    public static readonly Guid MenuItemB = Guid.Parse("42000000-0000-0000-0000-00000000000b");
    public static readonly Guid ModifierGroupA = Guid.Parse("43000000-0000-0000-0000-00000000000a");
    public static readonly Guid ModifierA = Guid.Parse("44000000-0000-0000-0000-00000000000a");
    public static readonly Guid PublishedMenuA = Guid.Parse("45000000-0000-0000-0000-00000000000a");
    public static readonly Guid OverrideA = Guid.Parse("46000000-0000-0000-0000-00000000000a");

    public static readonly Guid Plan = Guid.Parse("50000000-0000-0000-0000-000000000001");
    public static readonly Guid PlanVersion = Guid.Parse("50000000-0000-0000-0000-000000000002");
    public static readonly Guid SubscriptionA = Guid.Parse("51000000-0000-0000-0000-00000000000a");
    public static readonly Guid SubscriptionB = Guid.Parse("51000000-0000-0000-0000-00000000000b");
    public static readonly Guid InvoiceA = Guid.Parse("52000000-0000-0000-0000-00000000000a");
    public static readonly Guid InvoiceB = Guid.Parse("52000000-0000-0000-0000-00000000000b");
    public static readonly Guid InvoiceLineA = Guid.Parse("53000000-0000-0000-0000-00000000000a");

    public static readonly Guid RoleTenantA = Guid.Parse("60000000-0000-0000-0000-00000000000a");
    public static readonly Guid RolePlatform = Guid.Parse("60000000-0000-0000-0000-0000000000ff");

    private const string Now = "TIMESTAMPTZ '2026-12-01 00:00:00+00'";
    private const string Stamp = "00000000-0000-0000-0000-0000000000aa";

    public static async Task SeedAsync(ScratchDatabase db)
    {
        var sql = $"""
        INSERT INTO tenant."TENANT_Tenants" ("Id","Name","NormalizedName","Status","CreatedAt","StatusChangedAt","ConcurrencyStamp","LastEventSequence") VALUES
          ('{TenantA}','Tenant A','TENANT A','Active',{Now},{Now},'{Stamp}',0),
          ('{TenantB}','Tenant B','TENANT B','Active',{Now},{Now},'{Stamp}',0);
        INSERT INTO tenant."TENANT_Settings" ("TenantId","Key","Value","UpdatedAt") VALUES
          ('{TenantA}','general.timezone','Asia/Karachi',{Now}),
          ('{TenantB}','general.timezone','UTC',{Now});
        INSERT INTO tenant."TENANT_Members" ("TenantId","UserId","IsOwner","IsDefault","JoinedAt","MembershipGeneration") VALUES
          ('{TenantA}','{UserA}',true,true,{Now},1),
          ('{TenantB}','{UserA}',false,false,{Now},1);
        INSERT INTO tenant."TENANT_AuditEntries" ("Id","TenantId","Action","OccurredAt") VALUES
          (gen_random_uuid(),'{TenantA}','seed.a',{Now}),
          (gen_random_uuid(),'{TenantB}','seed.b',{Now});
        INSERT INTO tenant."TENANT_OutboxMessages" ("EventId","TenantId","Sequence","EventType","SchemaVersion","PayloadJson","Status","OccurredAt","CreatedAt","NextAttemptAt","AttemptCount") VALUES
          (gen_random_uuid(),'{TenantA}',1,'seed.event',1,'seed-payload','Pending',{Now},{Now},{Now},0),
          (gen_random_uuid(),'{TenantB}',1,'seed.event',1,'seed-payload','Pending',{Now},{Now},{Now},0);

        INSERT INTO store."STO_Stores" ("Id","TenantId","Name","Slug","Status","DefaultCurrency","DefaultLocale","IsPublic","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{StoreA}','{TenantA}','Store A','store-a','Active','PKR','en-PK',true,{Now},'{Stamp}'),
          ('{StoreB}','{TenantB}','Store B','store-b','Active','PKR','en-PK',true,{Now},'{Stamp}');
        INSERT INTO store."STO_Branches" ("Id","TenantId","StoreId","Name","Code","Status","Country","Timezone","IsMain","DineInEnabled","TakeawayEnabled","DeliveryEnabled","WhatsAppOrderingEnabled","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{BranchA}','{TenantA}','{StoreA}','Main A','main','Active','PK','Asia/Karachi',true,true,true,false,true,{Now},'{Stamp}'),
          ('{BranchB}','{TenantB}','{StoreB}','Main B','main','Active','PK','Asia/Karachi',true,true,true,false,true,{Now},'{Stamp}');
        INSERT INTO store."STO_StoreSlugAliases" ("Id","StoreId","OldSlug","CreatedAtUtc") VALUES
          (gen_random_uuid(),'{StoreA}','store-a-old',{Now});

        INSERT INTO catalog."CAT_Products" ("Id","TenantId","StoreId","Name","Currency","BasePrice","IsActive","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{ProductA}','{TenantA}','{StoreA}','Burger A','PKR',500,true,{Now},'{Stamp}'),
          ('{ProductB}','{TenantB}','{StoreB}','Burger B','PKR',700,true,{Now},'{Stamp}');
        INSERT INTO catalog."CAT_Menus" ("Id","TenantId","StoreId","Name","Status","DisplayOrder","IsDefault","PublishedVersion","Version","PublishedSnapshotId","PublishedAtUtc","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{MenuA}','{TenantA}','{StoreA}','Menu A','Draft',0,true,1,1,'{PublishedMenuA}',{Now},{Now},'{Stamp}'),
          ('{MenuB}','{TenantB}','{StoreB}','Menu B','Draft',0,true,0,1,NULL,NULL,{Now},'{Stamp}');
        INSERT INTO catalog."CAT_MenuItems" ("Id","MenuId","ProductId","Price","IsAvailable","DisplayOrder","DineIn","Takeaway","Delivery","WhatsAppOrdering","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{MenuItemA}','{MenuA}','{ProductA}',500,true,0,true,true,false,false,{Now},'{Stamp}'),
          ('{MenuItemB}','{MenuB}','{ProductB}',700,true,0,true,true,false,false,{Now},'{Stamp}');
        INSERT INTO catalog."CAT_ModifierGroups" ("Id","ProductId","Name","IsActive","IsRequired","MinSelections","MaxSelections","DisplayOrder","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{ModifierGroupA}','{ProductA}','Extras A',true,false,0,3,0,{Now},'{Stamp}');
        INSERT INTO catalog."CAT_Modifiers" ("Id","GroupId","Name","PriceDelta","IsActive","DisplayOrder","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{ModifierA}','{ModifierGroupA}','Extra cheese',50,true,0,{Now},'{Stamp}');
        INSERT INTO catalog."CAT_PublishedMenus" ("Id","TenantId","StoreId","MenuId","PublishedVersion","SourceDraftVersion","Content","PublishedAtUtc") VALUES
          ('{PublishedMenuA}','{TenantA}','{StoreA}','{MenuA}',1,1,'[1]'::jsonb,{Now});
        INSERT INTO catalog."CAT_BranchItemOverrides" ("Id","MenuItemId","BranchId","Price","IsAvailable","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{OverrideA}','{MenuItemA}','{BranchA}',450,true,{Now},'{Stamp}');

        -- SUB_Features is the catalogue root for the whole Subscription FK graph:
        -- SUB_PlanEntitlements."FeatureKey" and SUB_Overrides."FeatureKey" both reference
        -- it, and no migration seeds it (features are created by the platform through the
        -- CreateFeature API), so the fixture must create the row its override below
        -- references -- 'store.max_branches', the Numeric branch limit (unlimited plans
        -- are a designed case for this key, hence "UnlimitedAllowed").
        INSERT INTO subscription."SUB_Features" ("Key","Name","Type","Unit","Active","PubliclyDisplayed","UnlimitedAllowed","CreatedAtUtc") VALUES
          ('store.max_branches','Maximum branches','Numeric','branches',true,true,true,{Now});
        INSERT INTO subscription."SUB_Plans" ("Id","Code","Name","Category","Status","Visibility","DisplayOrder","Recommended","CreatedAtUtc") VALUES
          ('{Plan}','standard','Standard','Core','Active','Public',0,true,{Now});
        INSERT INTO subscription."SUB_PlanVersions" ("Id","PlanId","VersionNumber","Name","Status","MonthlyPrice","AnnualPrice","Currency","GracePeriodDays","TrialDays","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{PlanVersion}','{Plan}',1,'Standard v1','Published',1000,10000,'PKR',7,14,{Now},'{Stamp}');
        INSERT INTO subscription."SUB_Subscriptions" ("Id","TenantId","PlanId","PlanVersionId","PlanVersionNumber","PlanNameSnapshot","Status","BillingCycle","AgreedPrice","Currency","StartsAtUtc","CurrentPeriodStartsAtUtc","GracePeriodDays","GraceExtensionDays","ConcurrencyStamp") VALUES
          ('{SubscriptionA}','{TenantA}','{Plan}','{PlanVersion}',1,'Standard','Active','Monthly',1000,'PKR',{Now},{Now},7,0,'{Stamp}'),
          ('{SubscriptionB}','{TenantB}','{Plan}','{PlanVersion}',1,'Standard','Active','Monthly',1000,'PKR',{Now},{Now},7,0,'{Stamp}');
        INSERT INTO subscription."SUB_Invoices" ("Id","TenantId","SubscriptionId","Number","OperationKey","Purpose","Status","Currency","Subtotal","Total","Paid","PeriodStartUtc","PeriodEndUtc","IssuedAtUtc","DueAtUtc","ConcurrencyStamp") VALUES
          ('{InvoiceA}','{TenantA}','{SubscriptionA}','INV-0001','seed-op-1','Renewal','Issued','PKR',1000,1000,0,{Now},{Now},{Now},{Now},'{Stamp}'),
          ('{InvoiceB}','{TenantB}','{SubscriptionB}','INV-0002','seed-op-2','Renewal','Issued','PKR',1000,1000,0,{Now},{Now},{Now},{Now},'{Stamp}');
        INSERT INTO subscription."SUB_InvoiceLines" ("Id","InvoiceId","Description","Quantity","UnitPrice","Amount") VALUES
          ('{InvoiceLineA}','{InvoiceA}','Standard monthly',1,1000,1000);
        INSERT INTO subscription."SUB_Overrides" ("SubscriptionId","FeatureKey","NumericValue","Unlimited","UpdatedAtUtc","UpdatedBy") VALUES
          ('{SubscriptionA}','store.max_branches',3,false,{Now},'{UserA}');

        INSERT INTO access."ACCESS_Roles" ("Id","ScopeType","ScopeId","Name","NormalizedName","CreatedAt","ConcurrencyStamp") VALUES
          ('{RoleTenantA}','tenant','{TenantA}','Manager','MANAGER',{Now},'{Stamp}'),
          ('{RolePlatform}','platform','{PlatformScopeId}','Platform Ops','PLATFORM OPS',{Now},'{Stamp}');
        INSERT INTO access."ACCESS_RolePermissions" ("RoleId","Permission") VALUES
          ('{RoleTenantA}','store.view'),
          ('{RolePlatform}','access.roles.read');
        INSERT INTO access."ACCESS_Assignments" ("RoleId","UserId","ScopeType","ScopeId","MembershipGeneration","AssignedAt") VALUES
          ('{RoleTenantA}','{UserA}','tenant','{TenantA}',1,{Now});
        INSERT INTO access."ACCESS_PlatformMembers" ("PlatformId","UserId","JoinedAt","MembershipGeneration") VALUES
          ('{PlatformScopeId}','{PlatformUser}',{Now},1);
        INSERT INTO access."CacheInvalidations" ("Id","ScopeType","ScopeId","OccurredAt") VALUES
          (gen_random_uuid(),'tenant','{TenantA}',{Now}),
          (gen_random_uuid(),'platform','{PlatformScopeId}',{Now});
        """;

        await using var connection = await db.OpenOwnerAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
