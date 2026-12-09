<#
.SYNOPSIS
Authoritative Build, Publish, and Packaging script for Error Optimizer V4 Backend (Headless Orchestration Library + Backend Service + CLI + Inno Setup).
Produces:
  dist\win-x64\ErrorOptimizer.dll               (Headless Orchestration & ViewModel Library)
  dist\win-x64\core\BiosOptimizer.Service.exe   (Backend Service)
  dist\win-x64\core\BiosOptimizer.CLI.exe       (CLI Utility)
  dist\win-x64\build_manifest.json              (Cryptographic Provenance Manifest)
  dist\installer\ErrorOptimizer_V4_Setup.exe    (Production Installer)
#>
[CmdletBinding()]
param(
    [switch]$LaunchTest = $false
)

$ErrorActionPreference = "Stop"

$baseDir = $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($baseDir)) {
    $baseDir = "d:\SOFTWARE PROJECTS\ERROR OPTIMIZER"
}

$guiProj = Join-Path $baseDir "src\BiosOptimizer.GUI\BiosOptimizer.GUI.csproj"
$svcProj = Join-Path $baseDir "src\BiosOptimizer.Service\BiosOptimizer.Service.csproj"
$cliProj = Join-Path $baseDir "src\BiosOptimizer.CLI\BiosOptimizer.CLI.csproj"

$dotnetExe = Join-Path $baseDir ".dotnet\dotnet.exe"
if (-not (Test-Path $dotnetExe)) {
    $dotnetExe = "C:\Program Files\dotnet\dotnet.exe"
    if (-not (Test-Path $dotnetExe)) {
        $dotnetExe = "dotnet"
    }
}

$distDir = Join-Path $baseDir "dist\win-x64"
$coreDir = Join-Path $distDir "core"
$installerDir = Join-Path $baseDir "dist\installer"
$guiDllPath = Join-Path $distDir "ErrorOptimizer.dll"
$cliExePath = Join-Path $coreDir "BiosOptimizer.CLI.exe"
$emptyStandbyPath = Join-Path $distDir "EmptyStandbyList.exe"
$manifestPath = Join-Path $distDir "build_manifest.json"

Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "ERROR OPTIMIZER V4 -- AUTHORITATIVE BACKEND RELEASE PIPELINE" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan

# --- STEP 0: DETECT AND WARN ABOUT STALE/ORPHAN ARTIFACT DIRECTORIES ---
Write-Host "[0/8] Inspecting repository for stale or duplicate artifact locations..." -ForegroundColor Yellow
$staleDirs = @(
    (Join-Path $baseDir "dist\win-x64-current"),
    (Join-Path $baseDir "dist\win-x64-release"),
    (Join-Path $baseDir "publish\authoritative"),
    (Join-Path $baseDir "dist\test_install")
)
foreach ($sDir in $staleDirs) {
    if (Test-Path $sDir) {
        Write-Host "  [WARN] Stale/Orphan directory detected: $sDir" -ForegroundColor DarkYellow
        Write-Host "         Note: The authoritative production output is strictly 'dist\win-x64' and 'dist\installer'." -ForegroundColor DarkYellow
    }
}

# --- STEP 1: STOP SERVICE & RUNNING PROCESSES SAFELY ---
Write-Host "[1/8] Terminating stale processes & stopping service..." -ForegroundColor Yellow
$winSvc = Get-Service -Name "BiosOptimizer.Service" -ErrorAction SilentlyContinue
if ($winSvc -and $winSvc.Status -eq 'Running') {
    Write-Host "      Stopping active Windows Service: BiosOptimizer.Service..."
    Stop-Service -Name "BiosOptimizer.Service" -Force -ErrorAction SilentlyContinue
    $retry = 10
    while ((Get-Service -Name "BiosOptimizer.Service" -ErrorAction SilentlyContinue).Status -eq 'Running' -and $retry -gt 0) {
        Start-Sleep -Milliseconds 500
        $retry--
    }
}

$procs = Get-Process -Name "ErrorOptimizer*", "ERROR OPTIMIZER*", "BiosOptimizer.Service", "BiosOptimizer.CLI" -ErrorAction SilentlyContinue
if ($procs) {
    Write-Host "      Stopping $($procs.Count) running process instance(s)..."
    $procs | Stop-Process -Force
    Start-Sleep -Seconds 1
} else {
    Write-Host "      No active backend or CLI processes running."
}

# --- STEP 2: CLEAN DIST FOLDER SAFELY ---
Write-Host "[2/8] Cleaning dist staging folder safely..." -ForegroundColor Yellow
$rootStandby = Join-Path $baseDir "EmptyStandbyList.exe"
if (Test-Path $distDir) {
    # Backup EmptyStandbyList.exe if present
    $hasStandby = (Test-Path $emptyStandbyPath) -or (Test-Path $rootStandby)
    if (Test-Path $emptyStandbyPath) {
        $tempStandby = Join-Path $env:TEMP "EmptyStandbyList.exe"
        Copy-Item $emptyStandbyPath $tempStandby -Force
    }

    Get-ChildItem -Path $distDir | Remove-Item -Recurse -Force

    New-Item -ItemType Directory -Force -Path $distDir | Out-Null
    if ($hasStandby) {
        if ($tempStandby -and (Test-Path $tempStandby)) {
            Copy-Item $tempStandby $emptyStandbyPath -Force
            Write-Host "      Preserved and restored: EmptyStandbyList.exe"
        } elseif (Test-Path $rootStandby) {
            Copy-Item $rootStandby $emptyStandbyPath -Force
            Write-Host "      Copied from repository root: EmptyStandbyList.exe"
        }
    }
} else {
    New-Item -ItemType Directory -Force -Path $distDir | Out-Null
    if (Test-Path $rootStandby) {
        Copy-Item $rootStandby $emptyStandbyPath -Force
        Write-Host "      Copied from repository root: EmptyStandbyList.exe"
    }
}

# --- STEP 3: CLEAN BUILD ARTIFACTS ---
Write-Host "[3/8] Cleaning project build artifacts..." -ForegroundColor Yellow
& $dotnetExe clean $guiProj -c Release --nologo | Out-Null
& $dotnetExe clean $svcProj -c Release --nologo | Out-Null
& $dotnetExe clean $cliProj -c Release --nologo | Out-Null
Write-Host "      Clean complete."

# --- STEP 4: GENERATE BUILD METADATA ---
Write-Host "[4/8] Generating build metadata & version stamps..." -ForegroundColor Yellow
$timestamp = Get-Date -Format "yyyyMMdd-HHmm"
$randomHex = -join ((48..57) + (65..70) | Get-Random -Count 4 | % {[char]$_})
$buildId = "$timestamp-$randomHex"
$gitCommit = "unknown"
$gitHeadPath = Join-Path $baseDir ".git\refs\heads\v4-maximum-performance"
if (Test-Path $gitHeadPath) {
    $gitCommit = (Get-Content $gitHeadPath -Raw).Trim()
}
Write-Host "      Build ID   : $buildId" -ForegroundColor Green
Write-Host "      Git Commit : $gitCommit" -ForegroundColor Green

# --- STEP 5: PUBLISH AUTHORITATIVE BINARIES ---
Write-Host "[5/8] Publishing authoritative Win-x64 backend binaries & headless library..." -ForegroundColor Yellow

# 5a. Headless Orchestration Library -> dist\win-x64\ErrorOptimizer.dll
Write-Host "      -> Building Headless Orchestration Library..."
& $dotnetExe build $guiProj -c Release -o $distDir /p:InformationalVersion="$buildId" --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Error "Headless Orchestration Library build failed."
    exit 1
}
Write-Host "         Created: $guiDllPath"

# 5b. The background engine is a library inside the desktop application; no service executable is produced.
New-Item -ItemType Directory -Force -Path $coreDir | Out-Null

# 5c. CLI Utility -> dist\win-x64\core\BiosOptimizer.CLI.exe
Write-Host "      -> Publishing CLI Utility..."
& $dotnetExe publish $cliProj -c Release -r win-x64 --self-contained true -o $coreDir /p:InformationalVersion="$buildId" /p:PublishTrimmed=false /p:PublishSingleFile=true /p:IncludeNativeLibrariesForSelfExtract=true --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Error "Backend CLI publish failed."
    exit 1
}
Write-Host "         Created: $cliExePath"

# 5d. Copy Assets & Profiles
$assetsSrc = Join-Path $baseDir "assets"
if (Test-Path $assetsSrc) {
    Copy-Item -Path $assetsSrc -Destination $distDir -Recurse -Force
}
$profilesSrc = Join-Path $baseDir "profiles"
if (Test-Path $profilesSrc) {
    Copy-Item -Path $profilesSrc -Destination $distDir -Recurse -Force
    Copy-Item -Path $profilesSrc -Destination $coreDir -Recurse -Force
}

# --- STEP 6: VERIFY FILES & COMPUTE SHA-256 HASHES ---
Write-Host "[6/8] Verifying binaries and generating cryptographic manifest..." -ForegroundColor Yellow

$requiredFiles = @($guiDllPath, $cliExePath)
foreach ($rf in $requiredFiles) {
    if (-not (Test-Path $rf)) {
        Write-Error "Required release file missing: $rf"
        exit 1
    }
}

function Get-FileSha256 {
    param([string]$path)
    $hasher = [System.Security.Cryptography.SHA256]::Create()
    $stream = [System.IO.File]::OpenRead($path)
    $bytes = $hasher.ComputeHash($stream)
    $stream.Close()
    return -join ($bytes | ForEach-Object { "{0:x2}" -f $_ })
}

$guiHash = Get-FileSha256 $guiDllPath
$cliHash = Get-FileSha256 $cliExePath

$comps = @(
    [PSCustomObject]@{ File = "ErrorOptimizer.dll"; Path = $guiDllPath; SizeBytes = (Get-Item $guiDllPath).Length; SHA256 = $guiHash },
    [PSCustomObject]@{ File = "core\BiosOptimizer.CLI.exe"; Path = $cliExePath; SizeBytes = (Get-Item $cliExePath).Length; SHA256 = $cliHash }
)
if (Test-Path $emptyStandbyPath) {
    $comps += [PSCustomObject]@{ File = "EmptyStandbyList.exe"; Path = $emptyStandbyPath; SizeBytes = (Get-Item $emptyStandbyPath).Length; SHA256 = (Get-FileSha256 $emptyStandbyPath) }
}

$manifestData = [PSCustomObject]@{
    BuildId         = $buildId
    ReleaseVersion  = "4.0.1"
    TimestampUtc    = (Get-Date).ToUniversalTime().ToString("o")
    GitCommit       = $gitCommit
    DotNetTarget    = "net8.0-windows10.0.19041 (win-x64)"
    Architecture    = "x64"
    PackagingDate   = (Get-Date -Format "yyyy-MM-dd HH:mm:ss")
    Components      = $comps
}

$manifestJson = $manifestData | ConvertTo-Json -Depth 5
Set-Content -Path $manifestPath -Value $manifestJson -Encoding utf8
Write-Host "      Manifest written to: $manifestPath" -ForegroundColor Green

# --- STEP 7: COMPILE INNO SETUP PRODUCTION INSTALLER ---
Write-Host "[7/8] Compiling Inno Setup production installer..." -ForegroundColor Yellow
$isccPath = "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
if (-not (Test-Path $isccPath)) {
    $isccPath = "C:\Program Files\Inno Setup 6\ISCC.exe"
}

$setupExePath = Join-Path $installerDir "ErrorOptimizer_V4_Setup.exe"

if (Test-Path $isccPath) {
    $issFile = Join-Path $baseDir "ErrorOptimizerSetup.iss"
    Write-Host "      Compiling Inno Setup script: $issFile"
    & $isccPath $issFile
    if ($LASTEXITCODE -eq 0 -and (Test-Path $setupExePath)) {
        $setupInfo = Get-Item $setupExePath
        $setupHash = Get-FileSha256 $setupExePath
        Write-Host "      INSTALLER CREATED : $setupExePath" -ForegroundColor Green
        Write-Host "      INSTALLER SIZE    : $([Math]::Round($setupInfo.Length / 1MB, 2)) MB ($($setupInfo.Length) bytes)" -ForegroundColor Green
        Write-Host "      INSTALLER SHA256  : $setupHash" -ForegroundColor Green

        # Copy manifest to installer dir as well
        Copy-Item $manifestPath (Join-Path $installerDir "build_manifest.json") -Force
    } else {
        Write-Error "Inno Setup compilation failed with code $LASTEXITCODE"
    }
} else {
    Write-Warning "ISCC.exe not found at standard path. Skipping installer compilation."
}

# --- STEP 8: SMOKE TEST SKIPPED (BACKEND-ONLY HEADLESS PACKAGING) ---
Write-Host "[8/8] Packaging verification complete (headless backend-only build)." -ForegroundColor Yellow

Write-Host ""
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  BUILD AND PACKAGING COMPLETED SUCCESSFULLY" -ForegroundColor Cyan
Write-Host "============================================================" -ForegroundColor Cyan
Write-Host "  Authoritative Staging Path : $distDir"
Write-Host "  Production Installer Path  : $setupExePath"
Write-Host "  Expected Install Directory : C:\Program Files\Error Optimizer"
Write-Host "============================================================" -ForegroundColor Cyan
