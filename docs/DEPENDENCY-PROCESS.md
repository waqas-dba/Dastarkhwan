# Dependency vulnerability process (CTO-08)

- **Audit in CI:** `.github/workflows/dependency-audit.yml` (both
  repos) runs on push/PR/weekly: `dotnet list package --vulnerable
  --include-transitive` fails the run on any hit; FE `npm audit
  --audit-level=high`. Landing is via the GitHub web editor (workflow
  files cannot be pushed by tooling).
- **Updates:** Dependabot weekly (`.github/dependabot.yml` both
  repos): NuGet/npm minor+patch grouped, GitHub Actions, Docker base
  images. Security updates arrive as their own PRs and jump the queue.
- **Majors** (framework, React/Vite, test stack) are never auto-merged:
  each is a separate owner-approved round with full CI + live test.
- **Known drift to converge in those rounds:** test-stack versions
  differ across projects (e.g. Microsoft.NET.Test.Sdk / xunit.runner
  majors); no NuGet lockfile or central package management yet — adopt
  `Directory.Packages.props` + lockfiles in the next backend major
  round, not as a drive-by. Docker bases float on minor tags
  (`dotnet/sdk:10.0`, `caddy:2.11-alpine`, `postgres:18.1`);
  Dependabot docker updates are the bump mechanism until digests are
  pinned at production activation.
- **Triage:** a red audit blocks release claims for that head; fix by
  updating, or record an owner-accepted waiver with expiry in the
  backlog — never silence the job.
