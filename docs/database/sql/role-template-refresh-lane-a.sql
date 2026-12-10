-- Role-template refresh, lane A (D-146A, 2026-12-10)
-- =====================================================
-- Stock role templates changed in code (ServiceComposition):
--   Kitchen  + store.view        (kitchen queue needs the branch list)
--   Cashier  + orders.create, store.view, catalog.view
--            (ring up a counter sale; sales.create enforced nothing)
-- Templates are provision-once, so EXISTING tenants' roles do not pick
-- these grants up. This script is the additive, idempotent one-time
-- refresh for existing tenant-scope Kitchen/Cashier roles, following the
-- D-122 launch-pack precedent. Run once per database, as the migration /
-- owner role. Applying it to production needs the owner's separate
-- approval (AGENTS.md section 4) — this file only prepares it.
--
-- Accepted trade-off (same as D-122): a tenant that deliberately removed
-- one of these grants from its Kitchen/Cashier role gets it back.
-- Deliberately NOT done here: removing legacy sales.create/sales.refund
-- from existing roles. They authorize no production endpoint, and
-- revoking tenant-owned grants is the tenant's decision.
--
-- Schema/table names verified against CoreKit.Access persistence
-- (AccessDbContext: schema "access", ACCESS_Roles / ACCESS_RolePermissions,
-- tenant scope type "tenant").

BEGIN;

INSERT INTO access."ACCESS_RolePermissions" ("RoleId", "Permission")
SELECT r."Id", p.permission
FROM access."ACCESS_Roles" r
CROSS JOIN (VALUES ('store.view')) AS p(permission)
WHERE r."ScopeType" = 'tenant'
  AND r."NormalizedName" = 'KITCHEN'
ON CONFLICT ("RoleId", "Permission") DO NOTHING;

INSERT INTO access."ACCESS_RolePermissions" ("RoleId", "Permission")
SELECT r."Id", p.permission
FROM access."ACCESS_Roles" r
CROSS JOIN (VALUES ('orders.create'), ('store.view'), ('catalog.view')) AS p(permission)
WHERE r."ScopeType" = 'tenant'
  AND r."NormalizedName" = 'CASHIER'
ON CONFLICT ("RoleId", "Permission") DO NOTHING;

COMMIT;
