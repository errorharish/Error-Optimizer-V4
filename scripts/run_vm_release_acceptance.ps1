<#
.SYNOPSIS
    ERROR OPTIMIZER V4 — Reproducible Clean-VM Acceptance & Optional Authenticode Signing Script.
.DESCRIPTION
    Run ONLY on an isolated disposable Windows test VM (never on a production/client PC).
    Verifies: Setup.exe install, installed EXE launch, HKCU Run startup registration,
    Brave/Firefox policy baseline + readback checks, license-revocation-recovery.json inspection,
    uninstall cleanup, and optional Authenticode signing when signtool.exe + cert thumbprint are supplied.
#>
[CmdletBinding()]
param(
    [string]$SetupPath = "dist\release\ERROR OPTIMIZER V4 SETUP.exe",
    [string]$StandalonePath = "dist\standalone\ERROR OPTIMIZER V4 Standalone.exe",
    [string]$CertThumbprint = "",
    [string]$TimestampUrl = "http://timestamp.digicert.com",
    [switch]$InstallAndUninstall,
    [switch]$ConfirmDisposableVm,
    [switch]$SignArtifacts
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
if (-not [System.IO.Path]::IsPathRooted($SetupPath)) { $SetupPath = Join-Path $repoRoot $SetupPath }
if (-not [System.IO.Path]::IsPathRooted($StandalonePath)) { $StandalonePath = Join-Path $repoRoot $StandalonePath }

function Write-Section([string]$Title) {
    Write-Host "`n=== $Title ===" -ForegroundColor Cyan
}

Write-Section "1. Baseline & Artifact Integrity"
foreach ($p in @($SetupPath, $StandalonePath)) {
    if (Test-Path $p) {
        $fi = Get-Item $p
        $hash = (Get-FileHash $p -Algorithm SHA256).Hash
        Write-Host "OK: $($fi.FullName) | $($fi.Length) bytes | SHA256=$hash"
    } else {
        Write-Host "MISSING: $p" -ForegroundColor Yellow
    }
}

Write-Section "2. Optional Authenticode Signing"
if ($SignArtifacts) {
    $signtool = (Get-Command signtool.exe -ErrorAction SilentlyContinue).Source
    if (-not $signtool) {
        $signtool = Get-ChildItem "C:\Program Files (x86)\Windows Kits" -Filter "signtool.exe" -Recurse -ErrorAction SilentlyContinue |
            Select-Object -First 1 -ExpandProperty FullName
    }
    if (-not $signtool) { throw "signtool.exe not found. Install Windows SDK Signing Tools." }
    if ([string]::IsNullOrWhiteSpace($CertThumbprint)) { throw "Provide -CertThumbprint for authorized OV/EV code-signing certificate." }

    foreach ($bin in @($StandalonePath, $SetupPath)) {
        if (-not (Test-Path $bin)) { throw "Cannot sign missing artifact: $bin" }
        & $signtool sign /sha1 $CertThumbprint /fd SHA256 /tr $TimestampUrl /td SHA256 $bin
        if ($LASTEXITCODE -ne 0) { throw "signtool sign failed for $bin (exit $LASTEXITCODE)" }
        & $signtool verify /pa /all $bin
        if ($LASTEXITCODE -ne 0) { throw "signtool verify failed for $bin (exit $LASTEXITCODE)" }
        $hash = (Get-FileHash $bin -Algorithm SHA256).Hash
        Write-Host "SIGNED & VERIFIED: $bin | SHA256=$hash" -ForegroundColor Green
    }
} else {
    Write-Host "Skipped (pass -SignArtifacts -CertThumbprint <thumbprint> on signing host)."
}

Write-Section "3. Browser & Windows Policy Baseline (Read-Only)"
$braveExe = @("$env:ProgramFiles\BraveSoftware\Brave-Browser\Application\brave.exe", "${env:ProgramFiles(x86)}\BraveSoftware\Brave-Browser\Application\brave.exe", "$env:LocalAppData\BraveSoftware\Brave-Browser\Application\brave.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
$ffExe = @("$env:ProgramFiles\Mozilla Firefox\firefox.exe", "${env:ProgramFiles(x86)}\Mozilla Firefox\firefox.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
Write-Host "Brave:   $(if ($braveExe) { $braveExe } else { 'NOT_INSTALLED (expect NOT_APPLICABLE)' })"
Write-Host "Firefox: $(if ($ffExe) { $ffExe } else { 'NOT_INSTALLED (expect NOT_APPLICABLE)' })"

foreach ($t in @(
    @{ Path = "HKLM:\SOFTWARE\Policies\BraveSoftware\Brave"; Name = "BackgroundModeEnabled" },
    @{ Path = "HKLM:\SOFTWARE\Policies\Mozilla\Firefox"; Name = "BackgroundAppUpdate" },
    @{ Path = "HKLM:\SOFTWARE\Policies\Microsoft\Windows\System"; Name = "EnableActivityFeed" }
)) {
    if (Test-Path $t.Path) {
        $prop = Get-ItemProperty -Path $t.Path -Name $t.Name -ErrorAction SilentlyContinue
        if ($null -ne $prop) {
            $kind = (Get-Item -Path $t.Path).GetValueKind($t.Name)
            Write-Host "REG: $($t.Path)\$($t.Name) = $($prop.($t.Name)) ($kind)"
        } else {
            Write-Host "REG: $($t.Path)\$($t.Name) = VALUE_ABSENT"
        }
    } else {
        Write-Host "REG: $($t.Path) = KEY_ABSENT"
    }
}

Write-Section "4. Startup Registry & License Revocation State"
$run = Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "ERROR OPTIMIZER V4" -ErrorAction SilentlyContinue
$approved = Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run" -Name "ERROR OPTIMIZER V4" -ErrorAction SilentlyContinue
Write-Host "HKCU_RUN=$(if ($run) { $run.'ERROR OPTIMIZER V4' } else { 'ABSENT' })"
Write-Host "STARTUP_APPROVED=$(if ($approved) { [BitConverter]::ToString($approved.'ERROR OPTIMIZER V4') } else { 'ABSENT' })"

$recPath = Join-Path $env:ProgramData "ErrorOptimizer\license-revocation-recovery.json"
if (Test-Path $recPath) {
    Write-Host "REVOCATION_RECOVERY_JSON:"
    Get-Content $recPath -Raw
} else {
    Write-Host "REVOCATION_RECOVERY_JSON=NOT_PRESENT (normal when no revocation occurred)"
}

Write-Section "5. Clean-VM Setup.exe Install / Launch / Uninstall"
if ($InstallAndUninstall) {
    if (-not $ConfirmDisposableVm) {
        throw "SAFETY GUARD: -InstallAndUninstall requires -ConfirmDisposableVm to prevent modifying a developer/production host."
    }
    if (-not (Test-Path $SetupPath)) { throw "Setup.exe not found at $SetupPath" }
    Write-Host "Installing $SetupPath silently..."
    $inst = Start-Process -FilePath $SetupPath -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART" -PassThru -Wait
    if ($inst.ExitCode -ne 0) { throw "Setup.exe failed with exit code $($inst.ExitCode)" }

    $installDir = Join-Path $env:ProgramFiles "Error Optimizer V4"
    $installedExe = Join-Path $installDir "ERROR OPTIMIZER V4.exe"
    if (-not (Test-Path $installedExe)) { throw "Installed EXE missing at $installedExe" }
    Write-Host "OK: Installed at $installedExe"

    $appProc = Start-Process -FilePath $installedExe -PassThru
    Start-Sleep -Seconds 8
    $alive = -not $appProc.HasExited
    Write-Host "LAUNCH_ALIVE=$alive"
    if ($alive) { Stop-Process -Id $appProc.Id -Force -ErrorAction SilentlyContinue }
    if (-not $alive) { throw "Installed application exited prematurely (ExitCode=$($appProc.ExitCode))." }

    $uninst = Join-Path $installDir "unins000.exe"
    if (Test-Path $uninst) {
        $u = Start-Process -FilePath $uninst -ArgumentList "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART" -PassThru -Wait
        Write-Host "UNINSTALL_EXIT=$($u.ExitCode)"
        if ($u.ExitCode -ne 0) { throw "Uninstaller failed with exit code $($u.ExitCode)." }
    } else {
        throw "UNINSTALLER_MISSING: $uninst"
    }

    $runAfter = Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -Name "ERROR OPTIMIZER V4" -ErrorAction SilentlyContinue
    Write-Host "POST_UNINSTALL_HKCU_RUN=$(if ($runAfter) { 'STILL_PRESENT' } else { 'CLEAN' })"
    Write-Host "POST_UNINSTALL_DIR=$(if (Test-Path $installDir) { 'EXISTS' } else { 'REMOVED' })"
} else {
    Write-Host "Skipped (pass -InstallAndUninstall ONLY inside an isolated disposable Windows VM)."
}

Write-Section "Done"
Write-Host "Manual VM steps remaining: (a) sign-out/sign-in startup launch check, (b) Brave/Firefox policy recognition via brave://policy & about:policies, (c) disposable PWF Auth key expiry/revocation test."
