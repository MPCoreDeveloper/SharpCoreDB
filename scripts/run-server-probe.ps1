<#
.SYNOPSIS
    Consumer-shaped release gate for the SharpCoreDB server image (issue #553).

.DESCRIPTION
    Starts the given server image with a mounted TLS-certificate directory and admin credentials, waits for the
    health endpoint, then runs tools/SharpCoreDB.ServerProbe against it using only the client stack ("a real
    client does a real session"). Exits non-zero when any probe check fails, so a broken image cannot be released.

    The server refuses to start without a TLS certificate, so this script mounts a certificate directory that
    must already contain the certificate the image is configured to load (default: server.pfx) and passes the
    matching configuration through environment variables. The admin credentials must match what the image's
    database was provisioned with.

.PARAMETER Image
    Full image reference, e.g. ghcr.io/mpcoredeveloper/sharpcoredb-server:2.3.3

.PARAMETER CertDir
    Host directory containing the TLS certificate (default file name: server.pfx). Mounted read-only at /app/certs.

.PARAMETER ProbePassword
    Password for the probe admin user. Required.

.EXAMPLE
    ./scripts/run-server-probe.ps1 -Image ghcr.io/mpcoredeveloper/sharpcoredb-server:2.3.3 -Version 2.3.3 `
        -CertDir ./certs -ProbePassword $env:SERVER_PROBE_PASSWORD
#>
param(
    [Parameter(Mandatory)] [string] $Image,
    [string] $Version = '',
    [Parameter(Mandatory)] [string] $CertDir,
    [string] $CertFile = 'server.pfx',
    [string] $CertPassword = '',
    [string] $Database = 'master',
    [string] $ProbeUser = 'admin',
    [Parameter(Mandatory)] [string] $ProbePassword,
    [int] $Port = 5001,
    [string] $ContainerName = 'sharpcoredb-probe'
)

$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($ProbeUser)) { $ProbeUser = 'admin' }
if ([string]::IsNullOrWhiteSpace($Database)) { $Database = 'master' }
if (-not (Test-Path (Join-Path $CertDir $CertFile))) {
    throw "Certificate '$CertFile' not found in '$CertDir'. The server will not start without it."
}
$resolvedCert = (Resolve-Path $CertDir).Path

docker rm -f $ContainerName 2>$null | Out-Null
Write-Host "Starting $Image ..."
docker run -d --name $ContainerName `
    -p "${Port}:5001" -p '8443:8443' `
    -v "${resolvedCert}:/app/certs:ro" `
    -e "Security__TlsCertificatePath=/app/certs/$CertFile" `
    -e "Security__TlsCertificatePassword=$CertPassword" `
    -e "SHARPCOREDB_PROBE_USER=$ProbeUser" `
    -e "SHARPCOREDB_PROBE_PASSWORD=$ProbePassword" `
    $Image | Out-Null
if ($LASTEXITCODE -ne 0) { throw "docker run failed for $Image" }

try {
    Write-Host 'Waiting for https://localhost:8443/health ...'
    $ready = $false
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep -Seconds 2
        docker exec $ContainerName curl -fsk https://localhost:8443/health *> $null
        if ($LASTEXITCODE -eq 0) { $ready = $true; break }
        $state = (docker inspect -f '{{.State.Status}}' $ContainerName | Out-String).Trim()
        if ($state -eq 'exited') { break }
    }
    if (-not $ready) {
        docker logs $ContainerName
        throw 'Server did not become healthy in time.'
    }

    $env:SHARPCOREDB_SERVER = "localhost:$Port"
    $env:SHARPCOREDB_DATABASE = $Database
    $env:SHARPCOREDB_USER = $ProbeUser
    $env:SHARPCOREDB_PASSWORD = $ProbePassword
    $env:SHARPCOREDB_TLS = 'true'
    if ($Version) { $env:SHARPCOREDB_EXPECTED_VERSION = $Version }

    dotnet run --project tools/SharpCoreDB.ServerProbe/SharpCoreDB.ServerProbe.csproj -c Release
    if ($LASTEXITCODE -ne 0) {
        docker logs $ContainerName
        throw "ServerProbe failed with exit code $LASTEXITCODE."
    }
}
finally {
    docker stop $ContainerName *> $null
    docker rm -f $ContainerName *> $null
}
