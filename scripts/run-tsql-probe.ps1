#Requires -Version 7.0
<#
.SYNOPSIS
Runs the checked-in T-SQL differential probe cases against a disposable Docker SQL Server container.

.DESCRIPTION
Reads tests/Probes/Tsql/probes.json, combines each case's setup and query into one SQL Server batch (so DECLARE
variables stay in scope), and compares the normalised rows ("|" separated, NULL as "NULL") with the checked-in expected
results. Those expected results are also asserted against SharpCoreDB by TsqlDifferentialProbeTests.

.PARAMETER Image
SQL Server container image. Defaults to mcr.microsoft.com/mssql/server:2022-latest.

.PARAMETER ContainerName
Name of the disposable container. Defaults to scdb-tsql-probe.
#>
[CmdletBinding()]
param(
    [string]$Image = 'mcr.microsoft.com/mssql/server:2022-latest',
    [string]$ContainerName = 'scdb-tsql-probe'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$casesPath = Join-Path $root 'tests/Probes/Tsql/probes.json'
if (-not (Test-Path -LiteralPath $casesPath)) {
    throw "Probe cases not found: $casesPath"
}

$cases = Get-Content -LiteralPath $casesPath -Raw | ConvertFrom-Json
if (-not $cases) {
    throw "No probe cases in $casesPath"
}

$probeAuth = [Guid]::NewGuid().ToString() + [Guid]::NewGuid().ToString().ToUpperInvariant() +
    [char]33 + [char]65 + [char]97 + [char]49
$started = $false
$sqlcmd = '/opt/mssql-tools18/bin/sqlcmd'

function Invoke-ProbeBatch {
    param([Parameter(Mandatory)][string]$Sql)

    $output = & docker exec $ContainerName $sqlcmd -S localhost -U sa -P $probeAuth -C -h -1 -W -s '|' `
        -Q "SET NOCOUNT ON; $Sql" 2>$null
    if ($LASTEXITCODE -ne 0) {
        throw "sqlcmd failed (exit $LASTEXITCODE) for: $Sql"
    }

    return @($output | ForEach-Object { $_.TrimEnd("`r").Trim() } | Where-Object { $_ -ne '' })
}

try {
    $existing = & docker ps -a --format '{{.Names}}' 2>$null | Where-Object { $_ -eq $ContainerName }
    if ($existing) {
        & docker rm -f $ContainerName 2>$null | Out-Null
    }

    & docker run --rm -d --name $ContainerName `
        -e ACCEPT_EULA=Y -e MSSQL_SA_PASSWORD=$probeAuth -e MSSQL_PID=Developer `
        $Image | Out-Null
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to start SQL Server container from $Image"
    }

    $started = $true
    $ready = $false
    for ($attempt = 0; $attempt -lt 90; $attempt++) {
        & docker exec $ContainerName $sqlcmd -S localhost -U sa -P $probeAuth -C -Q 'SELECT 1' 2>$null | Out-Null
        if ($LASTEXITCODE -eq 0) {
            $ready = $true
            break
        }

        Start-Sleep -Seconds 1
    }

    if (-not $ready) {
        throw "SQL Server container $ContainerName did not become ready"
    }

    $failures = [System.Collections.Generic.List[string]]::new()
    foreach ($case in $cases) {
        $name = [string]$case.name
        try {
            $statements = @()
            foreach ($setup in $case.setup) {
                $statements += ([string]$setup).Trim().TrimEnd(';')
            }

            $statements += ([string]$case.query).Trim().TrimEnd(';')
            $actual = @(Invoke-ProbeBatch -Sql ($statements -join ";`n"))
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
        throw "$($failures.Count) T-SQL probe case(s) failed"
    }

    Write-Host "T-SQL probes passed: $($cases.Count) case(s) against $Image" -ForegroundColor Green
}
finally {
    if ($started) {
        & docker rm -f $ContainerName 2>$null | Out-Null
    }
}
