#Requires -Version 7.0
<#
.SYNOPSIS
Runs the checked-in PostgreSQL differential probe cases against a disposable Docker PostgreSQL instance.

.DESCRIPTION
Reads tests/Probes/Postgres/probes.json and executes every setup statement and query through psql in a fresh
disposable container, normalising NULL as "NULL" and columns with "|". The expected rows in that file are the
normalised results from PostgreSQL and are also asserted against SharpCoreDB by PostgresDifferentialProbeTests.

.PARAMETER Image
PostgreSQL container image. Defaults to postgres:17-alpine.

.PARAMETER ContainerName
Name of the disposable container. Defaults to scdb-postgres-probe.

.EXAMPLE
pwsh ./scripts/run-postgres-probe.ps1
#>
[CmdletBinding()]
param(
    [string]$Image = 'postgres:17-alpine',
    [string]$ContainerName = 'scdb-postgres-probe'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$casesPath = Join-Path $root 'tests/Probes/Postgres/probes.json'
if (-not (Test-Path -LiteralPath $casesPath)) {
    throw "Probe cases not found: $casesPath"
}

$cases = Get-Content -LiteralPath $casesPath -Raw | ConvertFrom-Json
if (-not $cases) {
    throw "No probe cases in $casesPath"
}

function Invoke-ProbeSql {
    param([Parameter(Mandatory)][string]$Sql)

    $output = & docker exec $ContainerName psql -U postgres -d postgres `
        -X -q -A -t -F '|' -P 'null=NULL' -v ON_ERROR_STOP=1 -c $Sql 2>$null
    if ($LASTEXITCODE -ne 0) {
        throw "psql failed (exit $LASTEXITCODE) for: $Sql"
    }

    return @($output | ForEach-Object { $_.TrimEnd("`r") })
}

$started = $false
try {
    $existing = & docker ps -a --format '{{.Names}}' 2>$null | Where-Object { $_ -eq $ContainerName }
    if ($existing) {
        & docker rm -f $ContainerName 2>$null | Out-Null
    }

    & docker run --rm -d --name $ContainerName `
        -e POSTGRES_PASSWORD=postgres -e POSTGRES_USER=postgres -e POSTGRES_DB=postgres `
        $Image | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to start PostgreSQL container from $Image"
    }

    $started = $true
    $ready = $false
    for ($attempt = 0; $attempt -lt 60; $attempt++) {
        & docker exec $ContainerName pg_isready -U postgres 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) {
            $ready = $true
            break
        }

        Start-Sleep -Seconds 1
    }

    if (-not $ready) {
        throw "PostgreSQL container $ContainerName did not become ready"
    }

    $failures = [System.Collections.Generic.List[string]]::new()
    foreach ($case in $cases) {
        $name = [string]$case.name
        try {
            foreach ($setup in $case.setup) {
                Invoke-ProbeSql -Sql ([string]$setup) | Out-Null
            }

            $actual = @(Invoke-ProbeSql -Sql ([string]$case.query))
            $expected = @($case.expected | ForEach-Object { [string]$_ })
            if ($actual.Count -ne $expected.Count) {
                $failures.Add("$name`: expected [$($expected -join ', ')], actual [$($actual -join ', ')]")
                continue
            }

            for ($i = 0; $i -lt $expected.Count; $i++) {
                if (-not [string]::Equals($actual[$i], $expected[$i], [System.StringComparison]::Ordinal)) {
                    $failures.Add("$name`: expected [$($expected -join ', ')], actual [$($actual -join ', ')]")
                    break
                }
            }
        }
        catch {
            $failures.Add("$name`: $($_.Exception.Message)")
        }
    }

    if ($failures.Count -gt 0) {
        $failures | ForEach-Object { Write-Host "FAIL $_" -ForegroundColor Red }
        throw "$($failures.Count) PostgreSQL probe case(s) failed"
    }

    Write-Host "PostgreSQL probes passed: $($cases.Count) case(s) against $Image" -ForegroundColor Green
}
finally {
    if ($started) {
        & docker rm -f $ContainerName 2>$null | Out-Null
    }
}
