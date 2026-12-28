#Requires -Version 7.0
<#
.SYNOPSIS
Runs the checked-in T-SQL differential probe cases against a disposable Docker SQL Server container.

.DESCRIPTION
Reads every JSON file in tests/Probes/Tsql, combines each case's setup and query into one SQL Server batch (so DECLARE
variables stay in scope), and compares the normalised rows ("|" separated, NULL as "NULL") with the checked-in expected
results. An <c>error</c> case asserts that SQL Server failed with a message containing the recorded substring. Those
expectations are also asserted against SharpCoreDB by TsqlDifferentialProbeTests (both storage layouts).

.PARAMETER Image
SQL Server container image. Defaults to mcr.microsoft.com/mssql/server:2025-latest: the corpus carries the
`JSON_CONTAINS` cases of SQL Server 2025 (issue #1051), which the 2022 image does not have.

.PARAMETER ContainerName
Name of the disposable container. Defaults to scdb-tsql-probe.

.PARAMETER Instance
An existing SQL Server instance to run the corpus against with Windows authentication instead of starting a Docker
container — `(localdb)\MSSQLLocalDB` on a machine with SQL Server LocalDB, say. The cases run in a scratch database
(see ScratchDatabase) that is created and dropped by the script, so the server's own databases are untouched.
#>
[CmdletBinding()]
param(
    [string]$Image = 'mcr.microsoft.com/mssql/server:2025-latest',
    [string]$ContainerName = 'scdb-tsql-probe',
    [string]$Instance,
    [string]$ScratchDatabase = 'scdb_tsql_probe'
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$casesDir = Join-Path $root 'tests/Probes/Tsql'
if (-not (Test-Path -LiteralPath $casesDir)) {
    throw "Probe folder not found: $casesDir"
}

$cases = @()
foreach ($file in Get-ChildItem -LiteralPath $casesDir -Filter '*.json' | Sort-Object Name) {
    foreach ($case in (Get-Content -LiteralPath $file.FullName -Raw | ConvertFrom-Json)) {
        $cases += $case
    }
}

if ($cases.Count -eq 0) {
    throw "No probe cases in $casesDir"
}

$probeAuth = [Guid]::NewGuid().ToString() + [Guid]::NewGuid().ToString().ToUpperInvariant() +
    [char]33 + [char]65 + [char]97 + [char]49
$started = $false
$sqlcmd = '/opt/mssql-tools18/bin/sqlcmd'
$useInstance = -not [string]::IsNullOrWhiteSpace($Instance)
$target = if ($useInstance) { $Instance } else { $Image }

function Invoke-ProbeBatch {
    param([Parameter(Mandatory)][string]$Sql, [switch]$AllowFailure)

    # SET NOCOUNT ON gets its own batch: SQL Server requires CREATE VIEW/PROCEDURE/FUNCTION/TRIGGER to be the first
    # statement in a batch, and the setup/query pair is sometimes preceded by one of those statements. Error text is
    # kept (2>&1) so an `error` case can assert SQL Server's wording.
    $output = if ($useInstance) {
        # An existing instance: the Windows sqlcmd on PATH, Windows authentication, the script's own scratch database.
        & sqlcmd -S $Instance -E -d $ScratchDatabase -h -1 -W -s '|' -Q "SET NOCOUNT ON`nGO`n$Sql" 2>&1
    }
    else {
        & docker exec $ContainerName $sqlcmd -S localhost -U sa -P $probeAuth -C -h -1 -W -s '|' `
            -Q "SET NOCOUNT ON`nGO`n$Sql" 2>&1
    }

    $exit = $LASTEXITCODE
    $lines = @($output | ForEach-Object { ($_ | Out-String).TrimEnd("`r").Trim() } | Where-Object { $_ -ne '' })
    if ($exit -ne 0 -and -not $AllowFailure) {
        throw "sqlcmd failed (exit $exit) for: $Sql"
    }

    # sqlcmd answers exit code 0 even when the batch failed, so a failed batch is also read from the message header
    # ("Msg 208, Level 16, …") — the error cases assert that header's text.
    $failed = $exit -ne 0 -or (($lines -join "`n") -match 'Msg \d+,')
    return @{ Lines = $lines; ExitCode = $exit; Failed = $failed }
}

function Reset-ProbeDatabase {
    # Every case starts from a clean schema: the cases create the same table names (t, s, …), and without a reset the
    # second case that creates `t` fails with "There is already an object named 't' in the database".
    $sql = @"
DECLARE @sql nvarchar(max) = N'';
SELECT @sql += N'DROP TABLE dbo.' + QUOTENAME(name) + N';' FROM sys.tables WHERE is_ms_shipped = 0;
EXEC sp_executesql @sql;
"@
    $null = Invoke-ProbeBatch -Sql $sql -AllowFailure
}

function Join-ProbeStatements {
    param([Parameter(Mandatory)][string[]]$Statements)

    $lines = [System.Collections.Generic.List[string]]::new()
    foreach ($statement in $Statements) {
        $trimmed = $statement.Trim().TrimEnd(';')
        if ($trimmed -match '^(?i:CREATE\s+(?:OR\s+ALTER\s+)?(?:VIEW|PROC(?:EDURE)?|FUNCTION|TRIGGER))\b') {
            if ($lines.Count -gt 0 -and $lines[$lines.Count - 1] -ne 'GO') {
                $lines.Add('GO')
            }

            $lines.Add("$trimmed;")
            $lines.Add('GO')
            continue
        }

        $lines.Add("$trimmed;")
    }

    return $lines -join "`n"
}

try {
    if ($useInstance) {
        # An existing instance: nothing to start — one scratch database holds the cases and is dropped afterwards, so the
        # server's own databases are never touched.
        $setup = "SET NOCOUNT ON; IF DB_ID('$ScratchDatabase') IS NOT NULL BEGIN ALTER DATABASE [$ScratchDatabase] " +
            "SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$ScratchDatabase]; END; CREATE DATABASE [$ScratchDatabase];"
        $null = & sqlcmd -S $Instance -E -d master -h -1 -W -Q $setup 2>&1
        if ($LASTEXITCODE -ne 0) {
            throw "Cannot create the scratch database $ScratchDatabase on $Instance"
        }
    }
    else {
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
    }

    $failures = [System.Collections.Generic.List[string]]::new()
    foreach ($case in $cases) {
        $name = [string]$case.name
        try {
            Reset-ProbeDatabase
            $statements = @()
            foreach ($setup in $case.setup) {
                $statements += ([string]$setup).Trim().TrimEnd(';')
            }

            $statements += ([string]$case.query).Trim().TrimEnd(';')
            $batch = Join-ProbeStatements -Statements $statements

            if ($case.PSObject.Properties['error']) {
                $expectedError = [string]$case.error
                $result = Invoke-ProbeBatch -Sql $batch -AllowFailure
                if (-not $result.Failed) {
                    $failures.Add("$name`: expected an error containing '$expectedError', but SQL Server succeeded")
                    continue
                }

                if (-not (($result.Lines -join "`n").Contains($expectedError, [System.StringComparison]::Ordinal))) {
                    $failures.Add("$name`: expected an error containing '$expectedError', SQL Server said [$($result.Lines -join ' / ')]")
                }

                continue
            }

            $actual = @((Invoke-ProbeBatch -Sql $batch).Lines)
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

    Write-Host "T-SQL probes passed: $($cases.Count) case(s) against $target" -ForegroundColor Green
}
finally {
    if ($useInstance) {
        $teardown = "IF DB_ID('$ScratchDatabase') IS NOT NULL BEGIN ALTER DATABASE [$ScratchDatabase] " +
            "SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$ScratchDatabase]; END;"
        & sqlcmd -S $Instance -E -d master -h -1 -W -Q $teardown 2>$null | Out-Null
    }
    elseif ($started) {
        & docker rm -f $ContainerName 2>$null | Out-Null
    }
}
