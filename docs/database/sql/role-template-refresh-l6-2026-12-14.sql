-- Role-template refresh, L6 backend essentials (2026-12-14)
-- ==========================================================
-- Stock role templates changed in code (ServiceComposition):
--   Manager  + billing.view
--            (customers/reports gate leg; also required by the subset
--            rule so a Manager can assign the Cashier job, B-05)
--   Cashier  + billing.view
--            (billing.view is now enforced: customers/reports require
--            orders.view AND (billing.view OR tenants.members.read);
--            the cashier passes via billing.view)
--   Kitchen  + catalog.view
--            (parity with branch Kitchen; read the published menu)
-- Templates are provision-once, so EXISTING tenants' roles do not pick
-- these grants up. Without this refresh an existing tenant's Cashier
-- stays denied customers/reports (the FE already hid those screens, so
-- nothing regresses visually) and its Kitchen cannot read the menu.
-- This script is the additive, idempotent one-time refresh for
-- existing tenant-scope Manager/Cashier/Kitchen roles, following the
-- role-template-refresh-b7.sql precedent. Run once per database, as
-- the migration / owner role. Applying it to production needs the
-- owner's separate approval — this file only prepares it; it has NOT
-- been applied.
--
-- Accepted trade-off (same as lane A / B7): a tenant that deliberately
-- removed one of these grants from its Manager/Cashier/Kitchen role
-- gets it back.
--
-- Schema/table names verified against CoreKit.Access persistence
-- (AccessDbContext: schema "access", ACCESS_Roles / ACCESS_RolePermissions,
-- tenant scope type "tenant").

BEGIN;

INSERT INTO access."ACCESS_RolePermissions" ("RoleId", "Permission")
SELECT r."Id", p.permission
FROM access."ACCESS_Roles" r
CROSS JOIN (VALUES ('billing.view')) AS p(permission)
WHERE r."ScopeType" = 'tenant'
  AND r."NormalizedName" IN ('MANAGER', 'CASHIER')
ON CONFLICT ("RoleId", "Permission") DO NOTHING;

INSERT INTO access."ACCESS_RolePermissions" ("RoleId", "Permission")
SELECT r."Id", p.permission
FROM access."ACCESS_Roles" r
CROSS JOIN (VALUES ('catalog.view')) AS p(permission)
WHERE r."ScopeType" = 'tenant'
  AND r."NormalizedName" = 'KITCHEN'
ON CONFLICT ("RoleId", "Permission") DO NOTHING;

COMMIT;
