#!/usr/bin/env bash
# Dastarkhwan — apply EF Core migrations for all twelve module contexts in
# the ONE enforced order (audit F-03; docs/deployment/DEPLOYMENT.md §3).
#
# Order is load-bearing: Delivery's Initial migration backfills delivery
# settings/jobs/history from the legacy Store/Orders columns, and the
# later Store/Orders migrations DROP those columns. Running Store/Orders
# first succeeds silently and loses that data (scratch-verified).
# Printing likewise backfills branch print policy from the Store print
# columns its later Store migration drops (D-173) — Printing BEFORE Store.
# This mirrors StartupComposition.ValidateDatabaseAsync (Development).
#
# Usage (owner role; ConnectionStrings__Default must be set):
#   export ConnectionStrings__Default="Host=db;Port=5432;Database=dastarkhwan_db;Username=dastarkhwan;Password=..."
#   bash scripts/migrate.sh
# Requires dotnet + dotnet-ef on PATH. Exits non-zero on first failure.
set -euo pipefail
# F-12: several migrations are irreversible (column drops incl. Urdu
# values, manual-transfer). Take a verified backup BEFORE running this
# against any database that matters; Down migrations are not a restore
# path in production — restore the backup instead.
cd "$(dirname "$0")/.."

if [ -z "${ConnectionStrings__Default:-}" ]; then
  echo "ERROR: ConnectionStrings__Default is not set (owner role). See docs/deployment/DEPLOYMENT.md §3." >&2
  exit 1
fi

migrate() {
  local project="$1" context="$2"
  echo "==> $context ($project)"
  dotnet ef database update \
    --project "$project" \
    --startup-project "$project" \
    --context "$context"
}

migrate CoreKit.Identity/CoreKit.Identity.csproj         IdentityDbContext
migrate CoreKit.Tenant/CoreKit.Tenant.csproj             TenantDbContext
migrate CoreKit.Access/CoreKit.Access.csproj             AccessDbContext
migrate CoreKit.Subscription/CoreKit.Subscription.csproj SubscriptionDbContext
# Delivery BEFORE Store/Orders (backfill-then-drop, above).
migrate CoreKit.Delivery/CoreKit.Delivery.csproj         DeliveryDbContext
# Printing BEFORE Store (backfill-then-drop, D-173).
migrate CoreKit.Printing/CoreKit.Printing.csproj         PrintingDbContext
migrate CoreKit.Store/CoreKit.Store.csproj               StoreDbContext
migrate CoreKit.Catalog/CoreKit.Catalog.csproj           CatalogDbContext
migrate CoreKit.Orders/CoreKit.Orders.csproj             OrdersDbContext
# Payments LAST: initial migration backfills COD rows from delivery orders.
migrate CoreKit.Payments/CoreKit.Payments.csproj         PaymentsDbContext
# FeatureFlags (VER-02): additive, order-free.
migrate CoreKit.FeatureFlags/CoreKit.FeatureFlags.csproj FeatureFlagsDbContext
# Notifications: additive, order-free (own schema, no backfill).
migrate CoreKit.Notifications/CoreKit.Notifications.csproj NotificationsDbContext

echo "All twelve contexts migrated."
