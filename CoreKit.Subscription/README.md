# CoreKit.Subscription (M6)

Subscription is a backend module in the Dastarkhwan modular monolith. It owns plan configuration and versions, feature definitions, tenant subscriptions and overrides, invoices, manual payments, audit records, and lifecycle processing. `CoreKit.Subscription.Contracts` is the public boundary for Integration and other modules.

## Request flow

- Tenant requests use the trusted `ICurrentTenant` context. Tenant IDs in request bodies do not select the tenant.
- Platform administration is mapped under the existing host-restricted `PlatformBearer` group and protected with Access platform permissions.
- `ISubscriptionEntitlementReader` is the server-side contract for checking a feature, numeric limit, or subscription status. Missing, expired, suspended, or unknown entitlements deny access.
- `SubscriptionLifecycleWorker` runs in the existing web host. It processes bounded batches, records audit transitions, and can retry due work without creating duplicate renewal invoices.

## Implemented MVP

- Standard and private plans with immutable published versions and draft editing.
- Fixed monthly and annual prices, one configured currency per version, trial and grace periods.
- Boolean/numeric entitlements with explicit unlimited values and tenant overrides.
- Tenant plan request, platform assignment, scheduled plan changes (cancellable before they apply), cancellation (undoable while still scheduled), suspension, reactivation, and trial extension.
- Invoices, exact-balance manual payment submission, idempotency, platform approval/rejection, and audit history.
- Tenant APIs under `/subscription`; platform APIs under `/platform/subscriptions`.
- Subscription-owned PostgreSQL schema `subscription` and migration history table `subscription.__SubscriptionMigrationsHistory`.

Payment-proof file uploads are deferred because the application does not yet provide a secure file-storage contract. Usage billing, proration, discounts/credits, advanced tax, multiple currencies, and automatic payment are also outside this MVP pending approved commercial rules. Customer order payments remain a separate M10 concern.

## Persistence and verification

Generate and review migrations from this project using the configured design-time connection variable. The connection value must target a positively identified development database before applying migrations. Do not apply the generated SQL as part of a source-only review.

```powershell
$env:ConnectionStrings__Default = '<development connection string>'
dotnet ef migrations has-pending-model-changes --project CoreKit.Subscription/CoreKit.Subscription.csproj --startup-project CoreKit.Subscription/CoreKit.Subscription.csproj --context CoreKit.Subscription.Persistence.SubscriptionDbContext
dotnet ef migrations script 0 --project CoreKit.Subscription/CoreKit.Subscription.csproj --startup-project CoreKit.Subscription/CoreKit.Subscription.csproj --context CoreKit.Subscription.Persistence.SubscriptionDbContext
dotnet test CoreKit.Subscription.Tests/CoreKit.Subscription.Tests.csproj
```

Focused tests use SQLite in-memory. They verify application behavior and do not replace a PostgreSQL migration/integration check.
