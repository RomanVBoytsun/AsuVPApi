[CmdletBinding(SupportsShouldProcess)]
param()

$ErrorActionPreference = 'Stop'
$iisServer = 'S00-VM-PreProd'
if ([Environment]::MachineName -ne $iisServer) {
    throw "DEV-Work-IIS deployment must run on $iisServer. Current computer: $([Environment]::MachineName)."
}

Set-Location -LiteralPath $PSScriptRoot

$site = 'AsuVPApi'
$target = Join-Path (Join-Path $env:SystemDrive 'inetpub') $site
$appcmd = Join-Path $env:windir 'System32/inetsrv/appcmd.exe'
$release = Join-Path $PSScriptRoot ("artifacts/DEV-Work-IIS/" + [Guid]::NewGuid().ToString('N'))
$offline = Join-Path $target 'app_offline.htm'

function Invoke-Checked {
    param([string]$Command, [string[]]$Arguments)
    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Command failed (exit $LASTEXITCODE)." }
}

if (!$PSCmdlet.ShouldProcess($target, 'Build and publish DEV-Work-IIS release')) { return }
if (!(Test-Path -LiteralPath $target -PathType Container)) { throw "IIS directory missing: $target" }
if (!(Test-Path -LiteralPath (Join-Path $target 'appsettings.Local.json') -PathType Leaf)) {
    throw 'DEV-Work-IIS local settings are missing.'
}
if (Test-Path -LiteralPath $offline) { throw "Deployment already in progress: $offline" }
$pool = Invoke-Checked $appcmd @('list', 'app', "$site/", '/text:applicationPool')
if (!$pool) { throw "IIS application pool not found for $site." }
$physical = Invoke-Checked $appcmd @('list', 'vdir', "$site/", '/text:physicalPath')
if (!$physical -or ([Environment]::ExpandEnvironmentVariables($physical).TrimEnd('\') -ne $target.TrimEnd('\'))) {
    throw "IIS application path does not match $target."
}

Invoke-Checked 'dotnet.exe' @('publish', 'samples/AsuVPApi.Sample/AsuVPApi.Sample.csproj', '-c', 'Release', '-o', $release)
Invoke-Checked 'dotnet.exe' @((Join-Path $release 'AsuVPApi.Sample.dll'), '--migrate-database', '--contentRoot', $target)

$privatePaths = @('web.config', 'App_Data', 'logs', 'app_offline.htm')
$backup = Join-Path (Join-Path $env:SystemDrive 'inetpub/history') "$site-$([DateTime]::UtcNow.ToString('yyyyMMdd-HHmmssfff'))"
New-Item -ItemType Directory -Path $backup | Out-Null
Invoke-Checked 'icacls.exe' @($backup, '/inheritance:r', '/grant:r', '*S-1-5-18:(OI)(CI)F', '*S-1-5-32-544:(OI)(CI)F') | Out-Null

function Copy-PublishedFiles {
    param([string]$Source, [string]$Destination)
    Get-ChildItem -LiteralPath $Source -Force |
        Where-Object { $_.Name -notlike 'appsettings*.json' -and $_.Name -notin $privatePaths } |
        Copy-Item -Destination $Destination -Recurse -Force
}

Set-Content -LiteralPath $offline -Value 'Application update in progress.'
$stopped = $false
try {
    Invoke-Checked $appcmd @('stop', 'apppool', "/apppool.name:$pool") | Out-Null
    $stopped = $true
    Copy-PublishedFiles $target $backup
    try {
        Copy-PublishedFiles $release $target
    } catch {
        Copy-PublishedFiles $backup $target
        throw
    }
} finally {
    Remove-Item -LiteralPath $offline -Force
    if ($stopped) { Invoke-Checked $appcmd @('start', 'apppool', "/apppool.name:$pool") | Out-Null }
}

$url = 'https://localhost:8443/health/ready'
$response = Invoke-RestMethod -Uri $url -TimeoutSec 45
if ($response.status -ne 'Healthy') { throw "Readiness check failed: $url" }
Write-Output "$site published. Readiness: $($response.status). Backup: $backup"
