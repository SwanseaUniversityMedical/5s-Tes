<#
.SYNOPSIS
    Starts a local Funnel server wired into the DemoStack.

.DESCRIPTION
    Each run:
      1. Creates (or refreshes) a Funnel user in the TRE RustFS with a new random secret.
      2. Writes C:\funnel\config.yaml from config.template.yaml.
      3. Builds the Funnel image with the Docker CLI added, and (re)starts the funnel-server container.

    Funnel starts task containers on the host's Docker (via the mounted socket), so:
      - task containers are put on the DemoStack network, so they can reach postgres etc.;
      - the work directory is mounted at the same path on the host, so the task containers see the files.

    Only Docker is needed. The RustFS CLI runs from the rustfs/rc image.

.EXAMPLE
    .\start-funnel.ps1
    .\start-funnel.ps1 -Network otherstack_sub-net -DemoStackEnv D:\repos\5S-TES-deployment\DemoStack\.env
#>
[CmdletBinding()]
param(
    # Docker network the DemoStack runs on (compose project name + "_sub-net").
    [string]$Network = "demostack_sub-net",

    # DemoStack .env, read for the TRE RustFS admin credentials (TRES3RootUser / TRES3RootPass).
    # Defaults to the sibling 5S-TES-deployment repo (set below: $PSScriptRoot is empty in param defaults on PowerShell 5.1).
    [string]$DemoStackEnv = "",

    # TRE RustFS as reached from containers via the host's published port. host.docker.internal is
    # mapped explicitly below, so this also works on Linux, not just Docker Desktop.
    [string]$S3Endpoint = "host.docker.internal:9002",

    # Access key of the RustFS user Funnel uses. Its secret is regenerated on every run.
    [string]$FunnelAccessKey = "funnel-local",

    # Where the generated config and Funnel's data live. Kept out of the repo: the config holds a secret.
    [string]$FunnelDir = "C:\funnel",

    [string]$RcImage = "rustfs/rc:v0.1.35",
    [string]$FunnelImage = "quay.io/ohsu-comp-bio/funnel:latest"
)

$ErrorActionPreference = "Stop"

if (-not $DemoStackEnv) {
    $DemoStackEnv = Join-Path $PSScriptRoot "..\..\5S-TES-deployment\DemoStack\.env"
}

function Assert-LastExitCode([string]$what) {
    if ($LASTEXITCODE -ne 0) { throw "$what failed (exit code $LASTEXITCODE)." }
}

function Get-EnvFileValue([string]$path, [string]$name) {
    if (-not (Test-Path $path)) { return $null }
    foreach ($line in Get-Content $path) {
        if ($line -match "^\s*$name\s*=\s*(.*?)\s*$") { return $Matches[1].Trim('"', "'") }
    }
    return $null
}

function New-RandomSecret([int]$length) {
    $chars = [char[]]"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789"
    $bytes = New-Object byte[] $length
    [System.Security.Cryptography.RandomNumberGenerator]::Create().GetBytes($bytes)
    return -join ($bytes | ForEach-Object { $chars[$_ % $chars.Length] })
}

# ---- Checks ----

docker info *> $null
if ($LASTEXITCODE -ne 0) { throw "Docker isn't running." }

docker network inspect $Network *> $null
if ($LASTEXITCODE -ne 0) { throw "Docker network '$Network' not found. Start the DemoStack first, or pass -Network." }

$templatePath = Join-Path $PSScriptRoot "config.template.yaml"
if (-not (Test-Path $templatePath)) { throw "Missing $templatePath." }

New-Item -ItemType Directory -Force -Path $FunnelDir, (Join-Path $FunnelDir "data") | Out-Null

# ---- 1. Funnel user in the TRE RustFS ----

$rootUser = Get-EnvFileValue $DemoStackEnv "TRES3RootUser"
$rootPass = Get-EnvFileValue $DemoStackEnv "TRES3RootPass"
if (-not $rootUser -or -not $rootPass) {
    Write-Warning "TRES3RootUser/TRES3RootPass not found in $DemoStackEnv; using the DemoStack defaults."
    $rootUser = "s3-tre"
    $rootPass = "s3-tre-pass"
}

$funnelSecret = New-RandomSecret 40

Write-Host "Creating/refreshing RustFS user '$FunnelAccessKey'..."

# Credentials go in as environment variables, so they don't appear in the process list.
# The rc alias only lives inside this one container, so all the commands run together.
# Adding an existing user updates its secret, so this is safe to repeat.
$env:RC_ROOT_USER = $rootUser
$env:RC_ROOT_PASS = $rootPass
$env:RC_FUNNEL_KEY = $FunnelAccessKey
$env:RC_FUNNEL_SECRET = $funnelSecret
try {
    docker run --rm --add-host host.docker.internal:host-gateway `
        -e RC_ROOT_USER -e RC_ROOT_PASS -e RC_FUNNEL_KEY -e RC_FUNNEL_SECRET `
        --entrypoint sh $RcImage -c @"
set -e
rc alias set tre http://$S3Endpoint "`$RC_ROOT_USER" "`$RC_ROOT_PASS" > /dev/null
rc admin user add tre "`$RC_FUNNEL_KEY" "`$RC_FUNNEL_SECRET" > /dev/null
rc admin policy attach tre readwrite --user "`$RC_FUNNEL_KEY" > /dev/null 2>&1 || echo 'Note: policy attach returned an error (expected if readwrite is already attached).'
"@
    Assert-LastExitCode "Creating the RustFS user"
}
finally {
    Remove-Item Env:RC_ROOT_USER, Env:RC_ROOT_PASS, Env:RC_FUNNEL_KEY, Env:RC_FUNNEL_SECRET -ErrorAction SilentlyContinue
}

# ---- 2. config.yaml ----

$configPath = Join-Path $FunnelDir "config.yaml"
$config = (Get-Content $templatePath -Raw).
    Replace("__NETWORK__", $Network).
    Replace("__S3_ENDPOINT__", $S3Endpoint).
    Replace("__S3_KEY__", $FunnelAccessKey).
    Replace("__S3_SECRET__", $funnelSecret)

# UTF-8 without a BOM, and LF line endings, for Funnel's YAML parser.
[System.IO.File]::WriteAllText($configPath, $config.Replace("`r`n", "`n"), (New-Object System.Text.UTF8Encoding($false)))
Write-Host "Wrote $configPath"

# ---- 3. Image and container ----

Write-Host "Building funnel-with-cli image..."
@"
FROM docker:24-cli AS dockercli
FROM $FunnelImage
COPY --from=dockercli /usr/local/bin/docker /usr/local/bin/docker
"@ | Set-Content -Path (Join-Path $FunnelDir "Dockerfile") -Encoding ascii

docker build -q -t funnel-with-cli $FunnelDir | Out-Null
Assert-LastExitCode "Building the Funnel image"

docker rm -f funnel-server *> $null

Write-Host "Starting funnel-server..."
docker run -d --name funnel-server `
    --add-host host.docker.internal:host-gateway `
    -p 8000:8000 -p 9090:9090 `
    -v /var/run/docker.sock:/var/run/docker.sock `
    -v "${configPath}:/etc/funnel/config.yaml" `
    -v "$(Join-Path $FunnelDir 'data'):/data" `
    -v /var/lib/funnel:/var/lib/funnel `
    funnel-with-cli server run --config /etc/funnel/config.yaml | Out-Null
Assert-LastExitCode "Starting funnel-server"

Start-Sleep -Seconds 3
docker ps --filter name=funnel-server --format "table {{.Names}}\t{{.Status}}\t{{.Ports}}"
Write-Host ""
docker logs --tail 20 funnel-server
Write-Host ""
Write-Host "Funnel UI:  http://localhost:8000"
Write-Host "Funnel RPC: localhost:9090"
