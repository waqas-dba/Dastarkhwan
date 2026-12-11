-- Role-template refresh, B7 (2026-12-11)
-- ======================================
-- Stock role templates changed in code (ServiceComposition):
--   Manager  + kitchen.view, kitchen.update
--            (runs the shop day to day, kitchen queue included)
--   Cashier  + tables.view
--            (takes payment for table bills; table floor read-only)
-- Templates are provision-once, so EXISTING tenants' roles do not pick
-- these grants up. This script is the additive, idempotent one-time
-- refresh for existing tenant-scope Manager/Cashier roles, following the
-- role-template-refresh-lane-a.sql precedent. Run once per database, as
-- the migration / owner role. Applying it to production needs the
-- owner's separate approval — this file only prepares it; it has NOT
-- been applied.
--
-- Accepted trade-off (same as lane A): a tenant that deliberately removed
-- one of these grants from its Manager/Cashier role gets it back.
--
-- Schema/table names verified against CoreKit.Access persistence
-- (AccessDbContext: schema "access", ACCESS_Roles / ACCESS_RolePermissions,
-- tenant scope type "tenant").

BEGIN;

INSERT INTO access."ACCESS_RolePermissions" ("RoleId", "Permission")
SELECT r."Id", p.permission
FROM access."ACCESS_Roles" r
CROSS JOIN (VALUES ('kitchen.view'), ('kitchen.update')) AS p(permission)
WHERE r."ScopeType" = 'tenant'
  AND r."NormalizedName" = 'MANAGER'
ON CONFLICT ("RoleId", "Permission") DO NOTHING;

INSERT INTO access."ACCESS_RolePermissions" ("RoleId", "Permission")
SELECT r."Id", p.permission
FROM access."ACCESS_Roles" r
CROSS JOIN (VALUES ('tables.view')) AS p(permission)
WHERE r."ScopeType" = 'tenant'
  AND r."NormalizedName" = 'CASHIER'
ON CONFLICT ("RoleId", "Permission") DO NOTHING;

COMMIT;
