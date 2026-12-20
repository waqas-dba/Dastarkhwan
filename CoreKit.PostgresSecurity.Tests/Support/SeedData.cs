namespace CoreKit.PostgresSecurity.Tests.Support;

/// <summary>
/// The two-tenant fixture every scenario runs against (RLS plan §7): tenants A and B, each
/// with a store, a branch, a catalog (product, menu, item, modifier chain, published
/// snapshot), a subscription with an invoice and line, an order with its item /
/// modifier / history / payment children and its number counter, Tenant-registry
/// rows, and Access rows in tenant and platform scopes. Inserted as the owner
/// before any scenario runs; the scenarios themselves connect as <c>dastarkhwan_app</c>.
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
    public static readonly Guid BranchTableA = Guid.Parse("32000000-0000-0000-0000-00000000000a");
    public static readonly Guid BranchTableQrA = Guid.Parse("33000000-0000-0000-0000-00000000000a");
    public static readonly Guid StoreQrA = Guid.Parse("34000000-0000-0000-0000-00000000000a");
    public static readonly Guid StoreQrB = Guid.Parse("34000000-0000-0000-0000-00000000000b");

    /// <summary>Syntactically valid store-QR token hashes for the seeded
    /// rows (D-134): the table's check constraint pins length = 64, and the
    /// two scopes' partial uniques allow exactly one Active row each.</summary>
    public const string StoreQrTokenHashA =
        "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    public const string StoreQrTokenHashB =
        "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc";

    /// <summary>A syntactically valid QR token hash for the seeded row: the
    /// table's check constraint pins length("TokenHash") = 64.</summary>
    public const string BranchTableQrTokenHashA =
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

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

    public static readonly Guid OrderA = Guid.Parse("70000000-0000-0000-0000-00000000000a");
    public static readonly Guid OrderB = Guid.Parse("70000000-0000-0000-0000-00000000000b");
    public static readonly Guid OrderItemA = Guid.Parse("71000000-0000-0000-0000-00000000000a");
    public static readonly Guid OrderItemModifierA = Guid.Parse("72000000-0000-0000-0000-00000000000a");
    public static readonly Guid OrderPaymentA = Guid.Parse("73000000-0000-0000-0000-00000000000a");
    public static readonly Guid OrderNotificationA = Guid.Parse("74000000-0000-0000-0000-00000000000a");
    public static readonly Guid OrderNotificationB = Guid.Parse("74000000-0000-0000-0000-00000000000b");

    public static readonly Guid RoleTenantA = Guid.Parse("60000000-0000-0000-0000-00000000000a");
    public static readonly Guid RolePlatform = Guid.Parse("60000000-0000-0000-0000-0000000000ff");
    // Phase 2 Lane B: branch-scoped Access rows (D-153) + activation
    // tokens (D-154), one set per tenant/branch.
    public static readonly Guid RoleBranchA = Guid.Parse("61000000-0000-0000-0000-00000000000a");
    public static readonly Guid RoleBranchB = Guid.Parse("61000000-0000-0000-0000-00000000000b");
    public static readonly Guid EmployeeUserA = Guid.Parse("21000000-0000-0000-0000-00000000000a");
    public static readonly Guid EmployeeUserB = Guid.Parse("21000000-0000-0000-0000-00000000000b");
    public static readonly Guid ActivationTokenA = Guid.Parse("22000000-0000-0000-0000-00000000000a");
    public static readonly Guid ActivationTokenB = Guid.Parse("22000000-0000-0000-0000-00000000000b");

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
        INSERT INTO store."STO_Branches" ("Id","TenantId","StoreId","Name","Code","Status","Country","Timezone","IsMain","DineInEnabled","TakeawayEnabled","WhatsAppOrderingEnabled","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{BranchA}','{TenantA}','{StoreA}','Main A','main','Active','PK','Asia/Karachi',true,true,true,true,{Now},'{Stamp}'),
          ('{BranchB}','{TenantB}','{StoreB}','Main B','main','Active','PK','Asia/Karachi',true,true,true,true,{Now},'{Stamp}');
        INSERT INTO delivery."DEL_BranchDeliverySettings" ("Id","TenantId","BranchId","Enabled","FeeAmount","AreaType","CreatedAtUtc","ConcurrencyStamp") VALUES
          (gen_random_uuid(),'{TenantA}','{BranchA}',false,0,'radius',{Now},'{Stamp}'),
          (gen_random_uuid(),'{TenantB}','{BranchB}',false,0,'radius',{Now},'{Stamp}');
        INSERT INTO printing."PRN_BranchPrintSettings" ("Id","TenantId","BranchId","ReceiptPrintingEnabled","KitchenPrintingEnabled","ShowLogoOnReceipt","ReceiptFooterText","CreatedAtUtc","ConcurrencyStamp") VALUES
          (gen_random_uuid(),'{TenantA}','{BranchA}',true,false,true,'Shukriya',{Now},'{Stamp}'),
          (gen_random_uuid(),'{TenantB}','{BranchB}',true,true,true,NULL,{Now},'{Stamp}');
        INSERT INTO printing."PRN_PrintingAuditLogs" ("Id","TenantId","BranchId","Operation","EntityType","EntityId","ActorId","OccurredAtUtc") VALUES
          (gen_random_uuid(),'{TenantA}','{BranchA}','branch.print_settings_updated','branch','{BranchA}',NULL,{Now});
        INSERT INTO store."STO_StoreSlugAliases" ("Id","StoreId","OldSlug","CreatedAtUtc") VALUES
          (gen_random_uuid(),'{StoreA}','store-a-old',{Now});
        INSERT INTO store."STO_BranchTables" ("Id","BranchId","Name","NormalizedName","IsActive","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{BranchTableA}','{BranchA}','Table 1','TABLE 1',true,{Now},'{Stamp}');
        INSERT INTO store."STO_BranchTableQrs" ("Id","BranchId","TableId","TokenHash","Status","CreatedAtUtc") VALUES
          ('{BranchTableQrA}','{BranchA}','{BranchTableA}','{BranchTableQrTokenHashA}','Active',{Now});
        INSERT INTO store."STO_StoreQrs" ("Id","StoreId","BranchId","Scope","TokenHash","Status","CreatedAtUtc") VALUES
          ('{StoreQrA}','{StoreA}',NULL,'Store','{StoreQrTokenHashA}','Active',{Now}),
          ('{StoreQrB}','{StoreB}','{BranchB}','Branch','{StoreQrTokenHashB}','Active',{Now});
        INSERT INTO store."STO_StorefrontConfigs" ("Id","TenantId","StoreId","DraftJson","PublishedJson","CreatedAtUtc","ConcurrencyStamp") VALUES
          (gen_random_uuid(),'{TenantA}','{StoreA}','seed-draft','seed-published',{Now},'{Stamp}'),
          (gen_random_uuid(),'{TenantB}','{StoreB}',NULL,NULL,{Now},'{Stamp}');
        INSERT INTO store."STO_StoreDomains" ("Id","TenantId","StoreId","Host","VerificationTokenHash","Status","IsPrimary","CreatedAtUtc","ConcurrencyStamp") VALUES
          (gen_random_uuid(),'{TenantA}','{StoreA}','shop-a.example.com','dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd','Active',true,{Now},'{Stamp}'),
          (gen_random_uuid(),'{TenantB}','{StoreB}','shop-b.example.com','eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee','Pending',false,{Now},'{Stamp}');

        INSERT INTO catalog."CAT_Products" ("Id","TenantId","StoreId","Name","Currency","BasePrice","IsActive","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{ProductA}','{TenantA}','{StoreA}','Burger A','PKR',500,true,{Now},'{Stamp}'),
          ('{ProductB}','{TenantB}','{StoreB}','Burger B','PKR',700,true,{Now},'{Stamp}');
        INSERT INTO catalog."CAT_Menus" ("Id","TenantId","StoreId","Name","Status","DisplayOrder","IsDefault","PublishedVersion","Version","PublishedSnapshotId","PublishedAtUtc","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{MenuA}','{TenantA}','{StoreA}','Menu A','Draft',0,true,1,1,'{PublishedMenuA}',{Now},{Now},'{Stamp}'),
          ('{MenuB}','{TenantB}','{StoreB}','Menu B','Draft',0,true,0,1,NULL,NULL,{Now},'{Stamp}');
        INSERT INTO catalog."CAT_MenuItems" ("Id","MenuId","ProductId","Price","IsAvailable","DisplayOrder","DineIn","Takeaway","Delivery","WhatsAppOrdering","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{MenuItemA}','{MenuA}','{ProductA}',500,true,0,true,true,false,false,{Now},'{Stamp}'),
          ('{MenuItemB}','{MenuB}','{ProductB}',700,true,0,true,true,false,false,{Now},'{Stamp}');
        INSERT INTO catalog."CAT_ModifierGroups" ("Id","TenantId","StoreId","ProductId","Name","IsActive","IsRequired","MinSelections","MaxSelections","DisplayOrder","CreatedAtUtc","ConcurrencyStamp") VALUES
          ('{ModifierGroupA}','{TenantA}','{StoreA}','{ProductA}','Extras A',true,false,0,3,0,{Now},'{Stamp}');
        INSERT INTO catalog."CAT_ProductModifierGroups" ("Id","ProductId","GroupId","DisplayOrder","CreatedAtUtc","ConcurrencyStamp") VALUES
          (gen_random_uuid(),'{ProductA}','{ModifierGroupA}',0,{Now},'{Stamp}');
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
        INSERT INTO subscription."SUB_Plans" ("Id","Code","Name","Status","Visibility","DisplayOrder","Recommended","CreatedAtUtc") VALUES
          ('{Plan}','standard','Standard','Active','Public',0,true,{Now});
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

        INSERT INTO orders."ORD_Orders" ("Id","TenantId","StoreId","BranchId","OrderNumber","Channel","OrderType","OrderStatus","PaymentStatus","FulfillmentStatus","CustomerName","CustomerPhone","Subtotal","DeliveryCharge","Total","Currency","AmountPaid","IdempotencyKey","IdempotencyFingerprint","ConcurrencyStamp","CreatedAtUtc","UpdatedAtUtc") VALUES
          ('{OrderA}','{TenantA}','{StoreA}','{BranchA}','DK-main-20261201-0001','Staff','Takeaway','Confirmed','Paid','AwaitingPickup','Customer A','03001234567',500,0,500,'PKR',500,'seed-order-a','seed-fingerprint-a','{Stamp}',{Now},{Now}),
          ('{OrderB}','{TenantB}','{StoreB}','{BranchB}','DK-main-20261201-0001','Website','Takeaway','PendingConfirmation','Unpaid','AwaitingPickup','Customer B','03007654321',700,0,700,'PKR',0,'seed-order-b','seed-fingerprint-b','{Stamp}',{Now},{Now});
        INSERT INTO orders."ORD_OrderItems" ("Id","OrderId","MenuItemId","ProductName","Quantity","UnitPrice","LineTotal") VALUES
          ('{OrderItemA}','{OrderA}','{MenuItemA}','Burger A',1,500,500);
        INSERT INTO orders."ORD_OrderItemModifiers" ("Id","OrderItemId","ModifierId","ModifierName","PriceDelta") VALUES
          ('{OrderItemModifierA}','{OrderItemA}','{ModifierA}','Extra cheese',50);
        INSERT INTO orders."ORD_OrderStatusHistory" ("Id","OrderId","FromStatus","ToStatus","ActorUserId","ActorKind","CreatedAtUtc") VALUES
          (gen_random_uuid(),'{OrderA}','PendingConfirmation','Confirmed','{UserA}','Staff',{Now});
        INSERT INTO orders."ORD_OrderPayments" ("Id","OrderId","Method","Amount","Status","RecordedByUserId","IdempotencyKey","CreatedAtUtc") VALUES
          ('{OrderPaymentA}','{OrderA}','Cash',500,'Paid','{UserA}','seed-payment-a',{Now});
        INSERT INTO orders."ORD_OrderCounters" ("TenantId","BranchId","BusinessDate","LastSequence") VALUES
          ('{TenantA}','{BranchA}',DATE '2026-12-01',1),
          ('{TenantB}','{BranchB}',DATE '2026-12-01',1);
        INSERT INTO orders."ORD_OrderNotifications" ("Id","TenantId","Kind","OrderId","OrderNumber","BranchId","Channel","OrderType","Total","Currency","CreatedAtUtc") VALUES
          ('{OrderNotificationA}','{TenantA}','NewOrder','{OrderA}','DK-main-20261201-0001','{BranchA}','Staff','Takeaway',500,'PKR',{Now}),
          ('{OrderNotificationB}','{TenantB}','NewOrder','{OrderB}','DK-main-20261201-0001','{BranchB}','Website','Takeaway',700,'PKR',{Now});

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
        INSERT INTO access."ACCESS_Roles" ("Id","ScopeType","ScopeId","Name","NormalizedName","CreatedAt","ConcurrencyStamp") VALUES
          ('{RoleBranchA}','branch','{BranchA}','Cashier','CASHIER',{Now},'{Stamp}'),
          ('{RoleBranchB}','branch','{BranchB}','Cashier','CASHIER',{Now},'{Stamp}');
        INSERT INTO access."ACCESS_RolePermissions" ("RoleId","Permission") VALUES
          ('{RoleBranchA}','orders.create'),
          ('{RoleBranchB}','orders.create');
        INSERT INTO access."ACCESS_Assignments" ("RoleId","UserId","ScopeType","ScopeId","MembershipGeneration","AssignedAt") VALUES
          ('{RoleBranchA}','{UserA}','branch','{BranchA}',1,{Now}),
          ('{RoleBranchB}','{UserA}','branch','{BranchB}',1,{Now});
        INSERT INTO access."ACCESS_AuditEntries" ("Id","ScopeType","ScopeId","Action","ActorType","ActorUserId","OccurredAt") VALUES
          (gen_random_uuid(),'branch','{BranchA}','seed.branch.a','User','{UserA}',{Now}),
          (gen_random_uuid(),'branch','{BranchB}','seed.branch.b','User','{UserA}',{Now});
        INSERT INTO access."CacheInvalidations" ("Id","ScopeType","ScopeId","OccurredAt") VALUES
          (gen_random_uuid(),'branch','{BranchA}',{Now}),
          (gen_random_uuid(),'branch','{BranchB}',{Now});
        INSERT INTO identity."Identity_Users" ("Id","Email","NormalizedEmail","PasswordHash","DisplayName","IsActive","EmailConfirmed","CreatedAt") VALUES
          ('{EmployeeUserA}','employee-a@example.com','EMPLOYEE-A@EXAMPLE.COM','seed-hash','Employee A',true,false,{Now}),
          ('{EmployeeUserB}','employee-b@example.com','EMPLOYEE-B@EXAMPLE.COM','seed-hash','Employee B',true,false,{Now});
        INSERT INTO identity."Identity_AccountActivationTokens" ("Id","UserId","TenantId","CreatedByUserId","TokenHash","CreatedAt","ExpiresAt") VALUES
          ('{ActivationTokenA}','{EmployeeUserA}','{TenantA}','{UserA}','seed-activation-hash-a',{Now},{Now} + interval '72 hours'),
          ('{ActivationTokenB}','{EmployeeUserB}','{TenantB}','{UserA}','seed-activation-hash-b',{Now},{Now} + interval '72 hours');
        """;

        await using var connection = await db.OpenOwnerAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
