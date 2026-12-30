param(
    [Parameter(Mandatory = $true)]
    [string]$FileListPath,

    [Parameter(Mandatory = $true)]
    [string]$InDir,

    [Parameter(Mandatory = $true)]
    [string]$OutDir,

    [Parameter(Mandatory = $true)]
    [string]$ObfuscarExe
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path $ObfuscarExe)) {
    throw "Obfuscar executable not found at '$ObfuscarExe'."
}
if (-not (Test-Path $FileListPath)) {
    throw "Bundle file list not found at '$FileListPath'."
}

$inFull = [System.IO.Path]::GetFullPath($InDir)
$outFull = [System.IO.Path]::GetFullPath($OutDir)

if (Test-Path $inFull) { Remove-Item $inFull -Recurse -Force }
if (Test-Path $outFull) { Remove-Item $outFull -Recurse -Force }
New-Item -ItemType Directory -Force -Path $inFull | Out-Null
New-Item -ItemType Directory -Force -Path $outFull | Out-Null

$ownedNames = @(
    "BiosOptimizer.IPC.dll",
    "BiosOptimizer.Safety.dll",
    "BiosOptimizer.Detection.dll",
    "BiosOptimizer.Core.dll",
    "BiosOptimizer.CLI.dll",
    "BiosOptimizer.Service.dll",
    "ERROR OPTIMIZER V4.dll",
    "ErrorOptimizerUpdateNotifier.dll"
)

$copiedSearchDirs = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)
$presentModules = New-Object System.Collections.Generic.List[string]
$seenDlls = New-Object System.Collections.Generic.HashSet[string]([System.StringComparer]::OrdinalIgnoreCase)

foreach ($rawLine in [System.IO.File]::ReadAllLines($FileListPath)) {
    if ([string]::IsNullOrWhiteSpace($rawLine)) { continue }
    $parts = $rawLine.Split('|', 2)
    $srcPath = $parts[0].Trim()
    if ([string]::IsNullOrWhiteSpace($srcPath) -or -not (Test-Path $srcPath)) { continue }

    $ext = [System.IO.Path]::GetExtension($srcPath)
    if ($ext -ne ".dll") { continue }

    $fileName = [System.IO.Path]::GetFileName($srcPath)
    $dir = [System.IO.Path]::GetDirectoryName($srcPath)
    if (-not [string]::IsNullOrWhiteSpace($dir)) {
        [void]$copiedSearchDirs.Add($dir)
    }

    if ($seenDlls.Add($fileName)) {
        Copy-Item -Path $srcPath -Destination (Join-Path $inFull $fileName) -Force
    }

    if ($ownedNames -contains $fileName -and -not ($presentModules -contains $fileName)) {
        $presentModules.Add($fileName)
    }
}

if ($presentModules.Count -eq 0) {
    throw "No target proprietary assemblies found in '$FileListPath' for obfuscation."
}

$configPath = Join-Path $inFull "obfuscar.generated.xml"
$sb = New-Object System.Text.StringBuilder
[void]$sb.AppendLine('<?xml version="1.0" encoding="utf-8"?>')
[void]$sb.AppendLine('<Obfuscator>')
[void]$sb.AppendLine("  <Var name=`"InPath`" value=`"$inFull`" />")
[void]$sb.AppendLine("  <Var name=`"OutPath`" value=`"$outFull`" />")
[void]$sb.AppendLine('  <Var name="KeepPublicApi" value="true" />')
[void]$sb.AppendLine('  <Var name="HidePrivateApi" value="true" />')
[void]$sb.AppendLine('  <Var name="HideStrings" value="true" />')
[void]$sb.AppendLine('  <Var name="OptimizeMethods" value="true" />')
[void]$sb.AppendLine('  <Var name="SuppressIldasm" value="true" />')
[void]$sb.AppendLine('  <Var name="RenameProperties" value="false" />')
[void]$sb.AppendLine('  <Var name="RenameEvents" value="false" />')
[void]$sb.AppendLine('  <Var name="ReuseNames" value="true" />')
[void]$sb.AppendLine('  <Var name="UseUnicodeNames" value="false" />')
[void]$sb.AppendLine("  <AssemblySearch path=`"$inFull`" />")
foreach ($sd in $copiedSearchDirs) {
    $escapedDir = [System.Security.SecurityElement]::Escape($sd)
    [void]$sb.AppendLine("  <AssemblySearch path=`"$escapedDir`" />")
}

foreach ($mod in $presentModules) {
    $modPath = [System.Security.SecurityElement]::Escape((Join-Path $inFull $mod))
    [void]$sb.AppendLine("  <Module file=`"$modPath`">")
    [void]$sb.AppendLine('    <SkipNamespace name="*Contracts*" />')
    [void]$sb.AppendLine('    <SkipNamespace name="*Models*" />')
    [void]$sb.AppendLine('    <SkipNamespace name="*Config*" />')
    [void]$sb.AppendLine('    <SkipNamespace name="XamlGeneratedNamespace*" />')
    [void]$sb.AppendLine('    <SkipType name="*Dto*" />')
    [void]$sb.AppendLine('    <SkipType name="*Record*" />')
    [void]$sb.AppendLine('    <SkipType name="*Payload*" />')
    [void]$sb.AppendLine('    <SkipType name="*Report*" />')
    [void]$sb.AppendLine('    <SkipType name="*Settings*" />')
    [void]$sb.AppendLine('    <SkipType name="*Config*" />')
    [void]$sb.AppendLine('    <SkipType name="*Snapshot*" />')
    [void]$sb.AppendLine('    <SkipType name="*Result*" />')
    [void]$sb.AppendLine('    <SkipType name="*Profile*" />')
    # System.Text.Json needs constructor parameter names (anonymous types and records). Without them
    # every reply to the UI throws, and so would rollback and audit journals.
    [void]$sb.AppendLine('    <SkipMethod type="*" name=".ctor" />')
    [void]$sb.AppendLine('    <SkipType name="ErrorOptimizerPrototypeHost.App" />')
    [void]$sb.AppendLine('    <SkipType name="ErrorOptimizerPrototypeHost.MainWindow" />')
    [void]$sb.AppendLine('  </Module>')
}
[void]$sb.AppendLine('</Obfuscator>')

[System.IO.File]::WriteAllText($configPath, $sb.ToString(), [System.Text.Encoding]::UTF8)

Write-Host "[OBFUSCAR] Protecting $($presentModules.Count) assemblies ($($presentModules -join ', '))..."
& $ObfuscarExe $configPath
if ($LASTEXITCODE -ne 0) {
    throw "Obfuscar failed with exit code $LASTEXITCODE"
}

foreach ($mod in $presentModules) {
    $inFile = Join-Path $inFull $mod
    $outFile = Join-Path $outFull $mod
    if (-not (Test-Path $outFile)) {
        throw "Obfuscar did not emit expected protected assembly: $outFile"
    }
    $inHash = (Get-FileHash -Path $inFile -Algorithm SHA256).Hash
    $outHash = (Get-FileHash -Path $outFile -Algorithm SHA256).Hash
    if ($inHash -eq $outHash) {
        throw "Obfuscar produced identical hash for $mod (protection did not transform assembly)."
    }
    Write-Host "[OBFUSCAR] Protected $mod (SHA256 $inHash -> $outHash)"
}
