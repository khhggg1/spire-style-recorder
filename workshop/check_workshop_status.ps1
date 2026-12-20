param(
    [string]$WorkspaceDir = (Join-Path $PSScriptRoot 'uploader_workspace')
)

$ErrorActionPreference = 'Stop'
$uploaderDir = Join-Path (Split-Path $PSScriptRoot -Parent) 'tools\ModUploader'
$uploaderExe = Join-Path $uploaderDir 'ModUploader.exe'

if (-not (Test-Path -LiteralPath $uploaderExe)) {
    throw "ModUploader.exe not found at $uploaderExe"
}
if (-not (Test-Path -LiteralPath $WorkspaceDir)) {
    throw "Workspace directory not found at $WorkspaceDir"
}

Push-Location $uploaderDir
try {
    & $uploaderExe status -w $WorkspaceDir
} finally {
    Pop-Location
}
