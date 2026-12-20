# Dastarkhwan

A modular monolith SaaS platform built with .NET 10, PostgreSQL 18, and EF Core 10.

## Architecture

Dastarkhwan follows a **modular monolith** architecture (decision D-001) with ten modules sharing a single PostgreSQL database:

| Module | Schema | DbContext | Responsibility |
|--------|--------|-----------|----------------|
| CoreKit.Identity | `identity` | `IdentityDbContext` | Authentication, users, MFA, platform administration |
| CoreKit.Tenant | `tenant` | `TenantDbContext` | Multi-tenancy, tenant settings, memberships |
| CoreKit.Access | `access` | `AccessDbContext` | Authorization, roles, permissions, scopes |
| CoreKit.Subscription | `subscription` | `SubscriptionDbContext` | Plans, subscriptions, billing, entitlements, invoices |
| CoreKit.Store | `store` | `StoreDbContext` | Store profile, branches, hours, channels, sections/tables/QR |
| CoreKit.Catalog | `catalog` | `CatalogDbContext` | Products, variants, modifiers, menus, snapshots, import/export |
| CoreKit.Orders | `orders` | `OrdersDbContext` | Order lifecycle, lines, price snapshots, customers, notifications, reports |
| CoreKit.Delivery | `delivery` | `DeliveryDbContext` | Branch delivery settings, quotes, rider assignment, delivery fulfilment (D-148) |
| CoreKit.Payments | `payments` | `PaymentsDbContext` | Cash-on-delivery lifecycle for delivery orders only; no online payment (D-149) |
| CoreKit.Printing | `printing` | `PrintingDbContext` | Branch print policy + receipt/kitchen print documents; browser printing only (D-172/D-173) |

**Key architectural decisions:**
- Identity/Access separation (D-002) — no cross-module foreign keys at the database level
- No SharedKernel (D-018) — modules communicate via contracts, not shared code
- Tenant→Access via `IScopeMembershipProvider` (D-020)
- Row-Level Security as a go-live gate (D-033) — policies written, activation is the owner's §9 act, not yet activated
- Login by email or mobile; refresh token in an HttpOnly cookie with "remember me" persistence (no browser-stored tokens)
- One tenant → one store → one or more branches; branch-scoped staff roles (D-153/D-154)
- Custom-domain storefront serving, plan-gated (D-150); English only (D-151)
- PostgreSQL 18 target (D-079 gate package complete)

## Quick Start

### Prerequisites
- .NET 10 SDK
- PostgreSQL 18
- Docker (optional, for containerized deployment)

### Development Setup
See [DEVELOPMENT_SETUP.md](DEVELOPMENT_SETUP.md) for detailed instructions.

```bash
# Clone and navigate
cd Dastarkhwan

# Create development database and user (PostgreSQL)
# See DEVELOPMENT_SETUP.md for SQL commands

# Configure connection string and JWT key
# Create Dastarkhwan.Web/appsettings.Development.json (gitignored) or use dotnet user-secrets

# Apply migrations (each module has its own DbContext). Order matters:
# Delivery + Printing before Store/Orders (backfill-then-drop), Payments last (COD backfill).
# Production: use scripts/migrate.sh, which enforces this order (DEPLOYMENT.md §3).
cd Dastarkhwan.Web
dotnet ef database update --project ../CoreKit.Identity --context IdentityDbContext
dotnet ef database update --project ../CoreKit.Tenant --context TenantDbContext
dotnet ef database update --project ../CoreKit.Access --context AccessDbContext
dotnet ef database update --project ../CoreKit.Subscription --context SubscriptionDbContext
dotnet ef database update --project ../CoreKit.Delivery --context DeliveryDbContext
dotnet ef database update --project ../CoreKit.Printing --context PrintingDbContext
dotnet ef database update --project ../CoreKit.Store --context StoreDbContext
dotnet ef database update --project ../CoreKit.Catalog --context CatalogDbContext
dotnet ef database update --project ../CoreKit.Orders --context OrdersDbContext
dotnet ef database update --project ../CoreKit.Payments --context PaymentsDbContext

# Build and run
dotnet build Dastarkhwan.slnx
dotnet run --project Dastarkhwan.Web
```

### Docker Deployment
See [docs/deployment/DEPLOYMENT.md](docs/deployment/DEPLOYMENT.md) for production deployment.

```bash
# Configure environment
cp docker-compose.env.example .env
# Edit .env with your secrets

# Deploy
docker compose up -d
```

## Documentation

Project guidance is kept at the repository root; supporting architecture and operational guides are under [`docs/`](docs/):

| Category | Contents |
|----------|----------|
| [Architecture](architecture.md) | Target architecture and module boundaries |
| [Development setup](DEVELOPMENT_SETUP.md) | Local development instructions |
| [Deployment](docs/deployment/DEPLOYMENT.md) | Docker deployment and operational runbook |
| [Database RLS gate](docs/database/RLS-IMPLEMENTATION-PLAN.md) | Database role and row-level security readiness |
| [Technical guides](docs/) | Additional architecture and database documentation |
| [Project guidance](AGENTS.md) | Engineering instructions, roadmap, current state, requirements and decisions |

## Project Status

See [current-state.md](current-state.md) for implementation status and supporting evidence.

## License

Proprietary — all rights reserved.
