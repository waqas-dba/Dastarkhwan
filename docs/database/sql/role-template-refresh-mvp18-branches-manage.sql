-- Role-template refresh, MVP-18 (2026-12-17)
-- ==========================================
-- New permission branches.manage (own-branch basics/hours/channels/
-- delivery for a Branch Manager; tenant Manager/Owner hold it too).
-- Templates are provision-once, so EXISTING tenants' roles do not pick
-- it up. Additive, idempotent one-time refresh following the
-- role-template-refresh-b7.sql precedent. Run once per database as the
-- migration/owner role. Production application needs the owner's
-- separate approval — prepared only, NOT applied.
--
-- Accepted trade-off: a tenant that deliberately removed this grant
-- from its Manager/Branch Manager role gets it back.

BEGIN;

INSERT INTO access."ACCESS_RolePermissions" ("RoleId", "Permission")
SELECT r."Id", 'branches.manage'
FROM access."ACCESS_Roles" r
WHERE (r."ScopeType" = 'tenant' AND r."NormalizedName" IN ('OWNER', 'MANAGER'))
   OR (r."ScopeType" = 'branch' AND r."NormalizedName" = 'BRANCH MANAGER')
ON CONFLICT ("RoleId", "Permission") DO NOTHING;

COMMIT;
