# Dastarkhwan

A modular monolith SaaS platform built with .NET 10, PostgreSQL 18, and EF Core 10.

## Architecture

Dastarkhwan follows a **modular monolith** architecture (decision D-001) with six modules sharing a single PostgreSQL database:

| Module | Schema | DbContext | Responsibility |
|--------|--------|-----------|----------------|
| CoreKit.Identity | `identity` | `IdentityDbContext` | Authentication, users, MFA, platform administration |
| CoreKit.Tenant | `tenant` | `TenantDbContext` | Multi-tenancy, tenant settings, memberships |
| CoreKit.Access | `access` | `AccessDbContext` | Authorization, roles, permissions, scopes |
| CoreKit.Subscription | `subscription` | `SubscriptionDbContext` | Plans, subscriptions, billing, usage metering |
| Dastarkhwan.Store | `store` | `StoreDbContext` | Products, inventory, orders, payments |
| Dastarkhwan.Catalog | `catalog` | `CatalogDbContext` | Catalog items, categories, attributes |

**Key architectural decisions:**
- Identity/Access separation (D-002) — no cross-module foreign keys at the database level
- No SharedKernel (D-018) — modules communicate via contracts, not shared code
- Tenant→Access via `IScopeMembershipProvider` (D-020)
- Row-Level Security as a go-live gate (D-033) — not yet activated
- PostgreSQL 18 target (D-079 gate package complete)

## Quick Start

### Prerequisites
- .NET 10 SDK
- PostgreSQL 18
- Docker (optional, for containerized deployment)

### Development Setup
See [docs/development/DEVELOPMENT_SETUP.md](docs/development/DEVELOPMENT_SETUP.md) for detailed instructions.

```bash
# Clone and navigate
cd Dastarkhwan

# Create development database and user (PostgreSQL)
# See DEVELOPMENT_SETUP.md for SQL commands

# Configure connection string and JWT key
# Create Dastarkhwan.Web/appsettings.Development.json (gitignored) or use dotnet user-secrets

# Apply migrations (each module has its own DbContext)
cd Dastarkhwan.Web
dotnet ef database update --project ../CoreKit.Identity --context IdentityDbContext
dotnet ef database update --project ../CoreKit.Tenant --context TenantDbContext
dotnet ef database update --project ../CoreKit.Access --context AccessDbContext
dotnet ef database update --project ../CoreKit.Subscription --context SubscriptionDbContext
dotnet ef database update --project ../Dastarkhwan.Store --context StoreDbContext
dotnet ef database update --project ../Dastarkhwan.Catalog --context CatalogDbContext

# Build and run
dotnet build Dastarkhwan.slnx
dotnet run --project Dastarkhwan.Web
```

### Docker Deployment
See [docs/deployment/DEPLOYMENT.md](docs/deployment/DEPLOYMENT.md) for production deployment.

```bash
# Configure environment
cp docker-compose.env.example docker-compose.env
# Edit docker-compose.env with your secrets

# Deploy
docker-compose up -d
```

## Documentation

All documentation is organized under [`docs/`](docs/):

| Category | Contents |
|----------|----------|
| [Architecture](docs/architecture/) | System architecture, module boundaries, workflows |
| [Development](docs/development/) | Local setup, environment configuration, debugging |
| [Deployment](docs/deployment/) | Production deployment, Docker, CI/CD, runbooks |
| [Database](docs/database/) | RLS implementation plan, migrations, SQL scripts |
| [Security](docs/security/) | Authentication, authorization, platform admin |
| [API](docs/api/) | API contracts, endpoints, integration guides |
| [Testing](docs/testing/) | Test strategies, E2E scenarios, quality gates |
| [Operations](docs/operations/) | Monitoring, backup/restore, troubleshooting |
| [Project](docs/project/) | Roadmap, current state, product requirements, decisions |
| [Decisions](docs/decisions/) | Architecture decision records (D-XXX) |

## Project Status

See [docs/project/current-state.md](docs/project/current-state.md) for implementation status and supporting evidence.

## License

Proprietary — all rights reserved.