using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Windows.Management.Deployment;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Services;
using Microsoft.Win32;

namespace BiosOptimizer.CLI.Adapters;

public class WindowsPackageManager : IPackageManager
{
    private readonly object _cacheLock = new();
    private List<InstalledPackage>? _cachedPackages;
    private DateTime _lastPackageScan = DateTime.MinValue;

    public void InvalidateCache()
    {
        lock (_cacheLock)
        {
            _cachedPackages = null;
            _lastPackageScan = DateTime.MinValue;
        }
    }

    public static string? GetActiveUserSid()
    {
        var info = InteractiveUserResolver.ResolveActiveUser();
        return info.IsAvailable ? info.UserSid : null;
    }

    public List<InstalledPackage> GetInstalledPackages() => GetInstalledPackages(forceRefresh: false);

    public List<InstalledPackage> GetInstalledPackages(bool forceRefresh)
    {
        lock (_cacheLock)
        {
            if (!forceRefresh && _cachedPackages != null && (DateTime.UtcNow - _lastPackageScan).TotalSeconds < 5)
            {
                return new List<InstalledPackage>(_cachedPackages);
            }
        }
        var list = new List<InstalledPackage>();
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return list;

        var activeSid = GetActiveUserSid();
        var inboxFullNames = LoadInboxPackageFullNames();
        var endOfLifeFullNames = LoadEndOfLifePackageFullNames(activeSid);
        var (psMeta, psProvisioned) = LoadAppxMetadataEnrichment(activeSid);

        try
        {
            var pm = new PackageManager();
            var packages = !string.IsNullOrEmpty(activeSid)
                ? pm.FindPackagesForUser(activeSid)
                : pm.FindPackagesForUser("");

            var pkgList = packages.ToList();
            var reverseDeps = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in pkgList)
            {
                try
                {
                    foreach (var dep in p.Dependencies)
                    {
                        string depFull = dep.Id.FullName;
                        if (!reverseDeps.TryGetValue(depFull, out var holders))
                        {
                            holders = new List<string>();
                            reverseDeps[depFull] = holders;
                        }
                        holders.Add(p.Id.Name);
                    }
                }
                catch { }
            }

            foreach (var pkg in pkgList)
            {
                var dispName = "";
                var pubDispName = "";
                var installLocation = "";
                try { dispName = pkg.DisplayName; } catch { }
                try { pubDispName = pkg.PublisherDisplayName; } catch { }
                try { installLocation = pkg.InstalledLocation?.Path ?? ""; } catch { }

                if (string.IsNullOrWhiteSpace(dispName)) dispName = pkg.Id.Name;
                if (string.IsNullOrWhiteSpace(pubDispName)) pubDispName = GetFriendlyPublisher(pkg.Id.Publisher);

                bool hasPsMeta = psMeta.TryGetValue(pkg.Id.FullName, out var meta);
                bool isSystemSig = pkg.SignatureKind == Windows.ApplicationModel.PackageSignatureKind.System ||
                                   (hasPsMeta && string.Equals(meta.SignatureKind, "System", StringComparison.OrdinalIgnoreCase));
                bool isSystemApps = installLocation.Contains(@"\Windows\SystemApps\", StringComparison.OrdinalIgnoreCase) ||
                                    installLocation.Contains(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase);
                bool isInboxNonRemovable = isSystemSig || isSystemApps ||
                    (hasPsMeta && meta.NonRemovable) ||
                    inboxFullNames.Contains(pkg.Id.FullName) ||
                    inboxFullNames.Contains(pkg.Id.FamilyName);
                bool isProvisioned =
                    psProvisioned.Contains(pkg.Id.FullName) ||
                    psProvisioned.Any(pn => pn.StartsWith(pkg.Id.Name + "_", StringComparison.OrdinalIgnoreCase)) ||
                    inboxFullNames.Contains(pkg.Id.FamilyName) ||
                    inboxFullNames.Contains(pkg.Id.FullName);

                bool isPendingRemoval = endOfLifeFullNames.Contains(pkg.Id.FullName);
                try
                {
                    var st = pkg.Status;
                    if (!st.VerifyIsOK() && (st.NeedsRemediation || st.Disabled))
                        isPendingRemoval = true;
                }
                catch { }

                reverseDeps.TryGetValue(pkg.Id.FullName, out var depHolders);

                list.Add(new InstalledPackage
                {
                    Name = pkg.Id.Name,
                    DisplayName = dispName,
                    FullName = pkg.Id.FullName,
                    FamilyName = pkg.Id.FamilyName,
                    Publisher = pkg.Id.Publisher,
                    PublisherDisplayName = pubDispName,
                    Version = $"{pkg.Id.Version.Major}.{pkg.Id.Version.Minor}.{pkg.Id.Version.Build}.{pkg.Id.Version.Revision}",
                    IsFramework = pkg.IsFramework || (hasPsMeta && meta.IsFramework),
                    IsResource = pkg.IsResourcePackage || (hasPsMeta && meta.IsResource),
                    IsSystemComponent = isSystemSig || isSystemApps,
                    IsNonRemovable = isInboxNonRemovable,
                    IsBundle = pkg.IsBundle,
                    InstallLocation = installLocation,
                    DependentPackages = depHolders ?? new List<string>(),
                    UserInstalled = true,
                    IsInstalledForActiveUser = true,
                    IsStagedOnly = false,
                    IsPendingRemoval = isPendingRemoval,
                    Provisioned = isProvisioned,
                    LifecycleState = PackageLifecycleState.CurrentUserRegistered | PackageLifecycleState.Staged | (isPendingRemoval ? PackageLifecycleState.PendingRemoval : (PackageLifecycleState)0)
                });
            }

            // Include all-user / staged packages not registered for the active user (when running elevated)
            try
            {
                var seenFullNames = new HashSet<string>(list.Select(x => x.FullName), StringComparer.OrdinalIgnoreCase);
                var seenNames = new HashSet<string>(list.Select(x => x.Name), StringComparer.OrdinalIgnoreCase);
                foreach (var pkg in pm.FindPackages())
                {
                    if (seenFullNames.Contains(pkg.Id.FullName)) continue;
                    bool isSysSig = pkg.SignatureKind == Windows.ApplicationModel.PackageSignatureKind.System;
                    string instLoc = string.Empty;
                    try { instLoc = pkg.InstalledLocation?.Path ?? string.Empty; } catch { }
                    bool isSysLoc = instLoc.Contains(@"\Windows\SystemApps\", StringComparison.OrdinalIgnoreCase) ||
                                    instLoc.Contains(@"\Windows\System32\", StringComparison.OrdinalIgnoreCase);
                    bool isProv = psProvisioned.Contains(pkg.Id.FullName) ||
                                  psProvisioned.Any(pn => pn.StartsWith(pkg.Id.Name + "_", StringComparison.OrdinalIgnoreCase));
                    bool isAllUserPending = endOfLifeFullNames.Contains(pkg.Id.FullName);
                    try
                    {
                        var st = pkg.Status;
                        if (!st.VerifyIsOK() && (st.NeedsRemediation || st.Disabled))
                            isAllUserPending = true;
                    }
                    catch { }

                    list.Add(new InstalledPackage
                    {
                        Name = pkg.Id.Name,
                        DisplayName = pkg.Id.Name,
                        FullName = pkg.Id.FullName,
                        FamilyName = pkg.Id.FamilyName,
                        Publisher = pkg.Id.Publisher,
                        PublisherDisplayName = GetFriendlyPublisher(pkg.Id.Publisher),
                        Version = $"{pkg.Id.Version.Major}.{pkg.Id.Version.Minor}.{pkg.Id.Version.Build}.{pkg.Id.Version.Revision}",
                        IsFramework = pkg.IsFramework,
                        IsResource = pkg.IsResourcePackage,
                        IsSystemComponent = isSysSig || isSysLoc,
                        IsNonRemovable = isSysSig || isSysLoc || inboxFullNames.Contains(pkg.Id.FullName) || inboxFullNames.Contains(pkg.Id.FamilyName),
                        IsBundle = pkg.IsBundle,
                        InstallLocation = instLoc,
                        UserInstalled = false,
                        IsInstalledForActiveUser = false,
                        IsStagedOnly = true,
                        IsPendingRemoval = isAllUserPending,
                        Provisioned = isProv,
                        LifecycleState = PackageLifecycleState.OtherUserRegistered | PackageLifecycleState.Staged | (isProv ? PackageLifecycleState.Provisioned : (PackageLifecycleState)0) | (isAllUserPending ? PackageLifecycleState.PendingRemoval : (PackageLifecycleState)0)
                    });
                    seenNames.Add(pkg.Id.Name);
                    seenFullNames.Add(pkg.Id.FullName);
                }

                // Include provisioned-only online packages that have no per-user registration yet
                foreach (string provName in psProvisioned)
                {
                    int us = provName.IndexOf('_');
                    string baseName = us > 0 ? provName[..us] : provName;
                    if (seenNames.Contains(baseName)) continue;

                    list.Add(new InstalledPackage
                    {
                        Name = baseName,
                        DisplayName = baseName,
                        FullName = provName,
                        FamilyName = baseName,
                        Version = "Provisioned",
                        UserInstalled = false,
                        IsInstalledForActiveUser = false,
                        IsStagedOnly = true,
                        Provisioned = true,
                        LifecycleState = PackageLifecycleState.Provisioned
                    });
                    seenNames.Add(baseName);
                }
            }
            catch { }
        }
        catch (Exception)
        {
            try
            {
                string psCmd = !string.IsNullOrEmpty(activeSid)
                    ? $"Get-AppxPackage -User '{activeSid}' | Select-Object Name, PackageFullName, PackageFamilyName, Publisher, Version, IsFramework, IsResourcePackage, IsBundle, NonRemovable, SignatureKind, InstallLocation | ConvertTo-Json -Depth 2"
                    : "Get-AppxPackage | Select-Object Name, PackageFullName, PackageFamilyName, Publisher, Version, IsFramework, IsResourcePackage, IsBundle, NonRemovable, SignatureKind, InstallLocation | ConvertTo-Json -Depth 2";

                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{psCmd}\"",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var process = System.Diagnostics.Process.Start(psi);
                if (process != null)
                {
                    var output = process.StandardOutput.ReadToEnd();
                    process.WaitForExit(5000);
                    using var doc = System.Text.Json.JsonDocument.Parse(output);
                    if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array)
                    {
                        foreach (var elem in doc.RootElement.EnumerateArray())
                        {
                            var name = elem.TryGetProperty("Name", out var np) ? np.GetString() : "";
                            var fullName = elem.TryGetProperty("PackageFullName", out var fnp) ? fnp.GetString() : "";
                            var famName = elem.TryGetProperty("PackageFamilyName", out var pfp) ? pfp.GetString() : "";
                            var publisher = elem.TryGetProperty("Publisher", out var pp) ? pp.GetString() : "";
                            var version = elem.TryGetProperty("Version", out var vp) ? vp.GetString() : "";
                            var isFramework = elem.TryGetProperty("IsFramework", out var f) && f.GetBoolean();
                            var isResource = elem.TryGetProperty("IsResourcePackage", out var r) && r.GetBoolean();
                            var isBundle = elem.TryGetProperty("IsBundle", out var b) && b.GetBoolean();
                            var isNonRemovable = elem.TryGetProperty("NonRemovable", out var nr) && nr.GetBoolean();
                            var signatureKind = elem.TryGetProperty("SignatureKind", out var s) ? s.ToString() : "";
                            var instLoc = elem.TryGetProperty("InstallLocation", out var ilp) ? (ilp.GetString() ?? "") : "";
                            
                            var dispName = name ?? "";
                            var pubDispName = GetFriendlyPublisher(publisher ?? "");
                            bool isSys = signatureKind == "System" || instLoc.Contains(@"\Windows\SystemApps\", StringComparison.OrdinalIgnoreCase);
                            
                            list.Add(new InstalledPackage
                            {
                                Name = name ?? "",
                                DisplayName = dispName,
                                FullName = fullName ?? "",
                                FamilyName = famName ?? "",
                                Publisher = publisher ?? "",
                                PublisherDisplayName = pubDispName,
                                Version = version ?? "",
                                IsFramework = isFramework,
                                IsResource = isResource,
                                IsSystemComponent = isSys,
                                IsNonRemovable = isNonRemovable || isSys || inboxFullNames.Contains(fullName ?? ""),
                                IsBundle = isBundle,
                                InstallLocation = instLoc,
                                UserInstalled = true,
                                IsInstalledForActiveUser = true,
                                IsStagedOnly = false,
                                LifecycleState = PackageLifecycleState.CurrentUserRegistered | PackageLifecycleState.Staged
                            });
                        }
                    }
                    else if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        var elem = doc.RootElement;
                        var name = elem.TryGetProperty("Name", out var np) ? np.GetString() : "";
                        var fullName = elem.TryGetProperty("PackageFullName", out var fnp) ? fnp.GetString() : "";
                        var famName = elem.TryGetProperty("PackageFamilyName", out var pfp) ? pfp.GetString() : "";
                        var publisher = elem.TryGetProperty("Publisher", out var pp) ? pp.GetString() : "";
                        var version = elem.TryGetProperty("Version", out var vp) ? vp.GetString() : "";
                        var isFramework = elem.TryGetProperty("IsFramework", out var f) && f.GetBoolean();
                        var isResource = elem.TryGetProperty("IsResourcePackage", out var r) && r.GetBoolean();
                        var isBundle = elem.TryGetProperty("IsBundle", out var b) && b.GetBoolean();
                        var isNonRemovable = elem.TryGetProperty("NonRemovable", out var nr) && nr.GetBoolean();
                        var signatureKind = elem.TryGetProperty("SignatureKind", out var s) ? s.ToString() : "";
                        var instLoc = elem.TryGetProperty("InstallLocation", out var ilp) ? (ilp.GetString() ?? "") : "";
                        
                        var dispName = name ?? "";
                        var pubDispName = GetFriendlyPublisher(publisher ?? "");
                        bool isSys = signatureKind == "System" || instLoc.Contains(@"\Windows\SystemApps\", StringComparison.OrdinalIgnoreCase);
                        
                        list.Add(new InstalledPackage
                        {
                            Name = name ?? "",
                            DisplayName = dispName,
                            FullName = fullName ?? "",
                            FamilyName = famName ?? "",
                            Publisher = publisher ?? "",
                            PublisherDisplayName = pubDispName,
                            Version = version ?? "",
                            IsFramework = isFramework,
                            IsResource = isResource,
                            IsSystemComponent = isSys,
                            IsNonRemovable = isNonRemovable || isSys || inboxFullNames.Contains(fullName ?? ""),
                            IsBundle = isBundle,
                            InstallLocation = instLoc,
                            UserInstalled = true,
                            IsInstalledForActiveUser = true,
                            IsStagedOnly = false,
                            LifecycleState = PackageLifecycleState.CurrentUserRegistered | PackageLifecycleState.Staged
                        });
                    }
                }
            }
            catch { }
        }

        lock (_cacheLock)
        {
            _cachedPackages = list;
            _lastPackageScan = DateTime.UtcNow;
        }
        return new List<InstalledPackage>(list);
    }

    private string GetFriendlyPublisher(string rawPublisher)
    {
        if (string.IsNullOrWhiteSpace(rawPublisher)) return string.Empty;
        
        var parts = rawPublisher.Split(',');
        foreach (var part in parts)
        {
            var p = part.Trim();
            if (p.StartsWith("O=")) return p.Substring(2);
        }
        foreach (var part in parts)
        {
            var p = part.Trim();
            if (p.StartsWith("CN=")) return p.Substring(3);
        }
        return rawPublisher;
    }

    public InstalledPackage? GetPackage(string name)
    {
        return GetPackage(name, activeUserOnly: true);
    }

    public InstalledPackage? GetPackage(string name, bool activeUserOnly)
    {
        var packages = GetInstalledPackages();
        return packages.FirstOrDefault(p => 
            (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || 
             p.FullName.Equals(name, StringComparison.OrdinalIgnoreCase) || 
             p.FamilyName.Equals(name, StringComparison.OrdinalIgnoreCase)) &&
            (!activeUserOnly || p.IsInstalledForActiveUser));
    }

    public PackageStateEvaluation EvaluatePackageState(string name)
    {
        var eval = new PackageStateEvaluation { PackageName = name };
        var activeUser = InteractiveUserResolver.ResolveActiveUser();

        string activeSid = activeUser.IsAvailable ? (activeUser.UserSid ?? string.Empty) : string.Empty;

        try
        {
            // 1. Check active user registration
            if (!string.IsNullOrEmpty(activeSid))
            {
                var pm = new PackageManager();
                var userPkgs = pm.FindPackagesForUser(activeSid);
                var match = userPkgs.FirstOrDefault(p =>
                    p.Id.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                    p.Id.FullName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                    p.Id.FamilyName.Equals(name, StringComparison.OrdinalIgnoreCase));

                if (match != null)
                {
                    eval.FullPackageName = match.Id.FullName;
                    eval.LifecycleState |= PackageLifecycleState.CurrentUserRegistered;
                    eval.RegisteredUsers.Add(activeUser.UserName ?? activeSid);
                    eval.IsProtected = match.IsFramework || match.SignatureKind == Windows.ApplicationModel.PackageSignatureKind.System;
                    if (eval.IsProtected)
                    {
                        eval.LifecycleState |= PackageLifecycleState.ProtectedSystemManaged;
                        eval.ProtectionReason = match.IsFramework ? "Windows Shared Framework Component" : "Windows Operating System Core Component";
                    }
                }
                else
                {
                    eval.LifecycleState |= PackageLifecycleState.RemovedForCurrentUser;
                }
            }
            else
            {
                eval.DiagnosticEvidence = "No unambiguous interactive console user resolved.";
            }

            // 2. Query all-users staging & registrations
            var allUsersPkg = GetInstalledPackages().FirstOrDefault(p =>
                p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                p.FullName.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                p.FamilyName.Equals(name, StringComparison.OrdinalIgnoreCase));

            if (allUsersPkg != null)
            {
                if (string.IsNullOrEmpty(eval.FullPackageName))
                    eval.FullPackageName = allUsersPkg.FullName;

                eval.IsStagedInRepository = true;
                eval.LifecycleState |= PackageLifecycleState.Staged;

                if (allUsersPkg.IsFramework || allUsersPkg.IsSystemComponent)
                {
                    eval.IsProtected = true;
                    eval.LifecycleState |= PackageLifecycleState.ProtectedSystemManaged;
                    eval.ProtectionReason = allUsersPkg.IsFramework ? "Windows Shared Framework Component" : "Windows Operating System Core Component";
                }
            }

            // 3. Check provisioned package status via PowerShell
            try
            {
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"(Get-AppxProvisionedPackage -Online | Where-Object {{ $_.DisplayName -eq '{name}' -or $_.PackageName -like '*{name}*' }}).PackageName\"",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc != null)
                {
                    string provOut = proc.StandardOutput.ReadToEnd().Trim();
                    proc.WaitForExit(4000);
                    if (!string.IsNullOrWhiteSpace(provOut))
                    {
                        eval.IsProvisioned = true;
                        eval.LifecycleState |= PackageLifecycleState.Provisioned;
                    }
                }
            }
            catch { }

            if (!eval.LifecycleState.HasFlag(PackageLifecycleState.CurrentUserRegistered) && !eval.LifecycleState.HasFlag(PackageLifecycleState.OtherUserRegistered))
            {
                eval.LifecycleState |= PackageLifecycleState.RemovedForAllUsers;
            }
        }
        catch (Exception ex)
        {
            eval.DiagnosticEvidence = $"Package evaluation exception: {ex.Message}";
        }

        return eval;
    }

    public bool RemovePackage(string fullName, bool allUsers)
    {
        return RemovePackageDetailed(fullName, allUsers).VerifiedRemoved;
    }

    public PackageRemovalResult RemovePackageDetailed(string fullName, bool allUsers)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return new PackageRemovalResult(false, false, "Package full name was empty.", null, "PackageManager");
        }

        bool isSystem = false;
        string execIdentity = Environment.UserName;
        try
        {
            using var curId = WindowsIdentity.GetCurrent();
            isSystem = curId.IsSystem;
            if (!string.IsNullOrWhiteSpace(curId.Name)) execIdentity = curId.Name;
        }
        catch { }

        var activeSid = GetActiveUserSid();
        string? lastError = null;
        string? nativeCode = null;
        string escapedFullName = fullName.Replace("'", "''");

        // When running in Session 0 (LocalSystem) for a per-user package, WinRT RemovePackageAsync(fullName)
        // targets LocalSystem's SID (S-1-5-18) instead of the interactive user. Fail closed if no active SID.
        if (isSystem && !allUsers && string.IsNullOrWhiteSpace(activeSid))
        {
            return new PackageRemovalResult(
                Success: false,
                VerifiedRemoved: false,
                ErrorMessage: $"Cannot remove per-user package '{fullName}' from Session 0 ({execIdentity}): no active interactive user session SID.",
                NativeErrorCode: "0x80073CF1",
                ExecutionMethod: "Session0UserResolver",
                TargetSid: null,
                ExecutionIdentity: execIdentity);
        }

        // 1. Try WinRT PackageManager when context matches (allUsers OR non-SYSTEM direct user execution)
        if (!isSystem || allUsers)
        {
            try
            {
                var deployTask = Task.Run(() =>
                {
                    var pm = new PackageManager();
                    var op = allUsers
                        ? pm.RemovePackageAsync(fullName, RemovalOptions.RemoveForAllUsers)
                        : pm.RemovePackageAsync(fullName);
                    return op.GetAwaiter().GetResult();
                });

                if (deployTask.Wait(TimeSpan.FromSeconds(15)))
                {
                    var depResult = deployTask.Result;
                    if (depResult != null && depResult.ExtendedErrorCode == null && string.IsNullOrWhiteSpace(depResult.ErrorText))
                    {
                        InvalidateCache();
                        var refreshedPkg = GetInstalledPackages(forceRefresh: true).FirstOrDefault(p =>
                            p.FullName.Equals(fullName, StringComparison.OrdinalIgnoreCase) &&
                            (allUsers || p.IsInstalledForActiveUser));
                        if (refreshedPkg == null)
                        {
                            return new PackageRemovalResult(
                                true,
                                true,
                                string.Empty,
                                null,
                                "WinRT PackageManager.RemovePackageAsync",
                                allUsers ? "AllUsers" : activeSid,
                                execIdentity);
                        }
                        if (refreshedPkg.IsPendingRemoval)
                        {
                            return new PackageRemovalResult(
                                true,
                                false,
                                "Package removal queued by Windows (Installed / pending removal); restart or sign out to complete cleanup.",
                                "PENDING_REBOOT",
                                "WinRT PackageManager.RemovePackageAsync",
                                allUsers ? "AllUsers" : activeSid,
                                execIdentity,
                                PendingReboot: true);
                        }
                        lastError = "WinRT deployment finished without exception, but package remained registered on fresh readback.";
                    }
                    else
                    {
                        int hr = depResult?.ExtendedErrorCode?.HResult ?? unchecked((int)0x80073CFA);
                        nativeCode = $"0x{hr:X8}";
                        lastError = string.IsNullOrWhiteSpace(depResult?.ErrorText)
                            ? (depResult?.ExtendedErrorCode?.Message ?? $"WinRT deployment error ({nativeCode})")
                            : $"{depResult.ErrorText.Trim()} ({nativeCode})";
                    }
                }
                else
                {
                    lastError = "WinRT PackageManager.RemovePackageAsync timed out after 15 seconds.";
                }
            }
            catch (Exception ex)
            {
                Exception inner = ex is AggregateException ae && ae.InnerException != null ? ae.InnerException : ex;
                nativeCode = $"0x{inner.HResult:X8}";
                lastError = $"{inner.Message} ({nativeCode})";
            }
        }

        // 2. Targeted PowerShell execution (and fallback when WinRT fails) WITHOUT masking real deployment errors
        try
        {
            string psBody;
            if (allUsers)
            {
                string pkgNamePrefix = fullName.Split('_')[0].Replace("'", "''");
                psBody = $"try {{ $pkg = Get-AppxPackage -AllUsers -ErrorAction Stop | Where-Object {{ $_.PackageFullName -eq '{escapedFullName}' }}; " +
                         $"if ($pkg) {{ $pkg | Remove-AppxPackage -AllUsers -ErrorAction Stop }}; " +
                         $"$prov = Get-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue | Where-Object {{ $_.PackageName -eq '{escapedFullName}' -or $_.DisplayName -eq '{pkgNamePrefix}' }}; " +
                         $"if ($prov) {{ $prov | Remove-AppxProvisionedPackage -Online -ErrorAction Stop | Out-Null }} }} " +
                         $"catch {{ [Console]::Error.WriteLine($_.Exception.Message); exit 1 }}";
            }
            else if (!string.IsNullOrEmpty(activeSid))
            {
                string escapedSid = activeSid.Replace("'", "''");
                psBody = $"try {{ $pkg = Get-AppxPackage -User '{escapedSid}' -ErrorAction Stop | Where-Object {{ $_.PackageFullName -eq '{escapedFullName}' }}; " +
                         $"if ($pkg) {{ $pkg | Remove-AppxPackage -User '{escapedSid}' -ErrorAction Stop }} }} " +
                         $"catch {{ [Console]::Error.WriteLine($_.Exception.Message); exit 1 }}";
            }
            else
            {
                psBody = $"try {{ Remove-AppxPackage -Package '{escapedFullName}' -ErrorAction Stop }} " +
                         $"catch {{ [Console]::Error.WriteLine($_.Exception.Message); exit 1 }}";
            }

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{psBody}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc != null)
            {
                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();
                if (proc.WaitForExit(18000))
                {
                    Task.WaitAll(new Task[] { outTask, errTask }, 1500);
                    string errText = (errTask.IsCompletedSuccessfully ? errTask.Result : string.Empty).Trim();
                    InvalidateCache();

                    if (proc.ExitCode == 0 && string.IsNullOrWhiteSpace(errText))
                    {
                        var refreshedPkg = GetInstalledPackages(forceRefresh: true).FirstOrDefault(p =>
                            p.FullName.Equals(fullName, StringComparison.OrdinalIgnoreCase) &&
                            (allUsers || p.IsInstalledForActiveUser));
                        if (refreshedPkg == null)
                        {
                            return new PackageRemovalResult(
                                true,
                                true,
                                string.Empty,
                                null,
                                allUsers ? "PowerShell Remove-AppxPackage (-AllUsers)" : $"PowerShell Remove-AppxPackage (-User {activeSid ?? "Current"})",
                                allUsers ? "AllUsers" : activeSid,
                                execIdentity);
                        }
                        if (refreshedPkg.IsPendingRemoval)
                        {
                            return new PackageRemovalResult(
                                true,
                                false,
                                "Package removal queued by Windows (Installed / pending removal); restart or sign out to complete cleanup.",
                                "PENDING_REBOOT",
                                allUsers ? "PowerShell Remove-AppxPackage (-AllUsers)" : $"PowerShell Remove-AppxPackage (-User {activeSid ?? "Current"})",
                                allUsers ? "AllUsers" : activeSid,
                                execIdentity,
                                PendingReboot: true);
                        }
                        lastError = "PowerShell completed with exit code 0, but package remained registered on fresh readback.";
                    }
                    else
                    {
                        var hrMatch = Regex.Match(errText, @"0x[0-9A-Fa-f]{8}");
                        if (hrMatch.Success) nativeCode = hrMatch.Value.ToUpperInvariant();
                        else nativeCode ??= $"0x{proc.ExitCode:X8}";
                        lastError = !string.IsNullOrWhiteSpace(errText) ? errText : $"PowerShell exited with code {proc.ExitCode}.";
                    }
                }
                else
                {
                    try { proc.Kill(true); } catch { }
                    lastError = "PowerShell Remove-AppxPackage timed out after 18 seconds.";
                }
            }
        }
        catch (Exception ex)
        {
            nativeCode ??= $"0x{ex.HResult:X8}";
            lastError = string.IsNullOrWhiteSpace(lastError) ? ex.Message : $"{lastError}; PS fallback: {ex.Message}";
        }

        return new PackageRemovalResult(
            Success: false,
            VerifiedRemoved: false,
            ErrorMessage: string.IsNullOrWhiteSpace(lastError) ? $"Failed to remove package '{fullName}'." : lastError,
            NativeErrorCode: nativeCode,
            ExecutionMethod: "WinRT / PowerShell PackageManager",
            TargetSid: allUsers ? "AllUsers" : activeSid,
            ExecutionIdentity: execIdentity);
    }

    private sealed record PsAppxMeta(bool NonRemovable, string SignatureKind, bool IsFramework, bool IsResource);

    private static (Dictionary<string, PsAppxMeta> Meta, HashSet<string> Provisioned) LoadAppxMetadataEnrichment(string? activeSid)
    {
        var metaMap = new Dictionary<string, PsAppxMeta>(StringComparer.OrdinalIgnoreCase);
        var provSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows()) return (metaMap, provSet);

        try
        {
            string pkgQuery = !string.IsNullOrEmpty(activeSid)
                ? $"Get-AppxPackage -User '{activeSid.Replace("'", "''")}' -ErrorAction SilentlyContinue"
                : "Get-AppxPackage -ErrorAction SilentlyContinue";
            string psScript =
                $"$p = @({pkgQuery} | Select-Object PackageFullName,NonRemovable,SignatureKind,IsFramework,IsResourcePackage); " +
                "$r = @(); try { $r = @(Get-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue | ForEach-Object { $_.PackageName }) } catch { $r = @() }; " +
                "@{ p = $p; r = $r } | ConvertTo-Json -Depth 3 -Compress";

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -Command \"{psScript}\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc != null)
            {
                var outTask = proc.StandardOutput.ReadToEndAsync();
                if (proc.WaitForExit(8000))
                {
                    outTask.Wait(1500);
                    string json = (outTask.IsCompletedSuccessfully ? outTask.Result : string.Empty).Trim();
                    if (!string.IsNullOrWhiteSpace(json))
                    {
                        using var doc = JsonDocument.Parse(json);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("p", out var pArr) && pArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in pArr.EnumerateArray())
                            {
                                string? fn = el.TryGetProperty("PackageFullName", out var fnEl) ? fnEl.GetString() : null;
                                if (string.IsNullOrWhiteSpace(fn)) continue;
                                bool nonRem = el.TryGetProperty("NonRemovable", out var nrEl) && nrEl.ValueKind == JsonValueKind.True;
                                string sig = el.TryGetProperty("SignatureKind", out var sigEl) ? (sigEl.ToString() ?? "") : "";
                                bool isFw = el.TryGetProperty("IsFramework", out var fwEl) && fwEl.ValueKind == JsonValueKind.True;
                                bool isRes = el.TryGetProperty("IsResourcePackage", out var resEl) && resEl.ValueKind == JsonValueKind.True;
                                metaMap[fn] = new PsAppxMeta(nonRem, sig, isFw, isRes);
                            }
                        }
                        if (root.TryGetProperty("r", out var rArr) && rArr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in rArr.EnumerateArray())
                            {
                                string? pn = el.GetString();
                                if (!string.IsNullOrWhiteSpace(pn)) provSet.Add(pn);
                            }
                        }
                    }
                }
                else
                {
                    try { proc.Kill(true); } catch { }
                }
            }
        }
        catch { }

        return (metaMap, provSet);
    }

    private static HashSet<string> LoadEndOfLifePackageFullNames(string? activeSid)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows()) return set;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var eolRoot = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\EndOfLife", false);
            if (eolRoot == null) return set;

            foreach (var sidSub in eolRoot.GetSubKeyNames())
            {
                if (!string.IsNullOrEmpty(activeSid) && !sidSub.Equals(activeSid, StringComparison.OrdinalIgnoreCase))
                    continue;
                using var sidKey = eolRoot.OpenSubKey(sidSub, false);
                if (sidKey == null) continue;
                foreach (var pkgFull in sidKey.GetSubKeyNames())
                {
                    if (!string.IsNullOrWhiteSpace(pkgFull)) set.Add(pkgFull);
                }
            }
        }
        catch { }
        return set;
    }

    private static HashSet<string> LoadInboxPackageFullNames()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!OperatingSystem.IsWindows()) return set;
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var inbox = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\InboxApplications", false);
            if (inbox != null)
            {
                foreach (var name in inbox.GetSubKeyNames())
                {
                    if (!string.IsNullOrWhiteSpace(name))
                    {
                        set.Add(name);
                        int us = name.IndexOf('_');
                        int lastUs = name.LastIndexOf('_');
                        if (us > 0 && lastUs > us)
                        {
                            // Store PackageFamilyName as well (Name_PublisherId)
                            set.Add($"{name[..us]}_{name[(lastUs + 1)..]}");
                        }
                    }
                }
            }
        }
        catch { }
        return set;
    }

    public bool RestorePackage(string familyName)
    {
        return false;
    }
}
