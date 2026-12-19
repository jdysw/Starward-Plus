#!/usr/bin/env pwsh
#Requires -Version 7.0
param(
    [string]$Version = "0.19.6.5",
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x64",
    [string]$DownloadUrl = ""
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$publishStage = Join-Path $repoRoot "publish\scoop\stage"
$outDir = Join-Path $repoRoot "publish\scoop"
$zipPath = Join-Path $outDir "StarwardPlus-$Version-$Runtime.zip"

if (Test-Path $publishStage) {
    Remove-Item $publishStage -Recurse -Force
}
New-Item -ItemType Directory -Path $publishStage -Force | Out-Null

Write-Host "Publishing Starward ($Configuration / $Runtime)..." -ForegroundColor Cyan
dotnet publish (Join-Path $repoRoot "src\Starward\Starward.csproj") `
    -c $Configuration `
    -r $Runtime `
    -p:Platform=x64 `
    -p:Version=$Version `
    --self-contained true `
    -o $publishStage

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE"
}

# Create portable marker & default portable config.ini
# Scoop automatically generates scoop-install.json / scoop-manifest.json in the app directory,
# so omitting .scoop here lets standalone portable ZIP installs use built-in updates while Scoop installs remain Scoop-managed.
New-Item -ItemType File -Path (Join-Path $publishStage ".portable") -Force | Out-Null
@"
UserDataFolder=Data
CacheFolder=Cache
"@ | Set-Content -Path (Join-Path $publishStage "config.ini") -Encoding UTF8

# Ensure persist target directories exist in package
New-Item -ItemType Directory -Path (Join-Path $publishStage "Data") -Force | Out-Null
New-Item -ItemType Directory -Path (Join-Path $publishStage "Cache") -Force | Out-Null

if (Test-Path $zipPath) {
    Remove-Item $zipPath -Force
}
Write-Host "Creating Scoop zip archive: $zipPath" -ForegroundColor Cyan
Compress-Archive -Path (Join-Path $publishStage "*") -DestinationPath $zipPath -CompressionLevel Optimal
Remove-Item $publishStage -Recurse -Force

$hash = (Get-FileHash -Path $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
Write-Host "Done!" -ForegroundColor Green
Write-Host "Archive : $zipPath"
Write-Host "SHA256  : $hash"

# Update local manifest template with version, URL, and SHA256
$manifestPath = Join-Path $PSScriptRoot "starward-plus.json"
if (Test-Path $manifestPath) {
    $manifest = Get-Content $manifestPath -Raw | ConvertFrom-Json
    $manifest.version = $Version
    $manifest.architecture.'64bit'.url = if ([string]::IsNullOrWhiteSpace($DownloadUrl)) { $zipPath } else { $DownloadUrl }
    $manifest.architecture.'64bit'.hash = $hash
    $manifest | ConvertTo-Json -Depth 6 | Set-Content -Path $manifestPath -Encoding UTF8
    Write-Host "Updated manifest: $manifestPath" -ForegroundColor Green
    Write-Host "Local install command: scoop install `"$manifestPath`"" -ForegroundColor Yellow
}
