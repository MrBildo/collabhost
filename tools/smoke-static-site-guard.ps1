<#
.SYNOPSIS
    Boots an extracted Collabhost archive with its bundled proxy and checks the
    static-site folder rule end to end, on the real proxy and filesystem.

.DESCRIPTION
    Runs on Linux, macOS and Windows (PowerShell 7). Starts Collabhost from
    -InstallDir with a fresh data folder, proxy ports above 1024 and a known
    admin key, then:

    1. Storage tripwire. Collabhost logs where it believes the proxy keeps its
       keys ("the proxy's data folder (as launched)"). After the proxy's first
       configuration load the local certificate authority's root key must exist
       there. That measures where the proxy really wrote, under the environment
       Collabhost really gave it, rather than a model of it.
    2. Control. A static site at a folder of its own serves a marker file.
    3. Swap. The site's folder is replaced by a link to Collabhost's data
       folder and the proxy reloaded: the site must answer 503, not the
       database.
    4. Registration refuses a site at the install folder, one whose folder text
       has a placeholder, and a relative one.

    Each request to a site goes to 127.0.0.1 over HTTPS with the site's host
    name, through curl's --resolve, and skips certificate checks: the proxy's
    local authority isn't trusted on the runner, and trust isn't what's tested.

.PARAMETER InstallDir
    The extracted archive: collabhost and the proxy binary side by side.

.PARAMETER SafeRoot
    A folder outside Collabhost's own, for the site. On macOS pass a folder
    under $TMPDIR, whose path goes through /var, a link to /private/var, so
    the folder comparison sees through a linked parent.
#>
# Write-Host is intentional: this runs as a CI step and its output is the job log.
[Diagnostics.CodeAnalysis.SuppressMessageAttribute('PSAvoidUsingWriteHost', '')]
[CmdletBinding()]
param
(
    [Parameter(Mandatory)] [string]$InstallDir,
    [Parameter(Mandatory)] [string]$SafeRoot,
    [int]$Port = 58400,
    [int]$HttpPort = 18080,
    [int]$HttpsPort = 18443,
    [string]$BaseDomain = 'guard.test',
    [int]$TimeoutSeconds = 90
)

$ErrorActionPreference = 'Stop'

$exe = Join-Path $InstallDir ($IsWindows ? 'collabhost.exe' : 'collabhost')
$dataDir = Join-Path $InstallDir 'data'
$adminKey = '01GUARDSMOKE0KEY000000000'
$url = "http://localhost:$Port"
$headers = @{ 'X-User-Key' = $adminKey }
$curl = (Get-Command curl -CommandType Application | Select-Object -First 1).Source
$log = Join-Path $SafeRoot 'collabhost-guard.log'
$errLog = Join-Path $SafeRoot 'collabhost-guard.err.log'
$site = Join-Path $SafeRoot 'guard-site'

function Write-Failure
{
    param([string]$Message)

    Write-Host "--- Collabhost log (last 80 lines) ---"
    if (Test-Path -LiteralPath $log) { Get-Content -LiteralPath $log -Tail 80 | ForEach-Object { Write-Host $_ } }
    if (Test-Path -LiteralPath $errLog) { Get-Content -LiteralPath $errLog -Tail 40 | ForEach-Object { Write-Host $_ } }
    throw $Message
}

function Wait-Until
{
    param([scriptblock]$Condition, [string]$What)

    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline)
    {
        $result = & $Condition
        if ($result) { return $result }
        Start-Sleep -Milliseconds 500
    }
    Write-Failure "Timed out waiting for: $What"
}

# Status code and body of an HTTPS request for a site's host name, sent to 127.0.0.1.
function Get-Site
{
    param([string]$Slug, [string]$Path)

    $hostName = "$Slug.$BaseDomain"
    $body = Join-Path $SafeRoot 'curl-body.txt'
    $code = & $curl -sk -o $body -w '%{http_code}' --max-time 10 `
        --resolve "${hostName}:${HttpsPort}:127.0.0.1" "https://${hostName}:${HttpsPort}$Path"
    $content = (Test-Path -LiteralPath $body) ? (Get-Content -LiteralPath $body -Raw) : ''
    return [pscustomobject]@{ Code = [int]$code; Body = $content }
}

function Invoke-Api
{
    param([string]$Method, [string]$Path, $Body)

    $parameters = @{
        Method = $Method
        Uri = "$url$Path"
        Headers = $headers
        SkipHttpErrorCheck = $true
    }
    if ($null -ne $Body)
    {
        $parameters.Body = ($Body | ConvertTo-Json -Depth 5)
        $parameters.ContentType = 'application/json'
    }
    $response = Invoke-WebRequest @parameters
    return [pscustomobject]@{ Code = [int]$response.StatusCode; Body = [string]$response.Content }
}

function Register-Site
{
    param([string]$Slug, [string]$Location)

    return Invoke-Api -Method Post -Path '/api/v1/apps' -Body @{
        name = $Slug
        displayName = $Slug
        appTypeSlug = 'static-site'
        values = @{ artifact = @{ location = $Location } }
    }
}

New-Item -ItemType Directory -Force -Path $SafeRoot | Out-Null
if (Test-Path -LiteralPath $dataDir) { Remove-Item -LiteralPath $dataDir -Recurse -Force }

$env:COLLABHOST_ADMIN_KEY = $adminKey
# The installers write the proxy's path into appsettings.json; a bare archive has none.
$env:COLLABHOST_PROXY_BINARY_PATH = Join-Path $InstallDir ($IsWindows ? 'caddy.exe' : 'caddy')
$env:COLLABHOST_PROXY_LISTEN_ADDRESS = ":$HttpPort,:$HttpsPort"
$env:COLLABHOST_PROXY_BASE_DOMAIN = $BaseDomain

$process = Start-Process -FilePath $exe -WorkingDirectory $SafeRoot -PassThru `
    -RedirectStandardOutput $log -RedirectStandardError $errLog

try
{
    Wait-Until -What 'the proxy to report running' -Condition {
        try { (Invoke-RestMethod -Uri "$url/api/v1/status").proxyState -eq 'running' } catch { $false }
    } | Out-Null

    # 1. Storage tripwire.
    $storage = Wait-Until -What "the log line naming the proxy's data folder" -Condition {
        if (-not (Test-Path -LiteralPath $log)) { return $null }
        $match = Select-String -LiteralPath $log -Pattern "the proxy's data folder \(as launched\) at (.+)$" | Select-Object -First 1
        if ($match) { $match.Matches[0].Groups[1].Value.Trim() } else { $null }
    }
    Write-Host "Collabhost says the proxy keeps its keys in: $storage"
    $rootKey = Join-Path $storage 'pki' 'authorities' 'local' 'root.key'
    Wait-Until -What "the proxy's root key at $rootKey" -Condition { Test-Path -LiteralPath $rootKey } | Out-Null
    Write-Host "Tripwire passed: the proxy wrote its root key where Collabhost computed ($rootKey)."

    # 2. Control.
    New-Item -ItemType Directory -Force -Path $site | Out-Null
    Set-Content -LiteralPath (Join-Path $site 'marker.txt') -Value 'guard-marker' -NoNewline

    $registered = Register-Site -Slug 'guard-site' -Location $site
    if ($registered.Code -ne 201) { Write-Failure "Registering a site at its own folder returned $($registered.Code): $($registered.Body)" }
    $started = Invoke-Api -Method Post -Path '/api/v1/apps/guard-site/start'
    if ($started.Code -ne 200) { Write-Failure "Starting the site returned $($started.Code): $($started.Body)" }

    $served = Wait-Until -What 'the site to serve its marker' -Condition {
        $response = Get-Site -Slug 'guard-site' -Path '/marker.txt'
        if ($response.Code -eq 200 -and $response.Body -eq 'guard-marker') { $response } else { $null }
    }
    Write-Host "Control passed: the site serves its own folder ($($served.Code))."

    # 3. Swap the folder for a link to the data folder.
    Remove-Item -LiteralPath $site -Recurse -Force
    if ($IsWindows)
    {
        New-Item -ItemType Junction -Path $site -Target $dataDir | Out-Null
    }
    else
    {
        New-Item -ItemType SymbolicLink -Path $site -Target $dataDir | Out-Null
    }
    $reload = Invoke-Api -Method Post -Path '/api/v1/proxy/reload'
    if ($reload.Code -ge 300) { Write-Failure "Reloading the proxy returned $($reload.Code): $($reload.Body)" }

    # The reload only queues a sync, so the link serves until that sync runs: the gap between
    # checks that INSTALL.md names. What this proves is that the next sync refuses the site.
    Wait-Until -What "the site to answer 503 after the sync (it serves the data folder until then)" -Condition {
        (Get-Site -Slug 'guard-site' -Path '/collabhost.db').Code -eq 503
    } | Out-Null
    Write-Host 'Swap passed: the site answers 503 once its folder links to the data folder.'

    # 4. Registration refusals.
    $refusals = [ordered]@{
        'the install folder' = $InstallDir
        'a placeholder in the folder text' = (Join-Path $SafeRoot 'a{http.request.header.X-Root}')
        'a relative folder' = '.'
    }
    $index = 0
    foreach ($case in $refusals.GetEnumerator())
    {
        $index++
        $response = Register-Site -Slug "guard-refused-$index" -Location $case.Value
        if ($response.Code -ne 400) { Write-Failure "Registering a site at $($case.Key) returned $($response.Code), not 400: $($response.Body)" }
        Write-Host "Refused as expected: $($case.Key) ($($response.Code))."
    }

    Write-Host 'Static-site folder guard smoke passed.'
}
finally
{
    if (-not $process.HasExited)
    {
        Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
        $process.WaitForExit(10000) | Out-Null
    }
    # The proxy is Collabhost's child; on Linux and macOS it can outlive a forced stop.
    Get-Process -Name caddy -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and $_.Path.StartsWith($InstallDir, [StringComparison]::OrdinalIgnoreCase) } |
            Stop-Process -Force -ErrorAction SilentlyContinue
    if (Test-Path -LiteralPath $site) { Remove-Item -LiteralPath $site -Force -Recurse:(-not (Get-Item -LiteralPath $site).LinkTarget) }
}
