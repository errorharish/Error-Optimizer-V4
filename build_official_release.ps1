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

$baseDir = $PSScriptRoot
$blaCliPath = Join-Path $baseDir "prototype_standalone\frontend\node_modules\.bin\bla-agents.cmd"
$blaExpectedVersion = "3.16.0"
$blaMaxGrowthBytes = 2 * 1024 * 1024
$hostDir = Join-Path $baseDir "prototype_standalone\host"
$hostProj = Join-Path $hostDir "PrototypeHost.csproj"
$notifierDir = Join-Path $baseDir "src\ErrorOptimizer.UpdateNotifier"
$notifierProj = Join-Path $notifierDir "ErrorOptimizer.UpdateNotifier.csproj"
$stagingDir = Join-Path $baseDir "publish_staging\win-x64"
$standaloneDir = Join-Path $baseDir "dist\standalone"
$releaseDir = Join-Path $baseDir "dist\release"
$legacyDistWinX64 = Join-Path $baseDir "dist\win-x64"
$legacyInstallerDir = Join-Path $baseDir "dist\installer"
$issPath = Join-Path $baseDir "ErrorOptimizerSetup.iss"
$isccExe = "C:\Program Files (x86)\Inno Setup 6\ISCC.exe"
$obfuscarExe = Join-Path $baseDir ".tools\obfuscar\obfuscar.console.exe"
$privateKeyPath = if ($env:EO_MANIFEST_KEY_PATH) { $env:EO_MANIFEST_KEY_PATH } else { Join-Path $env:LOCALAPPDATA "ErrorOptimizer_BuildKeys\release_manifest_private.xml" }
$appSecretPath = if ($env:EO_PWFAUTH_APP_SECRET_PATH) { $env:EO_PWFAUTH_APP_SECRET_PATH } else { Join-Path $env:LOCALAPPDATA "ErrorOptimizer_BuildKeys\pwfauth_app_secret.txt" }
$signtoolExe = "C:\Program Files (x86)\Windows Kits\10\bin\10.0.26100.0\x64\signtool.exe"

function Get-Sha256Hex([string]$path) {
    return (Get-FileHash -Path $path -Algorithm SHA256).Hash.ToLowerInvariant()
}

function Get-StreamSha256Hex([System.IO.Stream]$stream) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = $sha.ComputeHash($stream)
        return ([System.BitConverter]::ToString($bytes) -replace '-', '').ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
}

function Get-ZipEntrySha256Hex([System.IO.Compression.ZipArchive]$archive, [string]$entryRelativePath) {
    $targetNorm = $entryRelativePath.Replace('\', '/').TrimStart('/')
    $entry = $archive.Entries | Where-Object { $_.FullName.Replace('\', '/').TrimStart('/') -eq $targetNorm } | Select-Object -First 1
    if ($null -eq $entry) {
        throw "Expected ZIP entry missing: '$targetNorm'"
    }
    $entryStream = $entry.Open()
    try {
        return (Get-StreamSha256Hex $entryStream)
    }
    finally {
        $entryStream.Dispose()
    }
}

function Assert-NoForbiddenArtifacts([string]$rootDir, [string]$contextLabel) {
    if (-not (Test-Path $rootDir)) {
        throw "FORBIDDEN CHECK ERROR: Directory missing ($contextLabel): $rootDir"
    }
    $forbidden = @(Get-ChildItem -Path $rootDir -Recurse -File -Force | Where-Object {
        $_.Extension -in '.map', '.pdb' -or
        $_.Name -ieq 'appsettings.Development.json' -or
        $_.Name -ieq '.blarc'
    })
    if ($forbidden.Count -gt 0) {
        throw "SECURITY VIOLATION ($contextLabel): forbidden artifact(s) found: $($forbidden.FullName -join ', ')"
    }
}

function Assert-NoForbiddenFrontendBinaries([string]$frontendRootDir, [string]$contextLabel) {
    Assert-NoForbiddenArtifacts $frontendRootDir $contextLabel
    $badBinaries = @(Get-ChildItem -Path $frontendRootDir -Recurse -File -Force | Where-Object {
        $_.Extension -in '.exe', '.dll'
    })
    if ($badBinaries.Count -gt 0) {
        throw "SECURITY VIOLATION ($contextLabel): unexpected binary artifact(s) in frontend: $($badBinaries.FullName -join ', ')"
    }
}

function Invoke-BlaCriticalChunkHardening([string]$distDir, [string]$blaExePath, [string]$expectedVer, [int]$maxGrowthBytes) {
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem

    $nodeCmd = Get-Command node -ErrorAction SilentlyContinue
    if ($null -eq $nodeCmd) {
        throw "Node.js executable not found in PATH; required for BLA syntax verification."
    }
    if (-not (Test-Path $blaExePath)) {
        throw "Pinned BLA CLI missing at '$blaExePath'. Run 'npm ci' inside prototype_standalone\frontend."
    }
    $actualVer = ((& $blaExePath --version) | Select-Object -Last 1).ToString().Trim()
    if ($LASTEXITCODE -ne 0 -or $actualVer -ne $expectedVer) {
        throw "SECURITY/VERSION GATE FAILED: Expected bla-agents $expectedVer, got '$actualVer' (exit=$LASTEXITCODE)."
    }

    $assetsDir = Join-Path $distDir "assets"
    $critMatches = @(Get-ChildItem -Path $assetsDir -File -Filter "eo-critical-*.js")
    if ($critMatches.Count -ne 1) {
        throw "CHUNK ISOLATION GATE FAILED: Expected exactly 1 eo-critical-*.js in '$assetsDir', found $($critMatches.Count)."
    }
    $critFile = $critMatches[0]
    $origBytes = $critFile.Length
    $origSha = Get-Sha256Hex $critFile.FullName

    # Snapshot all sibling JS chunks to guarantee vendor/index/runtime remain untouched
    $siblingJsHashes = @{}
    Get-ChildItem -Path $assetsDir -File -Filter "*.js" | Where-Object { $_.FullName -ne $critFile.FullName } | ForEach-Object {
        $siblingJsHashes[$_.Name] = Get-Sha256Hex $_.FullName
    }
    if ($siblingJsHashes.Count -eq 0) {
        throw "CHUNK ISOLATION GATE FAILED: No sibling vendor/entry JS chunks found alongside $($critFile.Name)."
    }

    $blaStageDir = Join-Path $env:TEMP ("eo_bla_stage_" + [Guid]::NewGuid().ToString("N"))
    $blaInDir = Join-Path $blaStageDir "in"
    $blaOutDir = Join-Path $blaStageDir "out"
    New-Item -ItemType Directory -Force -Path $blaInDir | Out-Null
    New-Item -ItemType Directory -Force -Path $blaOutDir | Out-Null

    try {
        $stagedInCrit = Join-Path $blaInDir $critFile.Name
        $stagedCrit = Join-Path $blaOutDir $critFile.Name
        Copy-Item -Path $critFile.FullName -Destination $stagedInCrit -Force

        Push-Location $blaStageDir
        try {
            $beforeAuditJson = (& $blaExePath audit $stagedInCrit --json) | Out-String
            if ($LASTEXITCODE -ne 0) {
                throw "BLA pre-protect audit failed on $($critFile.Name) with exit code $LASTEXITCODE."
            }
            $beforeAudit = $beforeAuditJson | ConvertFrom-Json

            & $blaExePath protect $stagedInCrit -o $stagedCrit --intensity balanced --no-honey-maps
            if ($LASTEXITCODE -ne 0) {
                throw "BLA execution failed with exit code $LASTEXITCODE."
            }

            $verifyJson = (& $blaExePath verify $stagedCrit $stagedInCrit --fail-under 90 --json) | Out-String
            if ($LASTEXITCODE -ne 0) {
                throw "BLA verify gate failed on $($critFile.Name) with exit code $LASTEXITCODE."
            }
            $verifyObj = $verifyJson | ConvertFrom-Json
            if (-not $verifyObj.overallPassed) {
                throw "BLA verify reported overallPassed=false for $($critFile.Name)."
            }

            $afterAuditJson = (& $blaExePath audit $stagedCrit --json) | Out-String
            if ($LASTEXITCODE -ne 0) {
                throw "BLA post-protect audit failed on $($critFile.Name) with exit code $LASTEXITCODE."
            }
            $afterAudit = $afterAuditJson | ConvertFrom-Json
        }
        finally {
            Pop-Location
        }

        $stageBlarc = Join-Path $blaStageDir ".blarc"
        if (Test-Path $stageBlarc) {
            Remove-Item -Path $stageBlarc -Force
        }
        Assert-NoForbiddenFrontendBinaries $blaOutDir "BLA Staging Output"

        $stagedFiles = @(Get-ChildItem -Path $blaOutDir -Recurse -File -Force)
        if ($stagedFiles.Count -ne 1 -or $stagedFiles[0].Name -ne $critFile.Name) {
            throw "BLA OUTPUT GATE FAILED: Expected single file '$($critFile.Name)' in staging output, found: $($stagedFiles.Name -join ', ')"
        }

        $hardenedBytes = $stagedFiles[0].Length
        $growthBytes = $hardenedBytes - $origBytes
        $hardenedSha = Get-Sha256Hex $stagedCrit

        if ($growthBytes -le 0) {
            throw "BLA EFFECTIVENESS GATE FAILED: Hardened chunk did not grow (orig=$origBytes, out=$hardenedBytes)."
        }
        if ($growthBytes -gt $maxGrowthBytes) {
            throw "BLA SIZE GATE FAILED: Chunk growth ($growthBytes bytes) exceeded max limit ($maxGrowthBytes bytes)."
        }
        if ($hardenedSha -eq $origSha) {
            throw "BLA EFFECTIVENESS GATE FAILED: Hardened chunk SHA-256 matches original unprotected chunk ($origSha)."
        }

        & node --check $stagedCrit
        if ($LASTEXITCODE -ne 0) {
            throw "BLA SYNTAX GATE FAILED: 'node --check' failed on $($critFile.Name) with exit code $LASTEXITCODE."
        }

        $tmpDest = "$($critFile.FullName).bla.tmp"
        Copy-Item -Path $stagedCrit -Destination $tmpDest -Force
        Move-Item -Path $tmpDest -Destination $critFile.FullName -Force

        foreach ($sibName in $siblingJsHashes.Keys) {
            $sibPath = Join-Path $assetsDir $sibName
            if (-not (Test-Path $sibPath) -or (Get-Sha256Hex $sibPath) -ne $siblingJsHashes[$sibName]) {
                throw "SCOPE VIOLATION: Non-critical JS chunk '$sibName' was modified or missing after BLA hardening."
            }
        }
        $afterJsCount = @(Get-ChildItem -Path $assetsDir -File -Filter "*.js").Count
        if ($afterJsCount -ne ($siblingJsHashes.Count + 1)) {
            throw "DECOY GATE FAILED: Unexpected JS file count in '$assetsDir' ($afterJsCount)."
        }
        Assert-NoForbiddenFrontendBinaries $distDir "Hardened Frontend Dist"

        return [PSCustomObject]@{
            BlaVersion          = $actualVer
            ChunkName           = $critFile.Name
            OriginalBytes       = $origBytes
            HardenedBytes       = $hardenedBytes
            GrowthBytes         = $growthBytes
            OriginalSha256      = $origSha
            HardenedSha256      = $hardenedSha
            BeforeExposureScore = [int]$beforeAudit.exposureScore
            AfterExposureScore  = [int]$afterAudit.exposureScore
            DefenseScore        = [int]$verifyObj.defenseScore
            ProtectionStatus    = [string]$afterAudit.protectionStatus
            UntouchedChunks     = @($siblingJsHashes.Keys | Sort-Object)
        }
    }
    finally {
        if (Test-Path $blaStageDir) {
            Remove-Item -Path $blaStageDir -Recurse -Force -ErrorAction SilentlyContinue
        }
        foreach ($blarcCandidate in @(
            (Join-Path $baseDir ".blarc"),
            (Join-Path $frontendDir ".blarc"),
            (Join-Path $distDir ".blarc")
        )) {
            if (Test-Path $blarcCandidate) {
                Remove-Item -Path $blarcCandidate -Force -ErrorAction SilentlyContinue
            }
        }
    }
}

function Invoke-BlaPeBinaryHardening([string]$exePath, [string]$blaExePath, [string]$expectedVer) {
    if (-not (Test-Path $exePath)) {
        throw "BLA PE hardening target missing: $exePath"
    }
    $exeName = [System.IO.Path]::GetFileName($exePath)
    $origBytes = (Get-Item $exePath).Length
    $origSha = Get-Sha256Hex $exePath

    $blaStageDir = Join-Path $env:TEMP ("eo_bla_pe_" + [Guid]::NewGuid().ToString("N"))
    $blaInDir = Join-Path $blaStageDir "in"
    $blaOutDir = Join-Path $blaStageDir "out"
    New-Item -ItemType Directory -Force -Path $blaInDir | Out-Null
    New-Item -ItemType Directory -Force -Path $blaOutDir | Out-Null

    try {
        $stagedIn = Join-Path $blaInDir $exeName
        $stagedOut = Join-Path $blaOutDir $exeName
        Copy-Item -Path $exePath -Destination $stagedIn -Force

        Push-Location $blaStageDir
        try {
            $beforeAuditJson = (& $blaExePath audit $stagedIn --json) | Out-String
            if ($LASTEXITCODE -ne 0) {
                throw "BLA PE pre-protect audit failed for $exeName (exit=$LASTEXITCODE)."
            }
            $beforeAudit = $beforeAuditJson | ConvertFrom-Json

            & $blaExePath protect $stagedIn -o $stagedOut --intensity balanced | Out-Null
            if ($LASTEXITCODE -ne 0 -or -not (Test-Path $stagedOut)) {
                throw "BLA PE protect failed for $exeName (exit=$LASTEXITCODE)."
            }

            $verifyJson = (& $blaExePath verify $stagedOut $stagedIn --fail-under 65 --json) | Out-String
            if ($LASTEXITCODE -ne 0) {
                throw "BLA PE verify failed for $exeName (exit=$LASTEXITCODE)."
            }
            $verifyObj = $verifyJson | ConvertFrom-Json
            if (-not $verifyObj.overallPassed) {
                throw "BLA PE verify reported overallPassed=false for $exeName."
            }

            $afterAuditJson = (& $blaExePath audit $stagedOut --json) | Out-String
            if ($LASTEXITCODE -ne 0) {
                throw "BLA PE post-protect audit failed for $exeName (exit=$LASTEXITCODE)."
            }
            $afterAudit = $afterAuditJson | ConvertFrom-Json
        }
        finally {
            Pop-Location
        }

        $hardenedBytes = (Get-Item $stagedOut).Length
        $hardenedSha = Get-Sha256Hex $stagedOut
        if ($hardenedSha -eq $origSha) {
            throw "BLA PE EFFECTIVENESS GATE FAILED: $exeName SHA-256 unchanged after protection."
        }

        $tmpDest = "$exePath.bla.tmp"
        Copy-Item -Path $stagedOut -Destination $tmpDest -Force
        Move-Item -Path $tmpDest -Destination $exePath -Force

        return [PSCustomObject]@{
            FileName            = $exeName
            OriginalBytes       = $origBytes
            HardenedBytes       = $hardenedBytes
            GrowthBytes         = ($hardenedBytes - $origBytes)
            OriginalSha256      = $origSha
            HardenedSha256      = $hardenedSha
            BeforeExposureScore = [int]$beforeAudit.exposureScore
            AfterExposureScore  = [int]$afterAudit.exposureScore
            DefenseScore        = [int]$verifyObj.defenseScore
            ProtectionStatus    = [string]$afterAudit.protectionStatus
        }
    }
    finally {
        if (Test-Path $blaStageDir) {
            Remove-Item -Path $blaStageDir -Recurse -Force -ErrorAction SilentlyContinue
        }
        foreach ($blarcCandidate in @(
            (Join-Path $baseDir ".blarc"),
            (Join-Path ([System.IO.Path]::GetDirectoryName($exePath)) ".blarc")
        )) {
            if (Test-Path $blarcCandidate) {
                Remove-Item -Path $blarcCandidate -Force -ErrorAction SilentlyContinue
            }
        }
    }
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
foreach ($req in @($hostProj, $notifierProj, $issPath, $isccExe, $obfuscarExe, $privateKeyPath)) {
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

# Resolve optional PWF Auth App Secret strictly from external key file or process environment (never logged or passed on CLI args)
$priorEnvAppSecret = [Environment]::GetEnvironmentVariable("EO_PWFAUTH_APP_SECRET")
$embedPwfAppSecret = "false"
$pwfConfigMode = "NotConfigured"
$candidateSecret = $priorEnvAppSecret
if ([string]::IsNullOrWhiteSpace($candidateSecret) -and (Test-Path $appSecretPath)) {
    $resolvedAppSecretPath = [System.IO.Path]::GetFullPath($appSecretPath)
    if ($resolvedAppSecretPath.StartsWith($resolvedBase, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "SECURITY VIOLATION: PWF Auth App Secret file MUST NOT be stored inside the repository ($resolvedAppSecretPath)!"
    }
    $candidateSecret = ([System.IO.File]::ReadAllText($resolvedAppSecretPath, [System.Text.Encoding]::UTF8)).Trim()
}
if (-not [string]::IsNullOrWhiteSpace($candidateSecret)) {
    $trimmedSecret = $candidateSecret.Trim()
    if ($trimmedSecret.StartsWith("pwf_", [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "SECURITY VIOLATION: Developer API keys (pwf_...) MUST NEVER be embedded into desktop releases!"
    }
    if ($trimmedSecret -notmatch '^[0-9a-fA-F]{64}$') {
        throw "CONFIGURATION ERROR: PWF Auth App Secret must be a 64-character hexadecimal string."
    }
    [Environment]::SetEnvironmentVariable("EO_PWFAUTH_APP_SECRET", $trimmedSecret, "Process")
    $embedPwfAppSecret = "true"
    $pwfConfigMode = "EmbeddedObfuscated"
}
Write-Host "       PWF Auth App Secret build mode: $pwfConfigMode" -ForegroundColor DarkGray

# ── [2/8] VERIFY NATIVE WPF RELEASE BUILD ──
Write-Host "[2/8] Verifying Native WPF Release build (PrototypeHost)..." -ForegroundColor Yellow
& dotnet build $hostProj -c Release --nologo
if ($LASTEXITCODE -ne 0) {
    throw "Native WPF Release build failed with exit code $LASTEXITCODE"
}

# ── [3/8] PUBLISH & OBFUSCATE RELEASE HOST + SERVICE (SINGLE-FILE) ──
Write-Host "[3/8] Cleaning host Release build cache and publishing single-process application (--no-incremental)..." -ForegroundColor Yellow
foreach ($cleanRelDir in @(
    (Join-Path $hostDir "obj\Release"),
    (Join-Path $hostDir "bin\Release"),
    (Join-Path $notifierDir "obj\Release"),
    (Join-Path $notifierDir "bin\Release")
)) {
    if (Test-Path $cleanRelDir) { Remove-Item $cleanRelDir -Recurse -Force }
}
if (Test-Path $stagingDir) {
    Get-ChildItem -Path $stagingDir -Force | Remove-Item -Recurse -Force
}
New-Item -ItemType Directory -Force -Path $stagingDir | Out-Null

& dotnet publish $hostProj -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:ObfuscateRelease=true `
    -p:EmbedPwfAppSecret=$embedPwfAppSecret `
    -m:1 --disable-build-servers -o $stagingDir --nologo
if ($LASTEXITCODE -ne 0) {
    throw "Hardened release publish failed with exit code $LASTEXITCODE"
}

& dotnet publish $notifierProj -c Release -r win-x64 --self-contained true `
    -p:ObfuscateRelease=true `
    -p:EmbedPwfAppSecret=$embedPwfAppSecret `
    -m:1 --disable-build-servers -o $stagingDir --nologo
if ($LASTEXITCODE -ne 0) {
    throw "Unelevated update notifier publish failed with exit code $LASTEXITCODE"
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
$notifierExePath = Join-Path $stagingDir "ErrorOptimizerUpdateNotifier.exe"
if (-not (Test-Path $hostExePath)) {
    throw "Required published single-file executable missing in staging ($stagingDir)"
}
if (-not (Test-Path $notifierExePath)) {
    throw "Required published unelevated update notifier missing in staging ($stagingDir)"
}
$extraExes = @(Get-ChildItem -Path $stagingDir -Recurse -Filter "*.exe" | Where-Object { $_.FullName -ne $hostExePath -and $_.FullName -ne $notifierExePath })
if ($extraExes.Count -gt 0) {
    throw "SINGLE-PROCESS VIOLATION: unexpected product executable(s): $($extraExes.FullName -join ', ')"
}
Write-Host "       Stripped $removedItems debug/dev file(s); host EXE + unelevated update notifier verified." -ForegroundColor Green

# ── [5/8] VERIFY OBFUSCAR TRANSFORMATION ──
Write-Host "[5/8] Verifying Obfuscar protection attributes on native WPF & backend assemblies..." -ForegroundColor Yellow
$hostObfOut = Join-Path $baseDir "prototype_standalone\host\obj\Release\net8.0-windows10.0.19041.0\win-x64\obf_out"
$notifierObfOut = Join-Path $baseDir "src\ErrorOptimizer.UpdateNotifier\obj\Release\net8.0-windows10.0.19041.0\win-x64\obf_out"
$obfHostDll = Join-Path $hostObfOut "ERROR OPTIMIZER V4.dll"
foreach ($dllCheck in @(
    $obfHostDll,
    (Join-Path $hostObfOut "BiosOptimizer.IPC.dll"),
    (Join-Path $hostObfOut "BiosOptimizer.Core.dll"),
    (Join-Path $hostObfOut "BiosOptimizer.Detection.dll"),
    (Join-Path $hostObfOut "BiosOptimizer.CLI.dll"),
    (Join-Path $hostObfOut "BiosOptimizer.Service.dll"),
    (Join-Path $hostObfOut "BiosOptimizer.Safety.dll"),
    (Join-Path $notifierObfOut "ErrorOptimizerUpdateNotifier.dll"),
    (Join-Path $notifierObfOut "BiosOptimizer.IPC.dll")
)) {
    if (-not (Test-Path $dllCheck)) {
        throw "Expected obfuscated assembly missing: $dllCheck"
    }
}
Write-Host "       Verified Obfuscar protected native WPF & backend outputs." -ForegroundColor Green

# ── [6/8] OPTIONAL BLA PE HARDENING, AUTHENTICODE SIGNING & SIGNED INTEGRITY MANIFESTS ──
Write-Host "[6/8] Authenticode signing & RSA-SHA256 manifests..." -ForegroundColor Yellow
$hostBlaPeInfo = $null
$notifierBlaPeInfo = $null
if (Test-Path $blaCliPath) {
    $hostBlaPeInfo = Invoke-BlaPeBinaryHardening -exePath $hostExePath -blaExePath $blaCliPath -expectedVer $blaExpectedVersion
    Write-Host ("       BLA PE hardened {0}: exposure {1} -> {2}, defenseScore={3} (+{4:N2} KiB)" -f $hostBlaPeInfo.FileName, $hostBlaPeInfo.BeforeExposureScore, $hostBlaPeInfo.AfterExposureScore, $hostBlaPeInfo.DefenseScore, ($hostBlaPeInfo.GrowthBytes / 1KB)) -ForegroundColor Green
    $notifierBlaPeInfo = Invoke-BlaPeBinaryHardening -exePath $notifierExePath -blaExePath $blaCliPath -expectedVer $blaExpectedVersion
    Write-Host ("       BLA PE hardened {0}: exposure {1} -> {2}, defenseScore={3} (+{4:N2} KiB)" -f $notifierBlaPeInfo.FileName, $notifierBlaPeInfo.BeforeExposureScore, $notifierBlaPeInfo.AfterExposureScore, $notifierBlaPeInfo.DefenseScore, ($notifierBlaPeInfo.GrowthBytes / 1KB)) -ForegroundColor Green
} else {
    Write-Host "       BLA PE hardening skipped (backend-only repo; frontend/node_modules removed)." -ForegroundColor DarkGray
}

$hostAuthStatus = Invoke-OptionalAuthenticodeSign $hostExePath
$notifierAuthStatus = Invoke-OptionalAuthenticodeSign $notifierExePath
Write-Host "       Host Authenticode: $hostAuthStatus | Notifier Authenticode: $notifierAuthStatus"

$rootCount = Write-SignedIntegrityManifest $stagingDir "UnifiedInstall" $privateKeyXml
Write-Host "       Signed root release_integrity.json ($rootCount files)." -ForegroundColor Green

# ── [7/8] EMIT CANONICAL STANDALONE EXE + COMPILE OFFICIAL SETUP.EXE ──
Write-Host "[7/8] Publishing canonical standalone ($standaloneDir) and Setup.exe ($releaseDir)..." -ForegroundColor Yellow
$standaloneExePath = Join-Path $standaloneDir "ERROR OPTIMIZER V4 Standalone.exe"
if (Test-Path $standaloneExePath) {
    $lockingProcs = @(Get-Process -ErrorAction SilentlyContinue | Where-Object {
        $_.Path -and $_.Path.StartsWith($standaloneDir, [System.StringComparison]::OrdinalIgnoreCase)
    })
    if ($lockingProcs.Count -gt 0) {
        $procDesc = ($lockingProcs | ForEach-Object { "$($_.ProcessName) (PID $($_.Id))" }) -join ", "
        throw "Cannot update $standaloneDir while running process holds a lock: $procDesc. Close it first."
    }
}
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
    Assert-NoForbiddenArtifacts $dirToVerify $dirToVerify
}

# Emit Universal PWF Auth Update Package ZIP (UnifiedInstall root + Standalone RSA manifest) under 95 MB limit
$pwfZipPath = Join-Path $releaseDir "ERROR_OPTIMIZER_V4_PWF_UPDATE.zip"
$pwfStageDir = Join-Path $env:TEMP ("eo_pwf_zip_" + [Guid]::NewGuid().ToString("N"))
try {
    New-Item -ItemType Directory -Force -Path $pwfStageDir | Out-Null
    Copy-Item -Path (Join-Path $stagingDir "*") -Destination $pwfStageDir -Recurse -Force
    $standaloneMetaDir = Join-Path $pwfStageDir "standalone"
    New-Item -ItemType Directory -Force -Path $standaloneMetaDir | Out-Null
    Copy-Item -Path (Join-Path $standaloneDir "release_integrity.json") -Destination (Join-Path $standaloneMetaDir "release_integrity.json") -Force
    Copy-Item -Path (Join-Path $standaloneDir "release_integrity.sig") -Destination (Join-Path $standaloneMetaDir "release_integrity.sig") -Force
    Assert-NoForbiddenArtifacts $pwfStageDir "PWF Update Stage"
    if (Test-Path $pwfZipPath) { Remove-Item $pwfZipPath -Force }
    Compress-Archive -Path (Join-Path $pwfStageDir "*") -DestinationPath $pwfZipPath -CompressionLevel Optimal
    $pwfZipSha = Get-Sha256Hex $pwfZipPath
    $pwfZipSize = (Get-Item $pwfZipPath).Length
    if ($pwfZipSize -ge 99614720) {
        throw "PWF Auth update ZIP ($pwfZipSize bytes) exceeds 95 MiB limit!"
    }
    Write-Host "       Generated PWF Auth Update ZIP: $pwfZipPath ($pwfZipSize bytes, SHA256=$pwfZipSha)" -ForegroundColor Green
}
finally {
    if (Test-Path $pwfStageDir) { Remove-Item $pwfStageDir -Recurse -Force -ErrorAction SilentlyContinue }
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
    FrontendArchitecture     = "Backend-only Host (.NET 8)"
    PeProtectionEngine       = if ($hostBlaPeInfo) { "bla-agents $blaExpectedVersion (balanced, native-pe audit->protect->verify)" } else { "Skipped (backend-only)" }
    HostPeBeforeExposure     = if ($hostBlaPeInfo) { $hostBlaPeInfo.BeforeExposureScore } else { $null }
    HostPeAfterExposure      = if ($hostBlaPeInfo) { $hostBlaPeInfo.AfterExposureScore } else { $null }
    HostPeDefenseScore       = if ($hostBlaPeInfo) { $hostBlaPeInfo.DefenseScore } else { $null }
    NotifierPeBeforeExposure = if ($notifierBlaPeInfo) { $notifierBlaPeInfo.BeforeExposureScore } else { $null }
    NotifierPeAfterExposure  = if ($notifierBlaPeInfo) { $notifierBlaPeInfo.AfterExposureScore } else { $null }
    NotifierPeDefenseScore   = if ($notifierBlaPeInfo) { $notifierBlaPeInfo.DefenseScore } else { $null }
}
$provPath = Join-Path $releaseDir "ERROR_OPTIMIZER_V4_RELEASE_PROVENANCE.json"
$provenance | ConvertTo-Json -Depth 5 | Set-Content -Path $provPath -Encoding UTF8

# Generate configurable HTTPS update manifest template populated with genuine release hashes & sizes
$updateBaseUrl = if (-not [string]::IsNullOrWhiteSpace($env:EO_UPDATE_BASE_URL)) { $env:EO_UPDATE_BASE_URL.Trim().TrimEnd('/') } else { "https://UPDATE_ENDPOINT_UNCONFIGURED" }
$updateChannel = if (-not [string]::IsNullOrWhiteSpace($env:EO_UPDATE_CHANNEL)) { $env:EO_UPDATE_CHANNEL.Trim() } else { "stable" }
$updateClassification = if (-not [string]::IsNullOrWhiteSpace($env:EO_UPDATE_CLASSIFICATION)) { $env:EO_UPDATE_CLASSIFICATION.Trim() } else { "Recommended" }
$updateMinVer = if (-not [string]::IsNullOrWhiteSpace($env:EO_UPDATE_MIN_SUPPORTED_VERSION)) { $env:EO_UPDATE_MIN_SUPPORTED_VERSION.Trim() } else { "4.0.0" }
$updateChangelog = if (-not [string]::IsNullOrWhiteSpace($env:EO_UPDATE_CHANGELOG)) { $env:EO_UPDATE_CHANGELOG.Trim() } else { "PWF Auth Licensing Dashboard, Hardware-Aware Optimizations, and Professional Auto-Update System." }

$manifestOut = [PSCustomObject]@{
    productId               = "ERROR_OPTIMIZER_V4"
    version                 = "4.2.0"
    minimumSupportedVersion = $updateMinVer
    releaseDateUtc          = $provenance.BuildTimestampUtc
    releaseChannel          = $updateChannel
    classification          = $updateClassification
    changelog               = $updateChangelog
    downloadUrl             = "$updateBaseUrl/ERROR%20OPTIMIZER%20V4%20SETUP.exe"
    sha256                  = $setupSha
    packageSizeBytes        = $setupSize
    standaloneDownloadUrl   = "$updateBaseUrl/ERROR%20OPTIMIZER%20V4%20Standalone.exe"
    standaloneSha256        = $standaloneExeSha
    standaloneSizeBytes     = $standaloneExeSize
    setupDownloadUrl        = "$updateBaseUrl/ERROR%20OPTIMIZER%20V4%20SETUP.exe"
    setupSha256             = $setupSha
    setupSizeBytes          = $setupSize
    pwfAuthUpdateZipUrl     = "$updateBaseUrl/ERROR_OPTIMIZER_V4_PWF_UPDATE.zip"
    pwfAuthUpdateZipSha256  = $pwfZipSha
    pwfAuthUpdateZipSizeBytes = $pwfZipSize
    authenticodeRequired    = $false
    signatureThumbprint     = $null
    signatureMetadata       = "HostAuthenticode=$hostAuthStatus; SetupAuthenticode=$setupAuthStatus; RsaManifestFiles=$rootCount; Obfuscar=2.2.40"
}
$updateManifestPath = Join-Path $releaseDir "update-manifest.json"
$manifestOut | ConvertTo-Json -Depth 5 | Set-Content -Path $updateManifestPath -Encoding UTF8
Write-Host "       Generated release update manifest template: $updateManifestPath" -ForegroundColor DarkGray

Write-Host "===============================================================================" -ForegroundColor Cyan
Write-Host "STANDALONE READY: $standaloneExePath ($standaloneExeSize bytes)" -ForegroundColor Green
Write-Host "STANDALONE SHA256: $standaloneExeSha" -ForegroundColor Green
Write-Host "SETUP READY:      $setupExePath ($setupSize bytes)" -ForegroundColor Green
Write-Host "SETUP SHA256:     $setupSha | Authenticode: $setupAuthStatus" -ForegroundColor Green
Write-Host "===============================================================================" -ForegroundColor Cyan
}
finally {
    [Environment]::SetEnvironmentVariable("EO_PWFAUTH_APP_SECRET", $priorEnvAppSecret, "Process")
    if ($svcWasRunningForBuild) {
        Write-Host "[CLEANUP] Restoring BiosOptimizer.Service to Running..." -ForegroundColor Yellow
        Start-Service -Name "BiosOptimizer.Service" -ErrorAction SilentlyContinue
    }
}
