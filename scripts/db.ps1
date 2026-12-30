#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Dastarkhwan development database management workflow.

.DESCRIPTION
    Manages development database migrations and seeding for all 12 DbContexts.
    Reuses the existing migration orchestration (scripts/migrate.sh order) and
    module-owned seeders (CoreKit.Identity.IdentitySeeder,
    CoreKit.Access.AccessBootstrap) wired through Dastarkhwan.Web startup.

.COMMANDS
    setup   Apply pending migrations, seed (opt-in), verify status.
    migrate Apply pending migrations for all 12 DbContexts only.
    seed    Execute idempotent reference-data seeders (opt-in via Identity:Seed:Enabled).
    status  Read-only migration status across all 12 DbContexts.

.SAFETY
    - Requires ConnectionStrings__Default (positively identified dev database).
    - Requires ASPNETCORE_ENVIRONMENT=Development (never production migrations).
    - Checks PostgreSQL connectivity before any operation.
    - Never drops, resets, or recreates the database.
    - Never prints connection strings or passwords.
    - Stops on the first error, naming the failing module.
    - Administrator bootstrap is opt-in; MFA/password requirements are respected.

.EXAMPLE
    $env:ConnectionStrings__Default = "Host=127.0.0.1;Port=5432;Database=dastarkhwan_db;Username=dastarkhwan;Password=..."
    $env:ASPNETCORE_ENVIRONMENT = "Development"
    ./scripts/db.ps1 status

.EXAMPLE
    ./scripts/db.ps1 migrate

.EXAMPLE
    $env:Identity__Seed__Enabled = 'true'
    $env:Identity__Seed__AdminEmail = 'admin@example.com'
    $env:Identity__Seed__AdminPassword = '...'
    $env:Identity__Seed__AdminMobile = '+923000000000'
    ./scripts/db.ps1 seed

.EXAMPLE
    ./scripts/db.ps1 setup
#>

[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('setup', 'migrate', 'seed', 'status')]
    [string]$Command,

    [switch]$NoSeed
)

$ErrorActionPreference = 'Stop'
$script:EXIT_FAILURE = 1

# Load-bearing migration order, mirroring scripts/migrate.sh and
# StartupComposition.ValidateDatabaseAsync (Development). Delivery before
# Store/Orders (backfill-then-drop). Printing before Store (D-173).
# Payments last (backfills COD rows from delivery orders).
$script:Contexts = @(
    @{ Name = 'Identity';       Project = 'CoreKit.Identity/CoreKit.Identity.csproj';         Context = 'IdentityDbContext' },
    @{ Name = 'Tenant';         Project = 'CoreKit.Tenant/CoreKit.Tenant.csproj';             Context = 'TenantDbContext' },
    @{ Name = 'Access';         Project = 'CoreKit.Access/CoreKit.Access.csproj';             Context = 'AccessDbContext' },
    @{ Name = 'Subscription';   Project = 'CoreKit.Subscription/CoreKit.Subscription.csproj'; Context = 'SubscriptionDbContext' },
    @{ Name = 'Delivery';       Project = 'CoreKit.Delivery/CoreKit.Delivery.csproj';         Context = 'DeliveryDbContext' },
    @{ Name = 'Printing';       Project = 'CoreKit.Printing/CoreKit.Printing.csproj';         Context = 'PrintingDbContext' },
    @{ Name = 'Store';          Project = 'CoreKit.Store/CoreKit.Store.csproj';               Context = 'StoreDbContext' },
    @{ Name = 'Catalog';        Project = 'CoreKit.Catalog/CoreKit.Catalog.csproj';           Context = 'CatalogDbContext' },
    @{ Name = 'Orders';         Project = 'CoreKit.Orders/CoreKit.Orders.csproj';             Context = 'OrdersDbContext' },
    @{ Name = 'Payments';       Project = 'CoreKit.Payments/CoreKit.Payments.csproj';         Context = 'PaymentsDbContext' },
    @{ Name = 'FeatureFlags';   Project = 'CoreKit.FeatureFlags/CoreKit.FeatureFlags.csproj'; Context = 'FeatureFlagsDbContext' },
    @{ Name = 'Notifications';  Project = 'CoreKit.Notifications/CoreKit.Notifications.csproj'; Context = 'NotificationsDbContext' }
)

function Write-Info {
    param([string]$Message)
    Write-Host "[db.ps1] $Message"
}

function Write-ErrorLine {
    param([string]$Message)
    Write-Host "[db.ps1] ERROR: $Message"
}

function Fail {
    param([string]$Message)
    Write-ErrorLine $Message
    exit $script:EXIT_FAILURE
}

function Resolve-RepoRoot {
    return Resolve-Path (Join-Path $PSScriptRoot '..')
}

function Check-Prerequisites {
    # 1. Connection string must be set (positively identified dev database).
    $connString = $env:ConnectionStrings__Default
    if ([string]::IsNullOrWhiteSpace($connString)) {
        Fail 'ConnectionStrings__Default is not set. Set it to your development database connection string and re-run. Never print or commit its value.'
    }

    # 2. Must be Development (never run production migrations).
    $envName = $env:ASPNETCORE_ENVIRONMENT
    if ([string]::IsNullOrEmpty($envName)) { $envName = $env:DOTNET_ENVIRONMENT }
    if ([string]::IsNullOrEmpty($envName) -or $envName -ne 'Development') {
        Fail "ASPNETCORE_ENVIRONMENT (or DOTNET_ENVIRONMENT) must be 'Development'. Current: '$envName'. This script never runs production migrations."
    }

    # 3. PostgreSQL must be accepting connections.
    Write-Info 'Checking PostgreSQL connectivity on 127.0.0.1:5432...'
    $pgResult = & pg_isready -h 127.0.0.1 -p 5432 2>&1
    if ($LASTEXITCODE -ne 0) {
        Fail "PostgreSQL is not accepting connections on 127.0.0.1:5432. Start the database server and re-run."
    }
    Write-Info 'PostgreSQL is accepting connections.'
}

function Run-EfCommand {
    param(
        [string]$EfSubCommand,
        [string]$Project,
        [string]$Context,
        [string]$Name
    )
    Write-Info "==> $Name ($Context)"
    $efArgs = @('ef') + ($EfSubCommand -split '\s+') + @('--project', $Project, '--startup-project', $Project, '--context', $Context)
    & dotnet @efArgs
    if ($LASTEXITCODE -ne 0) {
        Fail "dotnet ef $EfSubCommand failed for module '$Name' ($Context). See the error above."
    }
}

function Run-Migrate {
    param([switch]$Quiet)
    if (-not $Quiet) { Write-Info 'Applying pending migrations for all twelve contexts (load-bearing order)...' }
    foreach ($ctx in $script:Contexts) {
        Run-EfCommand -EfSubCommand 'database update' -Project $ctx.Project -Context $ctx.Context -Name $ctx.Name
    }
    if (-not $Quiet) { Write-Info 'All twelve contexts migrated.' }
}

function Parse-ConnectionString {
    param([string]$ConnectionString)
    $parts = @{}
    foreach ($pair in $ConnectionString -split ';') {
        $pair = $pair.Trim()
        if ($pair -match '^([^=]+)=(.*)$') {
            $key = $Matches[1].Trim()
            $value = $Matches[2].Trim()
            if ($key -ne '') { $parts[$key] = $value }
        }
    }
    return $parts
}

function Run-Status {
    Write-Info 'Reporting migration status for all twelve contexts (read-only)...'
    $connString = $env:ConnectionStrings__Default
    $pgParams = Parse-ConnectionString $connString
    $hasPgSql = (Get-Command 'psql' -ErrorAction SilentlyContinue) -ne $null

    if ($hasPgSql) {
        $env:PGPASSWORD = $pgParams['Password']
    }

    $allOk = $true
    foreach ($ctx in $script:Contexts) {
        Write-Info "==> $($ctx.Name) ($($ctx.Context))"
        Run-EfCommand -EfSubCommand 'migrations list' -Project $ctx.Project -Context $ctx.Context -Name $ctx.Name | Out-Null

        if ($hasPgSql) {
            $psqlArgs = @(
                '-h', $pgParams['Host'],
                '-p', $pgParams['Port'],
                '-d', $pgParams['Database'],
                '-U', $pgParams['Username'],
                '-t', '-A',
                "-c", "SELECT count(*) FROM __EFMigrationsHistory WHERE migration_id LIKE '%';"
            )
            # NOTE: history table is per-DbContext; we count all rows as a rough applied count.
            $psqlResult = & psql @psqlArgs 2>&1
            if ($LASTEXITCODE -eq 0) {
                Write-Info "    Applied migration rows in history table: $($psqlResult.Trim())"
            } else {
                Write-Info "    (could not query __EFMigrationsHistory via psql)"
            }
        }
    }

    if ($hasPgSql) {
        $env:PGPASSWORD = $null
    }

    Write-Info 'Status check complete (read-only, no database changes made).'
}

function Run-Seed {
    $seedEnabled = $env:Identity__Seed__Enabled
    if ($seedEnabled -ne 'true') {
        Write-Info 'Seed skipped: Identity__Seed__Enabled is not "true" (administrator bootstrap is opt-in).'
        Write-Info 'To enable: $env:Identity__Seed__Enabled = "true"'
        Write-Info 'Required: Identity__Seed__AdminEmail, Identity__Seed__AdminPassword, Identity__Seed__AdminMobile'
        Write-Info 'Optional: Identity__Seed__MustChangePassword (default false), Identity__Seed__AdminDisplayName'
        Write-Info 'When Identity:PlatformTotp:RequireMfa is on, Identity__Seed__MfaEnrollmentToken is also required.'
        return
    }

    # Verify required seed inputs are present (never print values).
    foreach ($requiredVar in @('Identity__Seed__AdminEmail', 'Identity__Seed__AdminPassword', 'Identity__Seed__AdminMobile')) {
        if ([string]::IsNullOrWhiteSpace([System.Environment]::GetEnvironmentVariable($requiredVar))) {
            Fail "Identity__Seed__Enabled is true but $requiredVar is not set. Set it and re-run."
        }
    }

    if ($env:Identity__PlatformTotp__RequireMfa -eq 'true' -and [string]::IsNullOrWhiteSpace($env:Identity__Seed__MfaEnrollmentToken)) {
        Fail "Identity__Seed__Enabled is true and Identity:PlatformTotp:RequireMfa is on, but Identity__Seed__MfaEnrollmentToken is not set."
    }

    Write-Info 'Seed is enabled. Running administrator bootstrap via Dastarkhwan.Web startup (opt-in)...'

    # Ensure Development and a predictable HTTP URL for the readiness probe.
    $env:ASPNETCORE_ENVIRONMENT = 'Development'
    $env:ASPNETCORE_URLS = 'http://localhost:5001'

    $logFile = Join-Path $env:TEMP ("dastarkhwan-seed-{0}.log" -f [guid]::NewGuid().ToString('N'))
    $errFile = Join-Path $env:TEMP ("dastarkhwan-seed-{0}.err" -f [guid]::NewGuid().ToString('N'))

    try {
        $process = Start-Process -FilePath 'dotnet' `
            -ArgumentList @('run', '--no-launch-profile', '--project', 'Dastarkhwan.Web') `
            -PassThru `
            -RedirectStandardOutput $logFile `
            -RedirectStandardError $errFile `
            -WorkingDirectory (Resolve-RepoRoot)
    } catch {
        Fail "Failed to start 'dotnet run --project Dastarkhwan.Web' for seeding: $_"
    }

    $url = 'http://localhost:5001/health/live'
    $timeoutSec = 180
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $ready = $false

    while ($sw.Elapsed.TotalSeconds -lt $timeoutSec) {
        # If the host process exited, startup failed.
        if ($process.HasExited) {
            $logContent = (Get-Content $logFile -Raw -ErrorAction SilentlyContinue) + "`n" + (Get-Content $errFile -Raw -ErrorAction SilentlyContinue)
            Fail "dotnet run exited during seed (exit code $($process.ExitCode)). See $logFile for details.`n$logContent"
        }

        try {
            $response = Invoke-WebRequest -Uri $url -Method Get -TimeoutSec 2 -ErrorAction Stop
            if ($response.StatusCode -eq 200) {
                $ready = $true
                break
            }
        } catch {
            # Host not yet ready; keep waiting.
        }

        Start-Sleep -Seconds 3
    }

    # Stop the host process (seed + startup completed, or timed out).
    if (-not $process.HasExited) {
        $process | Stop-Process -Force -ErrorAction SilentlyContinue
        $process.WaitForExit(5000) | Out-Null
    }

    if (-not $ready) {
        $logContent = (Get-Content $logFile -Raw -ErrorAction SilentlyContinue) + "`n" + (Get-Content $errFile -Raw -ErrorAction SilentlyContinue)
        Fail "Seed timed out after ${timeoutSec}s. Host did not become ready. See $logFile for details.`n$logContent"
    }

    Write-Info 'Seed completed (idempotent: existing platform administrator rows are left unchanged).'
}

# --- Entry point ---

$repoRoot = Resolve-RepoRoot
Set-Location -LiteralPath $repoRoot

# dotnet ef must be available.
if ((Get-Command 'dotnet' -ErrorAction SilentlyContinue) -eq $null) {
    Fail 'dotnet SDK is not on PATH. Install the .NET SDK and re-run.'
}

# Prerequisites apply to all commands that touch the database.
# 'status' is read-only but still needs the connection string for design-time factories.
Check-Prerequisites

switch ($Command) {
    'migrate' {
        Run-Migrate
    }
    'seed' {
        Run-Seed
    }
    'setup' {
        Run-Migrate
        if (-not $NoSeed) {
            Run-Seed
        } else {
            Write-Info 'Seed step skipped (-NoSeed).'
        }
        Run-Status
    }
    'status' {
        Run-Status
    }
}

Write-Info "Command '$Command' completed successfully."
