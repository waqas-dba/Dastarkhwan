# Documentation Index

This directory contains all project documentation organized by category.

## Table of Contents

### Architecture
- [architecture.md](architecture/architecture.md) — Target architecture and module boundaries
- [CORE-FINALIZATION.md](architecture/CORE-FINALIZATION.md) — Core module finalization details
- [WORKFLOW-AND-DIAGRAMS.md](architecture/WORKFLOW-AND-DIAGRAMS.md) — System workflows and sequence diagrams

### Development
- [DEVELOPMENT_SETUP.md](development/DEVELOPMENT_SETUP.md) — Local development setup guide
- [.env.example](development/.env.example) — Development environment variables template

### Deployment
- [DEPLOYMENT.md](deployment/DEPLOYMENT.md) — Production deployment runbook

### Database
- [RLS-IMPLEMENTATION-PLAN.md](database/RLS-IMPLEMENTATION-PLAN.md) — Row-Level Security go-live gate (D-033)
- [sql/](database/sql/) — SQL scripts (e.g., create-app-role.sql)

### Security
*(No dedicated files yet — see architecture/ and project/decision records)*

### API
*(No dedicated files yet — see architecture/ and project/decision records)*

### Testing
*(No dedicated files yet — see project/ for quality gates)*

### Operations
*(No dedicated files yet — see deployment/ for runbooks)*

### Project
- [roadmap.md](project/roadmap.md) — Milestone order and acceptance criteria
- [current-state.md](project/current-state.md) — Implementation status and evidence
- [product-requirements.md](project/product-requirements.md) — Authoritative product requirements baseline
- [AGENTS.md](project/AGENTS.md) — Shared agent instructions
- [CLAUDE.md](project/CLAUDE.md) — Engineering instructions and constraints
- [ai-tasks.md](project/ai-tasks.md) — Task workflow, roles, review process

### Decisions
- [decisions.md](decisions/decisions.md) — Accepted decisions and open questions (D-XXX)

### Archive
*(Historical/obsolete documents moved here during reorganization)*

## Navigation Tips

- Start with [architecture/architecture.md](architecture/architecture.md) for system overview
- See [project/current-state.md](project/current-state.md) for what's implemented
- See [project/roadmap.md](project/roadmap.md) for what's planned
- See [decisions/decisions.md](decisions/decisions.md) for architectural rationale
- See [deployment/DEPLOYMENT.md](deployment/DEPLOYMENT.md) for production deployment
- See [development/DEVELOPMENT_SETUP.md](development/DEVELOPMENT_SETUP.md) for local development

## Conventions

- All paths relative to repository root
- Decision references use `D-XXX` format (see decisions.md)
- File names use kebab-case for multi-word names
- Each category has a flat structure (no deep nesting)