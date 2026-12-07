# setup.ps1 — First-run setup for PoRepoLineTracker on a new machine.
# Run from the repo root: .\scripts\setup.ps1
#
# This script:
#   1. Checks for and installs prerequisites via Winget (Docker, .NET 10 SDK, Azure CLI)
#   2. Initializes Docker and starts Jaeger (OTLP trace UI; Table Storage uses real Azure Table Storage)
#   3. Checks Azure CLI login status for Key Vault and Table Storage access (DefaultAzureCredential)
#   4. Stops any orphaned PoRepoLineTracker.Api / dotnet processes holding local app ports (5000-5003)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path $PSScriptRoot -Parent

Write-Host "=== PoRepoLineTracker First-Run Setup ===" -ForegroundColor Cyan

# ── 1. Prerequisites ──────────────────────────────────────────────────────
function Test-Command($Name) {
    $null = Get-Command $Name -ErrorAction SilentlyContinue
    return $?
}

# Check Winget
if (-not (Test-Command "winget")) {
    Write-Host "ERROR: Winget is not available. Install App Installer from the Microsoft Store." -ForegroundColor Red
    exit 1
}

# Check .NET 10 SDK
$dotnetVersion = dotnet --version 2>$null
if ($LASTEXITCODE -ne 0 -or -not $dotnetVersion.StartsWith("10.")) {
    Write-Host "Installing .NET 10 SDK..." -ForegroundColor Yellow
    winget install Microsoft.DotNet.SDK.10 --accept-package-agreements --accept-source-agreements
} else {
    Write-Host "OK: .NET SDK $dotnetVersion" -ForegroundColor Green
}

# Check Docker
if (-not (Test-Command "docker")) {
    Write-Host "Installing Docker Desktop..." -ForegroundColor Yellow
    winget install Docker.DockerDesktop --accept-package-agreements --accept-source-agreements
    Write-Host "Docker installed. Please start Docker Desktop and re-run this script." -ForegroundColor Yellow
    exit 0
} else {
    Write-Host "OK: Docker installed" -ForegroundColor Green
}

# Check Azure CLI
if (-not (Test-Command "az")) {
    Write-Host "Installing Azure CLI..." -ForegroundColor Yellow
    winget install Microsoft.AzureCLI --accept-package-agreements --accept-source-agreements
} else {
    Write-Host "OK: Azure CLI installed" -ForegroundColor Green
}

# ── 2. Docker + Jaeger ────────────────────────────────────────────────────
Write-Host "`nStarting Docker services (Jaeger OTLP)..." -ForegroundColor Cyan

# Ensure Docker is running. $LASTEXITCODE, not try/catch: a native command that exits non-zero
# does not throw, so the catch this used to rely on never ran and the script carried on to a
# confusing `docker compose` failure.
docker info 2>$null | Out-Null
if ($LASTEXITCODE -ne 0) {
    Write-Host "Docker is not running. Please start Docker Desktop first." -ForegroundColor Red
    exit 1
}

# Start Jaeger via docker compose (Table Storage uses real Azure Table Storage)
Push-Location $RepoRoot
try {
    docker compose up -d
    if ($LASTEXITCODE -ne 0) {
        Write-Host "WARNING: Failed to start Jaeger (exit $LASTEXITCODE)." -ForegroundColor Yellow
    } else {
        Write-Host "OK: Jaeger started (UI on http://localhost:16686)" -ForegroundColor Green
    }
} finally {
    Pop-Location
}

# ── 3. Azure CLI Login Check ──────────────────────────────────────────────
Write-Host "`nChecking Azure CLI login status..." -ForegroundColor Cyan
$azAccount = az account show 2>$null | ConvertFrom-Json
if ($LASTEXITCODE -ne 0 -or -not $azAccount) {
    Write-Host "Not logged into Azure. Running 'az login'..." -ForegroundColor Yellow
    az login
    if ($LASTEXITCODE -ne 0) {
        Write-Host "WARNING: Azure login failed. Key Vault and Azure Table Storage access will not work." -ForegroundColor Yellow
    }
} else {
    Write-Host "OK: Logged in as $($azAccount.user.name) [subscription: $($azAccount.name)]" -ForegroundColor Green
}

# ── 4. Stop Orphaned Local App Processes ──────────────────────────────────
Write-Host "`nChecking for orphaned processes on ports 5000-5003..." -ForegroundColor Cyan
$orphaned = Get-NetTCPConnection -LocalPort 5000,5001,5002,5003 -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty OwningProcess -Unique
if ($orphaned) {
    # $pid would shadow the read-only automatic $PID variable and throw in PS7
    foreach ($procId in $orphaned) {
        $proc = Get-Process -Id $procId -ErrorAction SilentlyContinue
        if ($proc -and $proc.ProcessName -in @("dotnet", "PoRepoLineTracker.Api")) {
            Write-Host "  Stopping orphaned $($proc.ProcessName) process PID $procId" -ForegroundColor Yellow
            Stop-Process -Id $procId -Force
        }
    }
    Write-Host "OK: Orphaned processes cleared" -ForegroundColor Green
} else {
    Write-Host "OK: No orphaned app processes found" -ForegroundColor Green
}

# ── Done ───────────────────────────────────────────────────────────────────
Write-Host "`n=== Setup Complete ===" -ForegroundColor Cyan
Write-Host "Run the app with: dotnet run --project src/PoRepoLineTracker.Api --launch-profile https" -ForegroundColor White
Write-Host "App will be available at https://localhost:5001 (HTTP: http://localhost:5002)" -ForegroundColor White
