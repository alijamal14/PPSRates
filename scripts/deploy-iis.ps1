param(
    [string]$RemoteHost = 'Administrator@intelserver-wan',
    [string]$RemoteSitePath = 'C:\inetpub\wwwroot\LiveExchangeRates',
    [string]$AppPoolName = 'LiveExchangeRates',
    [switch]$SkipVerify
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$testProj = Join-Path $repoRoot 'LiveExchangeRates.Tests\LiveExchangeRates.Tests.csproj'
$webProj  = Join-Path $repoRoot 'LiveExchangeRates\LiveExchangeRates.csproj'
$pubDir   = Join-Path $repoRoot 'publish_sc'

Write-Host '==> Running xUnit tests...' -ForegroundColor Cyan
dotnet test $testProj
if ($LASTEXITCODE -ne 0) { throw 'dotnet test failed.' }

Write-Host '==> Publishing self-contained win-x64 release...' -ForegroundColor Cyan
if (Test-Path $pubDir) { Remove-Item $pubDir -Recurse -Force }
dotnet publish $webProj -c Release -r win-x64 --self-contained true -o $pubDir
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

# Patch app binaries plus OpenApi package pair (deps bump can fail startup if only the app DLL is swapped).
$files = @(
    'LiveExchangeRates.dll',
    'LiveExchangeRates.pdb',
    'LiveExchangeRates.deps.json',
    'LiveExchangeRates.runtimeconfig.json',
    'LiveExchangeRates.exe',
    'Microsoft.AspNetCore.OpenApi.dll',
    'Microsoft.OpenApi.dll'
) |
    ForEach-Object { Join-Path $pubDir $_ } |
    Where-Object { Test-Path $_ }

$missing = @('Microsoft.AspNetCore.OpenApi.dll', 'Microsoft.OpenApi.dll') |
    Where-Object { -not (Test-Path (Join-Path $pubDir $_)) }
if ($missing.Count -gt 0) {
    throw "Published output is missing: $($missing -join ', ')"
}

$zipPath = Join-Path $env:TEMP 'pps_deploy_sc.zip'
Compress-Archive -Path $files -DestinationPath $zipPath -Force

Write-Host "==> Uploading patch to $RemoteHost..." -ForegroundColor Cyan
scp -o ConnectTimeout=10 $zipPath "${RemoteHost}:C:/Users/Administrator/pps_deploy_sc.zip"
if ($LASTEXITCODE -ne 0) { throw 'scp upload failed.' }

$deployScript = @"
`$ErrorActionPreference = 'Stop'
Import-Module WebAdministration
`$dest = '$RemoteSitePath'
`$zip  = 'C:\Users\Administrator\pps_deploy_sc.zip'
`$pool = '$AppPoolName'

# Keep the live binaries so a bad release can be rolled back. Runs before the pool stops.
`$backup = Join-Path 'C:\Users\Administrator\api-backups' (Get-Date -Format 'yyyyMMdd-HHmmss')
New-Item -ItemType Directory -Path `$backup -Force | Out-Null
Add-Type -AssemblyName System.IO.Compression.FileSystem
`$archive = [IO.Compression.ZipFile]::OpenRead(`$zip)
try { `$names = @(`$archive.Entries | ForEach-Object { `$_.FullName }) } finally { `$archive.Dispose() }
foreach (`$name in `$names) {
    `$live = Join-Path `$dest `$name
    if (Test-Path `$live) { Copy-Item -Path `$live -Destination `$backup -Force }
}
Write-Output "Backup=`$backup"

if ((Get-WebAppPoolState -Name `$pool).Value -ne 'Stopped') {
    Stop-WebAppPool -Name `$pool
}
`$procs = Get-CimInstance Win32_Process -Filter "Name = 'w3wp.exe'" | Where-Object { `$_.CommandLine -match [regex]::Escape(`$pool) }
foreach (`$p in `$procs) {
    Stop-Process -Id `$p.ProcessId -Force -ErrorAction SilentlyContinue
}
Start-Sleep -Seconds 2
Expand-Archive -Path `$zip -DestinationPath `$dest -Force
Remove-Item -Path `$zip -Force -ErrorAction SilentlyContinue
Start-WebAppPool -Name `$pool
Start-Sleep -Seconds 2
Write-Output "PoolState=`$((Get-WebAppPoolState -Name `$pool).Value)"
"@

$enc = [Convert]::ToBase64String([System.Text.Encoding]::Unicode.GetBytes($deployScript))
Write-Host "==> Swapping binaries & restarting IIS AppPool '$AppPoolName'..." -ForegroundColor Cyan
ssh -o ConnectTimeout=10 $RemoteHost "powershell -NoProfile -EncodedCommand $enc"
if ($LASTEXITCODE -ne 0) { throw 'Remote IIS deploy script failed.' }

Remove-Item $pubDir -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item $zipPath -Force -ErrorAction SilentlyContinue

if (-not $SkipVerify) {
    & (Join-Path $PSScriptRoot 'verify-prod.ps1')
}
