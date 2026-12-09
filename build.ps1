<#
.SYNOPSIS
Delegates build execution to the authoritative build_publish.ps1 pipeline.
Ensures single-source-of-truth build behavior across all workflows.
#>
[CmdletBinding()]
param(
    [switch]$LaunchTest = $false
)

$script = Join-Path $PSScriptRoot "build_publish.ps1"
if (-not (Test-Path $script)) {
    Write-Error "Authoritative build script build_publish.ps1 not found!"
    exit 1
}

& $script -LaunchTest:$LaunchTest
exit $LASTEXITCODE
