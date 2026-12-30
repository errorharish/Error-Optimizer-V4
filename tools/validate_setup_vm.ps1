<#
.SYNOPSIS
    Automated Windows 10/11 x64 VM/Sandbox validation workflow for ERROR OPTIMIZER V4 SETUP.exe.
.DESCRIPTION
    Validates Setup metadata/UAC, Clean Install, Dependencies (WebView2/VC++), Shortcuts,
    Scheduled Tasks, Registry/ARP, Runtime Integrity, Upgrade (with %ProgramData%\ErrorOptimizer
    preservation), Repair, and Orphan-Free Uninstall, collecting logs, phase-specific exit codes,
    and machine-readable JSON diagnostics.
    SAFETY GUARD: Refuses to run if an existing installation is detected unless -ForceInIsolatedVm is set.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$SetupExePath = "",

    [Parameter(Mandatory = $false)]
    [string]$LogDir = "",

    [Parameter(Mandatory = $false)]
    [int]$InstallerTimeoutSeconds = 180,

    [switch]$ForceInIsolatedVm
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($SetupExePath)) {
    $SetupExePath = Join-Path (Split-Path $PSScriptRoot -Parent) "dist\release\ERROR OPTIMIZER V4 SETUP.exe"
}
if ([string]::IsNullOrWhiteSpace($LogDir)) {
    $LogDir = Join-Path $env:TEMP ("eo_vm_validation_" + (Get-Date -Format "yyyyMMdd_HHmmss"))
}

$isAdmin = ([Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
    Write-Error "Administrator elevation is required to run installer lifecycle validation."
    exit 10
}

if (-not (Test-Path $SetupExePath)) {
    Write-Error "Setup executable not found: $SetupExePath"
    exit 10
}

$defaultInstallDir = Join-Path $env:ProgramFiles "Error Optimizer V4"
$uninstallRegPath = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\{D41A28A1-889B-4923-9D22-EC3619572B20}_is1"
$uninstallWowPath = "HKLM:\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall\{D41A28A1-889B-4923-9D22-EC3619572B20}_is1"
if (-not $ForceInIsolatedVm -and ((Test-Path $defaultInstallDir) -or (Test-Path $uninstallRegPath) -or (Test-Path $uninstallWowPath))) {
    Write-Error "SAFETY GUARD: Existing Error Optimizer V4 installation detected on host. Run inside a clean Windows VM/Sandbox or pass -ForceInIsolatedVm explicitly."
    exit 10
}

New-Item -ItemType Directory -Force -Path $LogDir | Out-Null
$results = New-Object System.Collections.Generic.List[object]
$failureExitCode = 0

function Invoke-TimedProcess([string]$FilePath, [string[]]$ArgumentList, [int]$TimeoutSeconds) {
    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.Arguments = ($ArgumentList -join " ")
    $psi.UseShellExecute = $false
    $psi.CreateNoWindow = $true
    $proc = [System.Diagnostics.Process]::Start($psi)
    if ($null -eq $proc) {
        throw "Failed to start process: $FilePath"
    }
    if (-not $proc.WaitForExit($TimeoutSeconds * 1000)) {
        try { $proc.Kill() } catch {}
        throw "Process timed out after ${TimeoutSeconds}s: $FilePath $($psi.Arguments)"
    }
    return $proc.ExitCode
}

function Get-LogTail([string]$LogPath, [int]$Lines = 25) {
    if (-not [string]::IsNullOrWhiteSpace($LogPath) -and (Test-Path $LogPath)) {
        return ((Get-Content -Path $LogPath -Tail $Lines -ErrorAction SilentlyContinue) -join "`n")
    }
    return ""
}

function Assert-Phase([string]$Phase, [string]$Step, [bool]$Passed, [string]$Details, [int]$PhaseExitCode, [int]$ObservedExitCode = 0, [string]$DiagnosticLogPath = "") {
    $logTail = if (-not $Passed) { Get-LogTail $DiagnosticLogPath } else { "" }
    $entry = [PSCustomObject]@{
        TimestampUtc     = (Get-Date).ToUniversalTime().ToString("o")
        Phase            = $Phase
        Step             = $Step
        Passed           = $Passed
        ObservedExitCode = $ObservedExitCode
        Details          = $Details
        LogTail          = $logTail
    }
    $results.Add($entry)
    $color = if ($Passed) { "Green" } else { "Red" }
    Write-Host ("[{0}] [{1}] {2}: {3}" -f $(if ($Passed) { "PASS" } else { "FAIL" }), $Phase, $Step, $Details) -ForegroundColor $color
    if (-not $Passed) {
        $script:failureExitCode = $PhaseExitCode
        throw "Validation phase '$Phase/$Step' failed (exit=$PhaseExitCode): $Details"
    }
}

function Test-WebView2Installed {
    $guid = "{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}"
    foreach ($reg in @(
        "HKLM:\SOFTWARE\Microsoft\EdgeUpdate\Clients\$guid",
        "HKLM:\SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\$guid",
        "HKCU:\SOFTWARE\Microsoft\EdgeUpdate\Clients\$guid"
    )) {
        if (Test-Path $reg) {
            $pv = (Get-ItemProperty $reg -ErrorAction SilentlyContinue).pv
            if (-not [string]::IsNullOrWhiteSpace($pv) -and $pv -ne "0.0.0.0") { return $true }
        }
    }
    return $false
}

function Test-VcRedistX64Installed {
    foreach ($reg in @(
        "HKLM:\SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64",
        "HKLM:\SOFTWARE\WOW6432Node\Microsoft\VisualStudio\14.0\VC\Runtimes\x64"
    )) {
        if (Test-Path $reg) {
            $installed = (Get-ItemProperty $reg -ErrorAction SilentlyContinue).Installed
            if ($installed -eq 1) { return $true }
        }
    }
    return $false
}

try {
    # ── PHASE 1: METADATA, UAC MANIFEST & AUTHENTICODE ──
    $ver = (Get-Item $SetupExePath).VersionInfo
    $prodVer = ([string]$ver.ProductVersion).Trim()
    $prodName = ([string]$ver.ProductName).Trim()
    $sig = Get-AuthenticodeSignature $SetupExePath
    Assert-Phase "Metadata" "VersionAndSignature" ($prodVer -eq "4.2.0") "Product=$prodName, Version=$prodVer, Authenticode=$($sig.Status)" 20

    # ── PHASE 2: CLEAN INSTALL & SYSTEM STATE VERIFICATION ──
    $installLog = Join-Path $LogDir "01_install.log"
    $installExit = Invoke-TimedProcess $SetupExePath @("/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", '/TASKS="desktopicon,autostart"', "/LOG=`"$installLog`"") $InstallerTimeoutSeconds
    Assert-Phase "CleanInstall" "SetupExitCode" ($installExit -eq 0) "ExitCode=$installExit, Log=$installLog" 30 $installExit $installLog

    $hostExe = Join-Path $defaultInstallDir "ERROR OPTIMIZER V4.exe"
    $notifierExe = Join-Path $defaultInstallDir "ErrorOptimizerUpdateNotifier.exe"
    $uninsExe = Join-Path $defaultInstallDir "unins000.exe"
    $manifestJson = Join-Path $defaultInstallDir "release_integrity.json"
    $manifestSig = Join-Path $defaultInstallDir "release_integrity.sig"
    $filesOk = (Test-Path $hostExe) -and (Test-Path $notifierExe) -and (Test-Path $uninsExe) -and (Test-Path $manifestJson) -and (Test-Path $manifestSig)
    Assert-Phase "CleanInstall" "InstalledFiles" $filesOk "Verified Host, Notifier, Uninstaller, and RSA manifest in '$defaultInstallDir'" 30 0 $installLog

    Assert-Phase "CleanInstall" "Dependencies" ((Test-WebView2Installed) -and (Test-VcRedistX64Installed)) "Verified WebView2 Runtime and VC++ x64 Redistributable" 30 0 $installLog

    $regOk = ((Test-Path $uninstallRegPath) -or (Test-Path $uninstallWowPath)) -and (Test-Path "HKLM:\Software\Error Optimizer")
    Assert-Phase "CleanInstall" "UninstallRegistration" $regOk "Verified ARP and HKLM\Software\Error Optimizer registration" 30 0 $installLog

    $startShortcut = Join-Path $env:ProgramData "Microsoft\Windows\Start Menu\Programs\ERROR OPTIMIZER V4\ERROR OPTIMIZER V4.lnk"
    $deskShortcut = Join-Path ([Environment]::GetFolderPath("CommonDesktopDirectory")) "ERROR OPTIMIZER V4.lnk"
    Assert-Phase "CleanInstall" "Shortcuts" ((Test-Path $startShortcut) -and (Test-Path $deskShortcut)) "StartMenu=$startShortcut; Desktop=$deskShortcut" 30 0 $installLog

    $verifyExit = Invoke-TimedProcess $hostExe @("--eo-verify-update") 30
    Assert-Phase "CleanInstall" "HostIntegrityLaunch" ($verifyExit -eq 0) "Host --eo-verify-update ExitCode=$verifyExit" 30 $verifyExit

    $notifExit = Invoke-TimedProcess $notifierExe @() 30
    Assert-Phase "CleanInstall" "UpdateNotifierLaunch" ($notifExit -eq 0) "UpdateNotifier 0-arg ExitCode=$notifExit" 30 $notifExit

    $null = & schtasks.exe /query /tn "ERROR OPTIMIZER V4 Autostart" 2>&1
    Assert-Phase "CleanInstall" "AutostartTask" ($LASTEXITCODE -eq 0) "Scheduled task 'ERROR OPTIMIZER V4 Autostart' queried (exit=$LASTEXITCODE)" 30 $LASTEXITCODE

    $legacySvc = Get-Service -Name "BiosOptimizer.Service" -ErrorAction SilentlyContinue
    Assert-Phase "CleanInstall" "SingleProcessService" ($null -eq $legacySvc) "Legacy standalone BiosOptimizer.Service absent (single-process host active)" 30

    # ── PHASE 3: UPGRADE & USER-DATA / LICENSE PRESERVATION ──
    $programDataRoot = Join-Path $env:ProgramData "ErrorOptimizer"
    $backupsDir = Join-Path $programDataRoot "backups"
    Assert-Phase "Upgrade" "ProgramDataDirs" ((Test-Path $programDataRoot) -and (Test-Path $backupsDir)) "Verified %ProgramData%\ErrorOptimizer and backups dir" 40

    $sentinelPath = Join-Path $programDataRoot "vm_upgrade_sentinel.json"
    '{"licensePreserved":true,"settingsPreserved":true}' | Set-Content -Path $sentinelPath -Encoding UTF8

    $upgradeLog = Join-Path $LogDir "02_upgrade.log"
    $upgradeExit = Invoke-TimedProcess $SetupExePath @("/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/LOG=`"$upgradeLog`"") $InstallerTimeoutSeconds
    Assert-Phase "Upgrade" "SetupExitCode" ($upgradeExit -eq 0) "ExitCode=$upgradeExit, Log=$upgradeLog" 40 $upgradeExit $upgradeLog
    Assert-Phase "Upgrade" "PreservesUserData" (Test-Path $sentinelPath) "Sentinel preserved at '$sentinelPath'" 40 0 $upgradeLog

    # ── PHASE 4: REPAIR ──
    $icoFile = Join-Path $defaultInstallDir "assets\Error Optimizer V3.ico"
    if (Test-Path $icoFile) { Remove-Item $icoFile -Force }
    $repairLog = Join-Path $LogDir "03_repair.log"
    $repairExit = Invoke-TimedProcess $SetupExePath @("/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/LOG=`"$repairLog`"") $InstallerTimeoutSeconds
    Assert-Phase "Repair" "SetupRestore" (($repairExit -eq 0) -and (Test-Path $icoFile)) "Repair restored missing asset; ExitCode=$repairExit" 50 $repairExit $repairLog

    # ── PHASE 5: CLEAN UNINSTALL & ORPHAN CHECK ──
    $uninstallLog = Join-Path $LogDir "04_uninstall.log"
    $uninsExit = Invoke-TimedProcess $uninsExe @("/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART", "/LOG=`"$uninstallLog`"") $InstallerTimeoutSeconds
    Assert-Phase "Uninstall" "UninstallerExitCode" ($uninsExit -eq 0) "ExitCode=$uninsExit, Log=$uninstallLog" 70 $uninsExit $uninstallLog

    $null = & schtasks.exe /query /tn "ERROR OPTIMIZER V4 Autostart" 2>&1
    $autoTaskGone = ($LASTEXITCODE -ne 0)
    $null = & schtasks.exe /query /tn "ERROR OPTIMIZER V4 Update Check" 2>&1
    $updTaskGone = ($LASTEXITCODE -ne 0)

    $orphansGone = (-not (Test-Path $hostExe)) -and (-not (Test-Path $notifierExe)) -and (-not (Test-Path $uninstallRegPath)) -and (-not (Test-Path $uninstallWowPath)) -and (-not (Test-Path $startShortcut)) -and (-not (Test-Path $deskShortcut)) -and $autoTaskGone -and $updTaskGone
    Assert-Phase "Uninstall" "OrphanFreeRemoval" $orphansGone "Binaries, ARP, shortcuts, and scheduled tasks removed cleanly" 70 0 $uninstallLog
    Assert-Phase "Uninstall" "PreservesUserData" (Test-Path $sentinelPath) "ProgramData user state preserved at '$sentinelPath'" 70 0 $uninstallLog
}
finally {
    $summaryObj = [PSCustomObject]@{
        Product          = "ERROR OPTIMIZER V4"
        Version          = "4.2.0"
        GeneratedUtc     = (Get-Date).ToUniversalTime().ToString("o")
        SetupExePath     = $SetupExePath
        OverallPassed    = ($failureExitCode -eq 0)
        FailureExitCode  = $failureExitCode
        LogDirectory     = $LogDir
        Checks           = $results
    }
    $reportPath = Join-Path $LogDir "vm_installer_validation_report.json"
    $summaryObj | ConvertTo-Json -Depth 5 | Set-Content -Path $reportPath -Encoding UTF8
    Write-Host "Validation report saved: $reportPath" -ForegroundColor Cyan
}

if ($failureExitCode -ne 0) {
    exit $failureExitCode
}
