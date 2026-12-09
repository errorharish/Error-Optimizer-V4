[CmdletBinding()]
param(
    [switch]$SkipLaunch
)

$ErrorActionPreference = "Stop"
Write-Host "[UNIFIED RELEASE] Delegating to canonical Setup-only pipeline (build_official_release.ps1)..." -ForegroundColor Cyan
& (Join-Path $PSScriptRoot "build_official_release.ps1")
exit $LASTEXITCODE
