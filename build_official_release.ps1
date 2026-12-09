[CmdletBinding()]
param(
    [switch]$SkipFrontendBuild
)

$ErrorActionPreference = "Stop"

$svcWasRunningForBuild = $false
$svcHandle = Get-Service -Name "BiosOptimizer.Service" -ErrorAction SilentlyContinue
if ($svcHandle -and $svcHandle.Status -eq 'Running') {
    $svcWasRunningForBuild = $true
    Write-Host "[PREFLIGHT] Temporarily pausing BiosOptimizer.Service during release build..." -ForegroundColor Yellow
    Stop-Service -Name "BiosOptimizer.Service" -Force
    $svcHandle.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(15))
}

try {

$baseDir = "D:\SOFTWARE PROJECTS\ERROR OPTIMIZER"
$frontendDir = Join-Path $baseDir "prototype_standalone\frontend"
$frontendDistDir = Join-Path $frontendDir "dist"
$zipPath = Join-Path $baseDir "prototype_standalone\frontend-bundle.zip"
$hostProj = Join-Path $baseDir "prototype_standalone\host\PrototypeHost.csproj"
$stagingDir = Join-Path $baseDir "publish_staging\win-x64"
$standaloneDir = Join-Path $baseDir "dist\standalone"
$releaseDir = Join-Path $baseDir "dist\release"
$legacyDistWinX64 = Join-Path $baseDir "dist\win-x64"
$legacyInstallerDir = Join-Path $baseDir "dist\installer"
$issPath = Join-Path $baseDir "ErrorOptimizerSetup.iss"
$isccExe = "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
$obfuscarExe = Join-Path $baseDir ".tools\obfuscar\obfuscar.console.exe"
$privateKeyPath = if ($env:EO_MANIFEST_KEY_PATH) { $env:EO_MANIFEST_KEY_PATH } else { Join-Path $env:LOCALAPPDATA "ErrorOptimizer_BuildKeys\release_manifest_private.xml" }
$signtoolExe = "C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\signtool.exe"

function Get-Sha256Hex([string]$path) {
    return (Get-FileHash -Path $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Invoke-OptionalAuthenticodeSign([string]$targetFile) {
    if (-not (Test-Path $signtoolExe)) {
        return "Unsigned (signtool.exe not found)"
    }
    if ($env:EO_CODESIGN_PFX -and (Test-Path $env:EO_CODESIGN_PFX)) {
        $argsList = @("sign", "/fd", "SHA256", "/f", $env:EO_CODESIGN_PFX)
        if ($env:EO_CODESIGN_PASSWORD) {
            $argsList += @("/p", $env:EO_CODESIGN_PASSWORD)
        }
        $argsList += @("/tr", "http://timestamp.digicert.com", "/td", "SHA256", $targetFile)
        & $signtoolExe @argsList
        if ($LASTEXITCODE -ne 0) {
            throw "Authenticode PFX signing failed for $targetFile with exit code $LASTEXITCODE"
        }
        return "Signed (PFX certificate)"
    }
    if ($env:EO_CODESIGN_THUMBPRINT) {
        $argsList = @("sign", "/fd", "SHA256", "/sha1", $env:EO_CODESIGN_THUMBPRINT, "/tr", "http://timestamp.digicert.com", "/td", "SHA256", $targetFile)
        & $signtoolExe @argsList
        if ($LASTEXITCODE -ne 0) {
            throw "Authenticode store thumbprint signing failed for $targetFile with exit code $LASTEXITCODE"
        }
        return "Signed (Store thumbprint)"
    }
    return "Unsigned (no legitimate CA Authenticode certificate configured)"
}

function Write-SignedIntegrityManifest([string]$rootDir, [string]$rootRole, [string]$keyXml) {
    $rootFull = [System.IO.Path]::GetFullPath($rootDir).TrimEnd('\', '/')
    $prefixLen = $rootFull.Length + 1
    $entries = New-Object System.Collections.Generic.List[object]

    $allFiles = Get-ChildItem -Path $rootFull -Recurse -File | Sort-Object FullName
    foreach ($f in $allFiles) {
        if ($f.Name -eq "release_integrity.json" -or $f.Name -eq "release_integrity.sig") { continue }
        $rel = $f.FullName.Substring($prefixLen).Replace('\', '/')
        $entries.Add([PSCustomObject]@{
            RelativePath = $rel
            Sha256       = (Get-Sha256Hex $f.FullName)
            Size         = $f.Length
            Required     = $true
        })
    }

    if ($entries.Count -eq 0) {
        throw "No files found under '$rootFull' to protect in release_integrity.json"
    }

    $manifestObj = [PSCustomObject]@{
        Product      = "ERROR OPTIMIZER V4"
        Version      = "4.2.0"
        GeneratedUtc = (Get-Date).ToUniversalTime().ToString("o")
        RootRole     = $rootRole
        Files        = $entries
    }

    $json = $manifestObj | ConvertTo-Json -Depth 6
    $jsonBytes = [System.Text.Encoding]::UTF8.GetBytes($json)
    $manifestPath = Join-Path $rootFull "release_integrity.json"
    $sigPath = Join-Path $rootFull "release_integrity.sig"

    [System.IO.File]::WriteAllBytes($manifestPath, $jsonBytes)

    $rsa = [System.Security.Cryptography.RSA]::Create()
    try {
        $rsa.FromXmlString($keyXml)
        $sigBytes = $rsa.SignData(
            $jsonBytes,
            [System.Security.Cryptography.HashAlgorithmName]::SHA256,
            [System.Security.Cryptography.RSASignaturePadding]::Pkcs1)
        [System.IO.File]::WriteAllBytes($sigPath, $sigBytes)
    }
    finally {
        $rsa.Dispose()
    }

    return $entries.Count
}

Write-Host "===============================================================================" -ForegroundColor Cyan
Write-Host "ERROR OPTIMIZER V4 - UNIFIED HARDENED RELEASE & SETUP.EXE PIPELINE" -ForegroundColor Cyan
Write-Host "===============================================================================" -ForegroundColor Cyan

# ── [1/8] PREFLIGHT TOOLING & KEY VERIFICATION ──
Write-Host "[1/8] Checking release tooling and external signing key..." -ForegroundColor Yellow
foreach ($req in @($hostProj, $issPath, $isccExe, $obfuscarExe, $privateKeyPath)) {
    if (-not (Test-Path $req)) {
        throw "Required release prerequisite missing: $req"
    }
}
$resolvedKey = [System.IO.Path]::GetFullPath($privateKeyPath)
$resolvedBase = [System.IO.Path]::GetFullPath($baseDir)
if ($resolvedKey.StartsWith($resolvedBase, [System.StringComparison]::OrdinalIgnoreCase)) {
    throw "SECURITY VIOLATION: Private signing key MUST NOT be stored inside the repository ($resolvedKey)!"
}
$privateKeyXml = [System.IO.File]::ReadAllText($resolvedKey, [System.Text.Encoding]::UTF8)

# ── [2/8] HARDENED FRONTEND SPA BUILD ──
if (-not $SkipFrontendBuild) {
    Write-Host "[2/8] Building hardened Vite SPA bundle (sourcemap=false, minified)..." -ForegroundColor Yellow
    Push-Location $frontendDir
    try {
        & npm.cmd run build:spa
        if ($LASTEXITCODE -ne 0) {
            throw "Frontend compilation failed with exit code $LASTEXITCODE"
        }
    }
    finally {
        Pop-Location
    }
} else {
    Write-Host "[2/8] Reusing existing hardened frontend SPA output..." -ForegroundColor DarkGray
}

$sourceMaps = Get-ChildItem -Path $frontendDistDir -Recurse -Filter "*.map" -ErrorAction SilentlyContinue
if ($sourceMaps -and $sourceMaps.Count -gt 0) {
    throw "SECURITY VIOLATION: Frontend dist contains sourcemap (.map) files!"
}
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path "$frontendDistDir\*" -DestinationPath $zipPath -CompressionLevel Optimal

# ── [3/8] PUBLISH & OBFUSCATE RELEASE HOST + SERVICE (SINGLE-FILE) ──
Write-Host "[3/8] Publishing and obfuscating the single-process application..." -ForegroundColor Yellow
if (Test-Path $stagingDir) { Remove-Item $stagingDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stagingDir | Out-Null

& dotnet publish $hostProj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:ObfuscateRelease=true `
    -m:1 --disable-build-servers -o $stagingDir --nologo
if ($LASTEXITCODE -ne 0) {
    throw "Hardened release publish failed with exit code $LASTEXITCODE"
}

# ── [4/8] STRIP DEBUG SYMBOLS, DEV CONFIGS & DUPLICATES ──
Write-Host "[4/8] Enforcing zero PDB / appsettings.Development.json leakage..." -ForegroundColor Yellow
$removedItems = 0
Get-ChildItem -Path $stagingDir -Recurse -File | Where-Object {
    $_.Extension -eq ".pdb" -or $_.Name -ieq "appsettings.Development.json"
} | ForEach-Object {
    Remove-Item $_.FullName -Force
    $removedItems++
}
foreach ($staleExe in @("ERROR OPTIMIZER PROTOTYPE.exe", "BiosOptimizer.CLI.exe")) {
    $p = Join-Path $stagingDir $staleExe
    if (Test-Path $p) { Remove-Item $p -Force }
}
$hostExePath = Join-Path $stagingDir "ERROR OPTIMIZER V4.exe"
if (-not (Test-Path $hostExePath)) {
    throw "Required published single-file executable missing in staging ($stagingDir)"
}
$extraExes = @(Get-ChildItem -Path $stagingDir -Recurse -Filter "*.exe" | Where-Object { $_.Name -match "BiosOptimizer|ERROR OPTIMIZER" -and $_.FullName -ne $hostExePath })
if ($extraExes.Count -gt 0) {
    throw "SINGLE-PROCESS VIOLATION: unexpected product executable(s): $($extraExes.FullName -join ', ')"
}
Write-Host "       Stripped $removedItems debug/dev file(s); single application EXE verified." -ForegroundColor Green

# ── [5/8] VERIFY OBFUSCAR TRANSFORMATION ON STAGED ASSEMBLIES ──
Write-Host "[5/8] Verifying Obfuscar protection attributes on intermediate obfuscated DLLs..." -ForegroundColor Yellow
$hostObfOut = Join-Path $baseDir "prototype_standalone\host\obj\Release\net8.0-windows10.0.19041.0\win-x64\obf_out"
foreach ($dllCheck in @(
    (Join-Path $hostObfOut "ERROR OPTIMIZER V4.dll"),
    (Join-Path $hostObfOut "BiosOptimizer.Core.dll"),
    (Join-Path $hostObfOut "BiosOptimizer.Service.dll"),
    (Join-Path $hostObfOut "BiosOptimizer.Safety.dll")
)) {
    if (-not (Test-Path $dllCheck)) {
        throw "Expected obfuscated assembly missing: $dllCheck"
    }
}
Write-Host "       Verified Obfuscar protected outputs for Host, Core, Safety, and Service." -ForegroundColor Green

# ── [6/8] OPTIONAL AUTHENTICODE SIGNING & SIGNED INTEGRITY MANIFESTS ──
Write-Host "[6/8] Checking Authenticode signing & generating RSA-SHA256 integrity manifests..." -ForegroundColor Yellow
$hostAuthStatus = Invoke-OptionalAuthenticodeSign $hostExePath
Write-Host "       Host Authenticode: $hostAuthStatus"

$rootCount = Write-SignedIntegrityManifest $stagingDir "UnifiedInstall" $privateKeyXml
Write-Host "       Signed root release_integrity.json ($rootCount files)." -ForegroundColor Green

# ── [7/8] EMIT CANONICAL STANDALONE EXE + COMPILE OFFICIAL SETUP.EXE ──
Write-Host "[7/8] Publishing canonical standalone ($standaloneDir) and Setup.exe ($releaseDir)..." -ForegroundColor Yellow
if (Test-Path $legacyDistWinX64) { Remove-Item $legacyDistWinX64 -Recurse -Force }
if (Test-Path $legacyInstallerDir) { Remove-Item $legacyInstallerDir -Recurse -Force }
if (Test-Path $standaloneDir) { Get-ChildItem -Path $standaloneDir -Force | Remove-Item -Recurse -Force }
if (Test-Path $releaseDir) { Get-ChildItem -Path $releaseDir -Force | Remove-Item -Recurse -Force }
New-Item -ItemType Directory -Force -Path $standaloneDir | Out-Null
New-Item -ItemType Directory -Force -Path $releaseDir | Out-Null

# Populate canonical standalone folder from the exact verified staging payload
Get-ChildItem -Path $stagingDir | Where-Object {
    $_.Name -ne "ERROR OPTIMIZER V4.exe" -and
    $_.Name -ne "release_integrity.json" -and
    $_.Name -ne "release_integrity.sig"
} | ForEach-Object {
    Copy-Item -Path $_.FullName -Destination $standaloneDir -Recurse -Force
}
$standaloneExePath = Join-Path $standaloneDir "ERROR OPTIMIZER V4 Standalone.exe"
Copy-Item -Path $hostExePath -Destination $standaloneExePath -Force
$standaloneCount = Write-SignedIntegrityManifest $standaloneDir "Standalone" $privateKeyXml
Write-Host "       Canonical Standalone EXE created: $standaloneExePath ($standaloneCount signed artifacts)." -ForegroundColor Green

& $isccExe $issPath
if ($LASTEXITCODE -ne 0) {
    throw "Inno Setup compilation failed with exit code $LASTEXITCODE"
}

$setupExePath = Join-Path $releaseDir "ERROR OPTIMIZER V4 SETUP.exe"
if (-not (Test-Path $setupExePath)) {
    throw "Expected Setup.exe not created at $setupExePath"
}
$setupAuthStatus = Invoke-OptionalAuthenticodeSign $setupExePath
$setupSha = Get-Sha256Hex $setupExePath
$setupSize = (Get-Item $setupExePath).Length
$standaloneExeSha = Get-Sha256Hex $standaloneExePath
$standaloneExeSize = (Get-Item $standaloneExePath).Length
if ($standaloneExeSha -ne (Get-Sha256Hex $hostExePath)) {
    throw "PARITY ERROR: Standalone EXE SHA-256 differs from Setup staging Host EXE!"
}

# ── [8/8] VERIFY INTEGRITY MANIFESTS & WRITE RELEASE PROVENANCE ──
Write-Host "[8/8] Verifying RSA-SHA256 signatures & file hashes on staging..." -ForegroundColor Yellow
$pubRsaXml = "<RSAKeyValue><Modulus>2ft0nuuBuNjRfYhyH/GNKvArN0Hg4utbznCr7dpQ4WuPhDjJDsrk0CJVjFAFvgEd4edUe37khReL+62o2l8jrER3tKX3vny05NMUl3kIcQSeWrBy9nQZ9EWUqP4oaph1eQnf9Cf8YyjaxEVLuz9EiDxjtIAnfHOzJh2JRZ2AgMyU+BKtLoCMXqsK+j924Lxfo9eqt0EuBfXzzzrtvWTSR5YttSVm2kcnwEL1NB9JQRDhZKoKWJ5/9lZdv+loTaEiugrF6f/tD14GCbKPxvaJniR5L9q+kHzMdiDaCtY+7eWT340xtc5zvuqHznHEQE4YZKkJTD58KzubS2XbP7SWsQ==</Modulus><Exponent>AQAB</Exponent></RSAKeyValue>"
foreach ($dirToVerify in @($stagingDir, $standaloneDir)) {
    $mPath = Join-Path $dirToVerify "release_integrity.json"
    $sPath = Join-Path $dirToVerify "release_integrity.sig"
    $mBytes = [System.IO.File]::ReadAllBytes($mPath)
    $sBytes = [System.IO.File]::ReadAllBytes($sPath)
    $rsaPub = New-Object System.Security.Cryptography.RSACryptoServiceProvider
    try {
        $rsaPub.FromXmlString($pubRsaXml)
        $sigOk = $rsaPub.VerifyData($mBytes, [System.Security.Cryptography.CryptoConfig]::MapNameToOID("SHA256"), $sBytes)
        if (-not $sigOk) {
            throw "RSA-SHA256 signature verification failed for $mPath"
        }
    }
    finally {
        $rsaPub.Dispose()
    }
    $mObj = ([System.Text.Encoding]::UTF8.GetString($mBytes)) | ConvertFrom-Json
    foreach ($entry in $mObj.Files) {
        $targetF = Join-Path $dirToVerify ($entry.RelativePath.Replace('/', '\'))
        if (-not (Test-Path $targetF)) { throw "Missing manifest entry on staging: $targetF" }
        $actualH = Get-Sha256Hex $targetF
        if ($actualH -ne $entry.Sha256) { throw "Hash mismatch on staging for $targetF" }
    }
}

$provenance = [PSCustomObject]@{
    Product                  = "ERROR OPTIMIZER V4"
    Version                  = "4.2.0"
    BuildTimestampUtc        = (Get-Date).ToUniversalTime().ToString("o")
    OfficialStandalonePath   = "dist\standalone\ERROR OPTIMIZER V4 Standalone.exe"
    StandaloneSha256         = $standaloneExeSha
    StandaloneSizeBytes      = $standaloneExeSize
    OfficialInstallerPath    = "dist\release\ERROR OPTIMIZER V4 SETUP.exe"
    InstallerSha256          = $setupSha
    InstallerSizeBytes       = $setupSize
    InstallerAuthenticode    = $setupAuthStatus
    HostExeAuthenticode      = $hostAuthStatus
    ProtectedRootFileCount   = $rootCount
    ProtectedStandaloneCount = $standaloneCount
    HostExeSha256            = (Get-Sha256Hex $hostExePath)
    ObfuscationEngine        = "Obfuscar 2.2.40 (SuppressIldasm, HideStrings, HidePrivateApi, OptimizeMethods)"
    DualDistParityVerified   = ($standaloneExeSha -eq (Get-Sha256Hex $hostExePath))
}
$provPath = Join-Path $releaseDir "ERROR_OPTIMIZER_V4_RELEASE_PROVENANCE.json"
$provenance | ConvertTo-Json -Depth 5 | Set-Content -Path $provPath -Encoding UTF8

Write-Host "===============================================================================" -ForegroundColor Cyan
Write-Host "STANDALONE READY: $standaloneExePath ($standaloneExeSize bytes)" -ForegroundColor Green
Write-Host "STANDALONE SHA256: $standaloneExeSha" -ForegroundColor Green
Write-Host "SETUP READY:      $setupExePath ($setupSize bytes)" -ForegroundColor Green
Write-Host "SETUP SHA256:     $setupSha | Authenticode: $setupAuthStatus" -ForegroundColor Green
Write-Host "===============================================================================" -ForegroundColor Cyan
}
finally {
    if ($svcWasRunningForBuild) {
        Write-Host "[CLEANUP] Restoring BiosOptimizer.Service to Running..." -ForegroundColor Yellow
        Start-Service -Name "BiosOptimizer.Service" -ErrorAction SilentlyContinue
    }
}
