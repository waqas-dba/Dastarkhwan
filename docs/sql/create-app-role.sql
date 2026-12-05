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
-- nothing — with USAGE on the five module schemas and DML on their tables and
-- sequences, plus ALTER DEFAULT PRIVILEGES so tables created by future
-- owner-run migrations receive the same grants automatically.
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

-- Schema access for the five module schemas.
GRANT USAGE ON SCHEMA identity, tenant, access, subscription, store
    TO dastarkhwan_app;

-- DML on all current tables in those schemas (no DDL, no ownership, no TRUNCATE).
GRANT SELECT, INSERT, UPDATE, DELETE
    ON ALL TABLES IN SCHEMA identity, tenant, access, subscription, store
    TO dastarkhwan_app;

-- Sequences: defensive — keys are client-generated Guids today (plan §4).
GRANT USAGE, SELECT
    ON ALL SEQUENCES IN SCHEMA identity, tenant, access, subscription, store
    TO dastarkhwan_app;

-- Future tables/sequences created by owner-run migrations get the same grants.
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
