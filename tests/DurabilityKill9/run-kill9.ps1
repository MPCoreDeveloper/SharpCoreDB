<#
.SYNOPSIS
    Runs the kill -9 / restart durability suite (issue #913).

.DESCRIPTION
    Builds SharpCoreDB.Server in Release — the harness starts that build as a real process — builds the server
    integration tests, and runs the manual DurabilityKill9Tests class: four concurrent PostgreSQL-wire writers,
    kill -9 at three points (a fixed acknowledgement count, a random instant, a commit in flight on every writer),
    restart on the same data directory, verify.

    FullSync must lose no acknowledged commit; Async must open cleanly with whole rows. Exit code 0 when both pass.

.PARAMETER SkipBuild
    Skip the two dotnet build steps (the server and the test project must already be built in Release).

.EXAMPLE
    .\run-kill9.ps1
    .\run-kill9.ps1 -SkipBuild
#>
[CmdletBinding()]
param(
    [switch]$SkipBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$RepoRoot      = Resolve-Path "$PSScriptRoot/../.."
$ServerProject = Join-Path $RepoRoot "src/SharpCoreDB.Server/SharpCoreDB.Server.csproj"
$TestsProject  = Join-Path $RepoRoot "tests/SharpCoreDB.Server.IntegrationTests/SharpCoreDB.Server.IntegrationTests.csproj"
$TestExe       = Join-Path $RepoRoot "tests/SharpCoreDB.Server.IntegrationTests/bin/Release/net11.0/SharpCoreDB.Server.IntegrationTests.exe"

Push-Location $RepoRoot
try {
    if (-not $SkipBuild) {
        Write-Host "[kill9] Building SharpCoreDB.Server (Release)..." -ForegroundColor Cyan
        dotnet build $ServerProject -c Release --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "Server build failed." }

        Write-Host "[kill9] Building the server integration tests (Release)..." -ForegroundColor Cyan
        dotnet build $TestsProject -c Release --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "Test build failed." }
    }

    if (-not (Test-Path $TestExe)) {
        throw "Test executable not found: $TestExe (run without -SkipBuild)."
    }

    Write-Host "[kill9] Running DurabilityKill9Tests (manual: kill -9 against the real server process)..." -ForegroundColor Cyan
    & $TestExe -filterVSTest "FullyQualifiedName~DurabilityKill9Tests"
    $exitCode = $LASTEXITCODE

    if ($exitCode -eq 0) {
        Write-Host "[kill9] PASS - every acknowledged commit survived (FullSync); Async opened cleanly." -ForegroundColor Green
    } else {
        Write-Host "[kill9] FAIL - an acknowledged commit was lost or the server did not recover (exit code $exitCode)." -ForegroundColor Red
    }

    exit $exitCode
} finally {
    Pop-Location
}
