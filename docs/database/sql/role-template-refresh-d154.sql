-- Role-template refresh, D-154 employee management (2026-12-12)
-- ==============================================================
-- Stock role template changed in code (ServiceComposition): the
-- tenant Manager (Business/Store Manager) template gained
--   tenants.members.read, tenants.members.manage
-- so a Business Manager can manage employees (create / update /
-- activation link / deactivate / reactivate / remove branch staff)
-- beside access.assignments.manage, which the template already had.
-- Templates are provision-once (D-023), so EXISTING tenants' Manager
-- roles do not pick these grants up: without this refresh their
-- Business Managers cannot use employee management (backend denies
-- tenant level; only the owner can). This script is the additive,
-- idempotent one-time refresh for existing tenant-scope Manager
-- roles, following the role-template-refresh-lane-a.sql /
-- role-template-refresh-b7.sql precedent. Run once per database, as
-- the migration / owner role, at/before pulling D-154. Applying it
-- to production needs the owner's separate approval — this file
-- only prepares it; it has NOT been applied.
--
-- Accepted trade-off (same as lane A / B7): a tenant that
-- deliberately removed one of these grants from its Manager role
-- gets it back.
--
-- Note: tenants.members.manage also unlocks the tenant member
-- lookup/add/remove endpoints for Managers. Owner grant/removal
-- stay owner-or-platform guarded in the Tenant service, and
-- employee lifecycle peer/owner guards (D-154 review M1-M3) stop a
-- Manager deactivating/removing/reactivating/reissuing a peer
-- Manager or the owner.
--
-- Schema/table names verified against CoreKit.Access persistence
-- (AccessDbContext: schema "access", ACCESS_Roles /
-- ACCESS_RolePermissions, tenant scope type "tenant").

BEGIN;

INSERT INTO access."ACCESS_RolePermissions" ("RoleId", "Permission")
SELECT r."Id", p.permission
FROM access."ACCESS_Roles" r
CROSS JOIN (VALUES ('tenants.members.read'), ('tenants.members.manage')) AS p(permission)
WHERE r."ScopeType" = 'tenant'
  AND r."NormalizedName" = 'MANAGER'
ON CONFLICT ("RoleId", "Permission") DO NOTHING;

COMMIT;
