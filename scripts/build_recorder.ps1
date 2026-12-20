<#
Build SpireStyleRecorder C# mod into dist\SpireStyleRecorder\ and optionally install into Slay the Spire 2.

Usage:
    powershell -ExecutionPolicy Bypass -File scripts\build_recorder.ps1
    powershell -ExecutionPolicy Bypass -File scripts\build_recorder.ps1 -Install
    powershell -ExecutionPolicy Bypass -File scripts\build_recorder.ps1 -Uninstall
#>
param(
    [switch]$Install,
    [switch]$Uninstall,
    [switch]$PackageZip,
    [string]$GameDir = "",
    [switch]$NoBuild,
    [string]$AdvisorRepoDir = ""
)

$ErrorActionPreference = 'Stop'
$repoDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
if (-not $AdvisorRepoDir) {
    $AdvisorRepoDir = (Resolve-Path (Join-Path $repoDir '..\spire-advisor')).Path
}
$proj = Join-Path $repoDir 'mod\SpireStyleRecorder.csproj'
$dist = Join-Path $repoDir 'dist\SpireStyleRecorder'
$manifest = Join-Path $repoDir 'mod\SpireStyleRecorder.json'
$notices = Join-Path $repoDir 'mod\THIRD_PARTY_NOTICES.txt'
$guide = Join-Path $repoDir 'mod\安装与使用说明.txt'
$guideEn = Join-Path $repoDir 'mod\README_INSTALL.txt'
$vocabDir = Join-Path $AdvisorRepoDir 'vocab'
$GameVersion = 'v0.115.0'
$ModVersion = '2.2.2'

function Find-SteamGame {
    $candidates = @()
    foreach ($key in @('HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam')) {
        $p = (Get-ItemProperty -Path $key -ErrorAction SilentlyContinue)
        if ($p) {
            $root = if ($p.SteamPath) { $p.SteamPath } else { $p.InstallPath }
            if ($root) {
                $candidates += (Join-Path $root 'steamapps\common\Slay the Spire 2')
                $vdf = Join-Path $root 'steamapps\libraryfolders.vdf'
                if (Test-Path -LiteralPath $vdf) {
                    foreach ($m in [regex]::Matches((Get-Content -LiteralPath $vdf -Raw), '"path"\s+"([^"]+)"')) {
                        $candidates += (Join-Path ($m.Groups[1].Value -replace '\\\\', '\') 'steamapps\common\Slay the Spire 2')
                    }
                }
            }
        }
    }
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath (Join-Path $c 'SlayTheSpire2.exe')) {
            return (Resolve-Path $c).Path
        }
    }
    throw "Steam install of Slay the Spire 2 not found; pass -GameDir '<folder with SlayTheSpire2.exe>'."
}

if (-not $GameDir -and (-not $NoBuild -or $Install -or $Uninstall)) {
    $GameDir = Find-SteamGame
}

if (-not $NoBuild -and -not $Uninstall) {
    $gameDataDir = Join-Path $GameDir 'data_sts2_windows_x86_64'
    if (-not (Test-Path -LiteralPath (Join-Path $gameDataDir 'sts2.dll'))) {
        throw "sts2.dll missing under $gameDataDir"
    }
    $advisorModDir = Join-Path $AdvisorRepoDir 'mod'
    $env:MSBuildEnableWorkloadResolver = 'false'
    $buildArgs = @(
        'build', $proj,
        '-c', 'Release',
        '-nodeReuse:false',
        '-p:UseSharedCompilation=false',
        '-p:MSBuildEnableWorkloadResolver=false',
        "-p:SpireAdvisorModDir=$advisorModDir",
        "-p:Sts2GameDataDir=$gameDataDir"
    )
    & dotnet @buildArgs | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed (exit $LASTEXITCODE)" }

    if (Test-Path -LiteralPath $dist) { Remove-Item -LiteralPath $dist -Recurse -Force }
    New-Item -ItemType Directory -Force -Path (Join-Path $dist 'vocab\v01131') | Out-Null

    Copy-Item -LiteralPath (Join-Path $repoDir 'mod\bin\Release\net9.0\SpireStyleRecorder.dll') -Destination $dist
    Copy-Item -LiteralPath $manifest -Destination $dist
    if (Test-Path -LiteralPath $notices) { Copy-Item -LiteralPath $notices -Destination $dist }

    foreach ($vf in @('vocab.json', 'catalog.json', 'removal-ratings.json', 'fair-localization-eng.json')) {
        Copy-Item -LiteralPath (Join-Path $vocabDir $vf) -Destination (Join-Path $dist "vocab\$vf")
    }
    foreach ($vf in @('vocab.json', 'catalog.json', 'removal-ratings.json')) {
        Copy-Item -LiteralPath (Join-Path $vocabDir "v01131\$vf") -Destination (Join-Path $dist "vocab\v01131\$vf")
    }

    Write-Host "Packaged SpireStyleRecorder -> $dist"
}

if ($PackageZip) {
    $stage = Join-Path $repoDir 'dist\_release_stage'
    $zipPath = Join-Path $repoDir "dist\SpireStyleRecorder-v$ModVersion-STS2-0.115.0.zip"
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
    if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }
    New-Item -ItemType Directory -Force -Path (Join-Path $stage 'SpireStyleRecorder') | Out-Null
    Copy-Item -Path (Join-Path $dist '*') -Destination (Join-Path $stage 'SpireStyleRecorder') -Recurse -Force
    if (Test-Path -LiteralPath $guide) {
        Copy-Item -LiteralPath $guide -Destination (Join-Path $stage '安装与使用说明.txt')
    }
    if (Test-Path -LiteralPath $guideEn) {
        Copy-Item -LiteralPath $guideEn -Destination (Join-Path $stage 'README_INSTALL.txt')
    }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    [System.IO.Compression.ZipFile]::CreateFromDirectory($stage, $zipPath, [System.IO.Compression.CompressionLevel]::Optimal, $false)
    Remove-Item -LiteralPath $stage -Recurse -Force
    $zItem = Get-Item -LiteralPath $zipPath
    Write-Host ("Created release archive -> {0} ({1:N2} MB)" -f $zItem.FullName, ($zItem.Length / 1MB))
}

if (-not $Install -and -not $Uninstall) {
    return
}

if (-not (Test-Path -LiteralPath (Join-Path $GameDir 'SlayTheSpire2.exe'))) {
    throw "Not a Slay the Spire 2 directory (SlayTheSpire2.exe missing): $GameDir"
}

$modDir = Join-Path $GameDir 'mods\SpireStyleRecorder'

if ($Uninstall) {
    if (Test-Path -LiteralPath $modDir) {
        Remove-Item -LiteralPath $modDir -Recurse -Force
        Write-Host "Removed $modDir"
    } else {
        Write-Host "Not installed: $modDir"
    }
    return
}

if (Get-Process -Name 'SlayTheSpire2' -ErrorAction SilentlyContinue) {
    throw "SlayTheSpire2.exe is currently running. Please close the game before installing."
}

$ri = Get-Content -LiteralPath (Join-Path $GameDir 'release_info.json') -Raw | ConvertFrom-Json
if ($ri.version -ne $GameVersion) {
    Write-Warning "Game version is $($ri.version), expected $GameVersion."
}

foreach ($req in @(
    $dist,
    (Join-Path $dist 'SpireStyleRecorder.dll'),
    (Join-Path $dist 'SpireStyleRecorder.json')
)) {
    if (-not (Test-Path -LiteralPath $req)) {
        throw "Build output missing: $req"
    }
}

$keep = $null
$cfgPath = Join-Path $modDir 'SpireStyleRecorder.config.json'
if (Test-Path -LiteralPath $cfgPath) {
    $keep = Get-Content -LiteralPath $cfgPath -Raw -Encoding UTF8
}

if (Test-Path -LiteralPath $modDir) { Remove-Item -LiteralPath $modDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $modDir | Out-Null
Copy-Item -Path (Join-Path $dist '*') -Destination $modDir -Recurse -Force
if ($keep) {
    [IO.File]::WriteAllText($cfgPath, $keep, (New-Object System.Text.UTF8Encoding($false)))
}

Write-Host "Installed SpireStyleRecorder ($($ri.version)) into $modDir"
