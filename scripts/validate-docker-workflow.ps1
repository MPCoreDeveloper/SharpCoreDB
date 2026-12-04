# Regression check for the tag/version logic of the Docker release workflow.
#
# It extracts the real `run:` block of the "Compute image tags" step from
# .github/workflows/docker-publish.yml and executes it with simulated GitHub event variables, so the
# behaviour that decides which image tags a release produces is testable without a 12-minute multi-arch
# build — and without keeping a copy of the logic that can drift from the workflow.
#
# Cases that must hold for every release:
#   * a green master pipeline resolves the version from SharpCoreDB.Server.csproj and is a release
#   * a `v*` tag resolves the version from the tag and never takes part in the skip lookup
#   * a manual dispatch with a version is a release; without one it tags the short SHA and never `latest`
#   * a version that is not a release version is refused
#
# The GHCR "already published" outcome is reported but not asserted: it depends on the registry's current
# state. Run it after editing the workflow:
#   pwsh scripts/validate-docker-workflow.ps1

$ErrorActionPreference = 'Stop'
$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$workflow = Join-Path $repoRoot '.github/workflows/docker-publish.yml'
$csproj = Join-Path $repoRoot 'src/SharpCoreDB.Server/SharpCoreDB.Server.csproj'

$lines = Get-Content $workflow
$start = ($lines | Select-String -Pattern '^    - name: Compute image tags$' | Select-Object -First 1).LineNumber
if (-not $start) { throw "The 'Compute image tags' step was not found in $workflow." }

$runIndex = $null
for ($i = $start; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match '^      run: \|$') { $runIndex = $i; break }
}
if ($null -eq $runIndex) { throw 'The run: block of that step was not found.' }

$body = New-Object System.Collections.Generic.List[string]
for ($i = $runIndex + 1; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match '^        ') { $body.Add($lines[$i].Substring(8)) }
    elseif ($lines[$i].Trim() -eq '') { $body.Add('') }
    else { break }
}

# GitHub expands ${{ }} before PowerShell sees the script; do the same for the one expression it contains.
$code = ($body -join "`n") -replace '\$\{\{ env\.IMAGE_NAME \}\}', 'ghcr.io/mpcoredeveloper/sharpcoredb-server'

function Invoke-ComputeStep {
    param([hashtable]$Vars)

    $env:GITHUB_OUTPUT = [System.IO.Path]::GetTempFileName()
    $env:REGISTRY = 'ghcr.io'
    $env:IMAGE_NAME = 'ghcr.io/mpcoredeveloper/sharpcoredb-server'
    $env:EVENT_NAME = ''
    $env:REF_TYPE = ''
    $env:REF_NAME = ''
    $env:SHA = 'abcdef1234567890'
    $env:INPUT_VERSION = ''
    foreach ($key in $Vars.Keys) { Set-Content -Path "env:$key" -Value $Vars[$key] }

    $failed = $null
    $log = $null
    try { $log = (& ([scriptblock]::Create($code)) 2>&1 | Out-String) }
    catch { $failed = $_.Exception.Message }

    $outputs = @{}
    if (Test-Path $env:GITHUB_OUTPUT) {
        Get-Content $env:GITHUB_OUTPUT | ForEach-Object {
            if ($_ -match '^(?<k>[^=]+)=(?<v>.*)$') { $outputs[$Matches.k] = $Matches.v }
        }
        Remove-Item $env:GITHUB_OUTPUT -Force
    }

    [pscustomobject]@{ Failed = $failed; Outputs = $outputs; Log = $log }
}

Push-Location $repoRoot
try {
    $declared = (dotnet msbuild $csproj -getProperty:Version | Out-String).Trim()

    $cases = @(
        @{ Name = 'workflow_run: version comes from the project'; Vars = @{ EVENT_NAME = 'workflow_run' };
           Expect = { param($r) $null -eq $r.Failed -and $r.Outputs['version'] -eq $declared -and $r.Outputs['release'] -eq 'true' -and $r.Outputs['source'] -eq 'green CI on master' } }
        @{ Name = 'tag v2.3.1: version comes from the tag'; Vars = @{ EVENT_NAME = 'push'; REF_TYPE = 'tag'; REF_NAME = 'v2.3.1' };
           Expect = { param($r) $null -eq $r.Failed -and $r.Outputs['version'] -eq '2.3.1' -and $r.Outputs['release'] -eq 'true' -and $r.Outputs['skip'] -eq 'false' } }
        @{ Name = 'dispatch version=2.3.1: release'; Vars = @{ EVENT_NAME = 'workflow_dispatch'; REF_TYPE = 'branch'; INPUT_VERSION = '2.3.1' };
           Expect = { param($r) $null -eq $r.Failed -and $r.Outputs['version'] -eq '2.3.1' -and $r.Outputs['release'] -eq 'true' } }
        @{ Name = 'dispatch without version: SHA tag, no latest'; Vars = @{ EVENT_NAME = 'workflow_dispatch'; REF_TYPE = 'branch' };
           Expect = { param($r) $null -eq $r.Failed -and $r.Outputs['version'] -eq 'abcdef1' -and $r.Outputs['release'] -eq 'false' -and $r.Outputs['tags'] -notmatch 'latest' } }
        @{ Name = 'dispatch version=banana: refused'; Vars = @{ EVENT_NAME = 'workflow_dispatch'; REF_TYPE = 'branch'; INPUT_VERSION = 'banana' };
           Expect = { param($r) $null -ne $r.Failed } }
    )

    $failures = 0
    foreach ($case in $cases) {
        $result = Invoke-ComputeStep -Vars $case.Vars
        $passed = & $case.Expect $result
        if (-not $passed) { $failures++ }
        '{0} {1}' -f ($passed ? 'PASS' : 'FAIL'), $case.Name
        if (-not $passed) {
            "     outputs: {0}" -f (($result.Outputs.GetEnumerator() | Sort-Object Name | ForEach-Object { "$($_.Key)=$($_.Value)" }) -join ', ')
            if ($result.Failed) { "     failure: $($result.Failed)" }
        }
        if ($case.Name -like 'workflow_run:*') {
            "     note: GHCR already publishes $declared -> skip=$($result.Outputs['skip']) (either value is valid; the build is skipped only when the tag exists)"
        }
    }

    if ($failures -gt 0) {
        Write-Host "`nDocker workflow tag logic: FAILED ($failures of $($cases.Count) cases)" -ForegroundColor Red
        exit 1
    }

    Write-Host "`nDocker workflow tag logic: PASSED ($($cases.Count) cases)" -ForegroundColor Green
}
finally {
    Pop-Location
}
