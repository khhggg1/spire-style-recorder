<#
Build & publish SpireStyleRecorder to Steam Workshop using SteamCMD.
#>
param(
    [string]$SteamUser = "",
    [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$workshopDir = $PSScriptRoot
$repoDir = (Resolve-Path (Join-Path $workshopDir '..')).Path
$vdfPath = Join-Path $workshopDir 'workshop.vdf'
$previewPath = Join-Path $workshopDir 'preview.jpg'
$distDir = Join-Path $repoDir 'dist\SpireStyleRecorder'
$steamCmd = Join-Path $repoDir 'tools\steamcmd\steamcmd.exe'

if (-not $SkipBuild) {
    $buildScript = Join-Path $repoDir 'scripts\build_recorder.ps1'
    & $buildScript -PackageZip
    if ($LASTEXITCODE -ne 0) { throw "Build failed" }
}

foreach ($req in @($vdfPath, $previewPath, $steamCmd, (Join-Path $distDir 'SpireStyleRecorder.dll'), (Join-Path $distDir 'SpireStyleRecorder.json'))) {
    if (-not (Test-Path -LiteralPath $req)) {
        throw "Missing required Workshop file: $req"
    }
}

$prevSize = (Get-Item -LiteralPath $previewPath).Length
if ($prevSize -gt 1048576) {
    throw "Preview image exceeds Steam Workshop 1 MB limit: $prevSize bytes ($previewPath)"
}

if ([string]::IsNullOrWhiteSpace($SteamUser)) {
    $SteamUser = Read-Host "Enter your Steam login username (not display nickname)"
}
if ([string]::IsNullOrWhiteSpace($SteamUser)) {
    throw "Steam username is required."
}

Write-Host ""
Write-Host "Uploading SpireStyleRecorder to Steam Workshop (AppID 2868840)..." -ForegroundColor Cyan
Write-Host "VDF     : $vdfPath"
Write-Host "Content : $distDir"
Write-Host ("Preview : {0} ({1:N1} KB)" -f $previewPath, ($prevSize / 1024.0))
Write-Host ""
Write-Host "Note: First login will prompt for Steam password and Steam Guard code." -ForegroundColor Yellow

& $steamCmd "+login" $SteamUser.Trim() "+workshop_build_item" $vdfPath "+quit"
$exitCode = $LASTEXITCODE

Write-Host ""
if ($exitCode -eq 0) {
    Write-Host "SteamCMD finished (exit 0)." -ForegroundColor Green
    Write-Host "If this is your first upload:"
    Write-Host "  1. Check workshop.vdf - SteamCMD automatically wrote your new publishedfileid."
    Write-Host "  2. Open your Workshop item page on Steam and accept the Steam Workshop Legal Agreement."
    Write-Host "  3. Subscribe & test in-game, then change Visibility from Hidden to Public."
} else {
    Write-Warning "SteamCMD exited with code $exitCode. Check Steam login / Guard prompt output above."
    exit $exitCode
}
