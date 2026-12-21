# Documentation Index

This directory contains supporting technical and operational guides. The authoritative project guidance remains at the repository root, as described in `ENGINEERING-GUIDELINES.md` and `AGENTS.md`.

## Table of Contents

### Architecture
- [architecture.md](../architecture.md) — Target architecture and module boundaries
- [CORE-FINALIZATION.md](architecture/CORE-FINALIZATION.md) — Core module finalization details
- [WORKFLOW-AND-DIAGRAMS.md](architecture/WORKFLOW-AND-DIAGRAMS.md) — System workflows and sequence diagrams

### Development
- [DEVELOPMENT_SETUP.md](../DEVELOPMENT_SETUP.md) — Local development setup guide
- Development configuration: see `DEVELOPMENT_SETUP.md` at the repository root (User Secrets catalogue)

### Deployment
- [DEPLOYMENT.md](deployment/DEPLOYMENT.md) — Production deployment runbook

### Database
- [RLS-IMPLEMENTATION-PLAN.md](database/RLS-IMPLEMENTATION-PLAN.md) — Row-Level Security go-live gate (D-033)
- [sql/](database/sql/) — SQL scripts (e.g., create-app-role.sql)

### Project
- [AGENTS.md](../AGENTS.md) — Shared agent instructions
- [ENGINEERING-GUIDELINES.md](../ENGINEERING-GUIDELINES.md) — Engineering instructions and constraints
- [ai-tasks.md](../ai-tasks.md) — Task workflow, roles, review process
- [current-state.md](../current-state.md) — Implementation status and evidence
- [product-requirements.md](../product-requirements.md) — Authoritative product requirements baseline
- [roadmap.md](../roadmap.md) — Milestone order and acceptance criteria

### Decisions
- [decisions.md](../decisions.md) — D-001…D-102 and D-152…D-154 full text
- [decisions/](decisions/README.md) — one-file records D-115…D-164 and the decision index (start here for Dec 14–17 rules)

## Navigation Tips

- Start with [architecture.md](../architecture.md) for system overview
- See [current-state.md](../current-state.md) for what's implemented
- See [roadmap.md](../roadmap.md) for what's planned
- See [decisions.md](../decisions.md) for architectural rationale
- See [deployment/DEPLOYMENT.md](deployment/DEPLOYMENT.md) for production deployment
- See [DEVELOPMENT_SETUP.md](../DEVELOPMENT_SETUP.md) for local development

## Conventions

- Markdown links are relative to the current document; command examples use repository-root paths unless stated otherwise
- Decision references use `D-XXX` format (see decisions.md)
- File names use kebab-case for multi-word names
- Each category has a flat structure (no deep nesting)
