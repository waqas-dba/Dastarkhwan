-- ============================================================================
-- Dastarkhwan — runtime application role (RLS go-live gate, D-033)
--
-- DO NOT RUN until the Project Owner activates the RLS gate.
-- This script is part of the readiness package (docs/RLS-IMPLEMENTATION-PLAN.md
-- §4/§6, Activation Checklist §9 step 2). Running it early is harmless to data
-- but pointless: the role is only used once the policy migrations exist and
-- Access:Rls:Enabled is turned on, which is owner-gated activation work.
--
-- What it creates: the LOGIN role `dastarkhwan_app` used by the web application
-- at runtime — no superuser, no createdb, no createrole, NO BYPASSRLS, owns
-- nothing — with USAGE on the twelve module schemas and least-privilege DML on
-- their tables and sequences, plus ALTER DEFAULT PRIVILEGES so tables created
-- by future owner-run migrations receive the same grants automatically.
-- Least-privilege tightening (audit F-08): audit tables are append-only for
-- the runtime role (SELECT, INSERT — no code path updates or deletes audit
-- rows), and the EF migrations-history tables are SELECT-only at runtime
-- (the startup pending-migration check reads them; the owner writes them).
-- Two platform reference tables (SUB_Plans, SUB_PlanVersions) lose DELETE:
-- no workflow hard-deletes them (plans and versions are status-archived).
-- DELETE is deliberately KEPT where a workflow uses it (audit F-05 review):
-- SUB_Features and SUB_PaymentInstructions (platform safe-delete endpoints
-- hard-delete unreferenced rows — revoking DELETE here broke them),
-- SUB_PlanEntitlements (entitlement re-sync removes rows), TENANT_Tenants
-- (archived-tenant deletion), and all operational tenant tables.
-- RESIDUAL RISK, accepted and recorded (F-05): the runtime role still holds
-- UPDATE on the subscription globals and INSERT on TENANT_Tenants, because
-- the platform plan/feature editors and tenant onboarding run in the same
-- process under the same role. Removing those grants requires a separate
-- platform role / owner-run job split — an owner decision, not a script
-- tweak. Identity tables likewise stay writable (the app is the identity
-- writer); RLS + app-layer authorization are the controls there.
--
-- PRECONDITIONS AND CONSTRAINTS:
-- * Run against a database in which all twelve schemas are fully migrated —
--   the per-table REVOKEs below name tables that must already exist.
-- * Migrations MUST run as the owner role `dastarkhwan`. The
--   ALTER DEFAULT PRIVILEGES statements are FOR ROLE dastarkhwan: default
--   privileges attach to the role that CREATES a table, so a table created
--   by any other role (a DBA superuser, a future CI role) silently receives
--   NO grants from this script (audit F-17). If that ever happens, re-run
--   this script and add matching ALTER DEFAULT PRIVILEGES FOR ROLE <creator>
--   — and verify with the grant-check query in the plan's Activation
--   Checklist (§9) before blaming the application.
--
-- How to run (activation day only), as the owner role `dastarkhwan`:
--   psql -v app_password='<password-from-secrets-manager>' \
--        -f docs/sql/create-app-role.sql
-- The password is supplied out-of-band via the psql variable above and is
-- NEVER written into this file or anywhere else in the repository.
-- The script is idempotent: re-running it re-asserts the role attributes,
-- password, and grants.
-- ============================================================================

\if :{?app_password}
\else
  \echo 'ERROR: supply the app password out-of-band: psql -v app_password=... -f docs/sql/create-app-role.sql'
  \quit
\endif

-- Create the role if it does not exist yet (cluster-level, so this is a script,
-- not an EF migration — plan §6). Attributes are (re-)asserted unconditionally
-- below, so a pre-existing role is normalised to the same shape.
DO $$
BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'dastarkhwan_app') THEN
        CREATE ROLE dastarkhwan_app LOGIN;
    END IF;
END
$$;

-- LOGIN, and explicitly NOT a superuser / creator / RLS bypass. The runtime
-- must be bound by FORCE ROW LEVEL SECURITY like everyone else (plan §4).
ALTER ROLE dastarkhwan_app WITH
    LOGIN
    NOSUPERUSER
    NOCREATEDB
    NOCREATEROLE
    NOREPLICATION
    NOBYPASSRLS
    PASSWORD :'app_password';

-- Schema access for the twelve module schemas.
GRANT USAGE ON SCHEMA identity, tenant, access, subscription, store, catalog, orders, delivery, payments, printing, flags, notifications
    TO dastarkhwan_app;

-- DML on all current tables in those schemas (no DDL, no ownership, no TRUNCATE).
GRANT SELECT, INSERT, UPDATE, DELETE
    ON ALL TABLES IN SCHEMA identity, tenant, access, subscription, store, catalog, orders, delivery, payments, printing, flags, notifications
    TO dastarkhwan_app;

-- Sequences: defensive — keys are client-generated Guids today (plan §4).
GRANT USAGE, SELECT
    ON ALL SEQUENCES IN SCHEMA identity, tenant, access, subscription, store, catalog, orders, delivery, payments, printing, flags, notifications
    TO dastarkhwan_app;

-- ---------------------------------------------------------------------------
-- Least-privilege tightening (audit F-08). The blanket grant above is the
-- operational default; the classes below never need the full set at runtime.
-- ---------------------------------------------------------------------------

-- Audit tables are append-only at runtime: SELECT, INSERT only.
REVOKE UPDATE, DELETE ON identity."Identity_AuditLogs" FROM dastarkhwan_app;
REVOKE UPDATE, DELETE ON tenant."TENANT_AuditEntries" FROM dastarkhwan_app;
REVOKE UPDATE, DELETE ON access."ACCESS_AuditEntries" FROM dastarkhwan_app;
REVOKE UPDATE, DELETE ON subscription."SUB_AuditLogs" FROM dastarkhwan_app;
REVOKE UPDATE, DELETE ON store."STO_StoreAuditLogs" FROM dastarkhwan_app;
REVOKE UPDATE, DELETE ON catalog."CAT_AuditLogs" FROM dastarkhwan_app;
-- Orders history/payment ledgers are append-only at runtime (no service path
-- updates or deletes them; status moves are new history rows).
REVOKE UPDATE, DELETE ON orders."ORD_OrderStatusHistory" FROM dastarkhwan_app;
REVOKE UPDATE, DELETE ON orders."ORD_OrderPayments" FROM dastarkhwan_app;
REVOKE UPDATE, DELETE ON delivery."DEL_DeliveryAuditLogs" FROM dastarkhwan_app;
-- Delivery/Payments history rows are append-only for tenant traffic but
-- tenant-deletion purge deletes them under system scope (audit M-5):
-- UPDATE stays revoked; DELETE is kept and gated by the RLS
-- system_delete policy (tenant-context DELETE matches zero rows).
REVOKE UPDATE ON delivery."DEL_DeliveryHistory" FROM dastarkhwan_app;
REVOKE UPDATE ON delivery."DEL_DeliveryAssignmentHistory" FROM dastarkhwan_app;
REVOKE UPDATE, DELETE ON payments."PAY_PaymentsAuditLogs" FROM dastarkhwan_app;
REVOKE UPDATE, DELETE ON printing."PRN_PrintingAuditLogs" FROM dastarkhwan_app;
-- Feature flags (VER-02): audit append-only; definitions never hard-deleted
-- (Retired is the lifecycle end).
REVOKE UPDATE, DELETE ON flags."FLG_AuditLogs" FROM dastarkhwan_app;
REVOKE DELETE ON flags."FLG_Features" FROM dastarkhwan_app;
REVOKE UPDATE ON payments."PAY_CodPaymentHistory" FROM dastarkhwan_app;
-- Data-erasure log is append-only evidence (audit F-05).
REVOKE UPDATE, DELETE ON orders."ORD_DataErasureLogs" FROM dastarkhwan_app;
-- Published customer-policy versions are immutable evidence (checkpoint
-- 2026-12-20): no UPDATE at runtime; DELETE kept for tenant-deletion
-- purge. Drafts (STO_CustomerPolicies) stay mutable.
REVOKE UPDATE ON store."STO_CustomerPolicyVersions" FROM dastarkhwan_app;

-- Migrations-history tables: the runtime only reads them (startup
-- pending-migration check); the owner writes them during migrations.
REVOKE INSERT, UPDATE, DELETE ON identity."__IdentityMigrationsHistory" FROM dastarkhwan_app;
REVOKE INSERT, UPDATE, DELETE ON tenant."__TenantMigrationsHistory" FROM dastarkhwan_app;
REVOKE INSERT, UPDATE, DELETE ON access."__AccessMigrationsHistory" FROM dastarkhwan_app;
REVOKE INSERT, UPDATE, DELETE ON subscription."__SubscriptionMigrationsHistory" FROM dastarkhwan_app;
REVOKE INSERT, UPDATE, DELETE ON store."__StoreMigrationsHistory" FROM dastarkhwan_app;
REVOKE INSERT, UPDATE, DELETE ON catalog."__CatalogMigrationsHistory" FROM dastarkhwan_app;
REVOKE INSERT, UPDATE, DELETE ON orders."__OrdersMigrationsHistory" FROM dastarkhwan_app;
REVOKE INSERT, UPDATE, DELETE ON delivery."__DeliveryMigrationsHistory" FROM dastarkhwan_app;
REVOKE INSERT, UPDATE, DELETE ON payments."__PaymentsMigrationsHistory" FROM dastarkhwan_app;
REVOKE INSERT, UPDATE, DELETE ON printing."__PrintingMigrationsHistory" FROM dastarkhwan_app;
REVOKE INSERT, UPDATE, DELETE ON flags."__FeatureFlagsMigrationsHistory" FROM dastarkhwan_app;
REVOKE INSERT, UPDATE, DELETE ON notifications."__NotificationsMigrationsHistory" FROM dastarkhwan_app;

-- Platform reference data with no hard-delete workflow: plans/versions are
-- status-archived only. SUB_Features / SUB_PaymentInstructions keep DELETE
-- (platform safe-delete endpoints); see the header residual-risk note.
REVOKE DELETE ON subscription."SUB_Plans" FROM dastarkhwan_app;
REVOKE DELETE ON subscription."SUB_PlanVersions" FROM dastarkhwan_app;

-- Future tables/sequences created by owner-run migrations get the same
-- operational grants automatically. NOTE (audit F-17): these attach to the
-- CREATING role — they only fire for objects created by `dastarkhwan`.
-- A future audit- or history-shaped table created by a migration receives
-- the operational set by default; add its tightening REVOKE above in the
-- same change that introduces the table.
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA identity
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA tenant
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA access
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA subscription
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA store
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA catalog
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA orders
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA delivery
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA payments
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA printing
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA flags
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA notifications
    GRANT SELECT, INSERT, UPDATE, DELETE ON TABLES TO dastarkhwan_app;

ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA identity
    GRANT USAGE, SELECT ON SEQUENCES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA tenant
    GRANT USAGE, SELECT ON SEQUENCES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA access
    GRANT USAGE, SELECT ON SEQUENCES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA subscription
    GRANT USAGE, SELECT ON SEQUENCES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA store
    GRANT USAGE, SELECT ON SEQUENCES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA catalog
    GRANT USAGE, SELECT ON SEQUENCES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA orders
    GRANT USAGE, SELECT ON SEQUENCES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA delivery
    GRANT USAGE, SELECT ON SEQUENCES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA payments
    GRANT USAGE, SELECT ON SEQUENCES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA printing
    GRANT USAGE, SELECT ON SEQUENCES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA flags
    GRANT USAGE, SELECT ON SEQUENCES TO dastarkhwan_app;
ALTER DEFAULT PRIVILEGES FOR ROLE dastarkhwan IN SCHEMA notifications
    GRANT USAGE, SELECT ON SEQUENCES TO dastarkhwan_app;
