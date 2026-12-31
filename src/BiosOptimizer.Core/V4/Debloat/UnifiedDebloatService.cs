#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Debloat;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Debloat
{
    /// <summary>
    /// Adaptive Debloat catalog scanner and verified execution service.
    /// Discovers genuinely installed AppX packages, OneDrive, Xbox Game Bar, Windows Update controls,
    /// and Debloat-owned privacy/telemetry policies; executes strictly ELIGIBLE targets via authoritative coordinators
    /// with BackupManager snapshots, Rollback transactions, and independent OS verification.
    /// </summary>
    public sealed class UnifiedDebloatService
    {
        private readonly IUniversalEligibilityEngine _universalEngine;
        private readonly InstalledApplicationsService _appsService;

        public UnifiedDebloatService(
            IUniversalEligibilityEngine universalEngine,
            InstalledApplicationsService appsService)
        {
            _universalEngine = universalEngine;
            _appsService = appsService;
        }

        public UnifiedDebloatCatalogResponse GetUnifiedCatalog()
            => GetUnifiedCatalog(clearTransientFailures: false);

        public UnifiedDebloatCatalogResponse RefreshAndGetUnifiedCatalog()
            => GetUnifiedCatalog(clearTransientFailures: true);

        public UnifiedDebloatCatalogResponse GetUnifiedCatalog(bool clearTransientFailures)
        {
            _ = clearTransientFailures;
            var os = _appsService.GetOsInfo();
            var blockedIds = new HashSet<string>(DebloatBlocklistStore.LoadBlockedIds(), StringComparer.OrdinalIgnoreCase);
            var (profile, devCtx) = AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: clearTransientFailures);
            bool isLaptop = profile.Hardware.Platform.IsLaptop.IsDetected && profile.Hardware.Platform.IsLaptop.Value;

            var items = new List<UnifiedDebloatItemDto>();
            var providerErrors = new List<string>();
            var seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 1. Live AppX / MSIX Bloatware Packages via DebloatEngine -> DebloatPackageCoordinator
            try
            {
                var packages = DebloatEngine.Instance.DiscoverInstalledPackagesAsync().GetAwaiter().GetResult();
                foreach (var pkg in packages)
                {
                    string targetId = string.IsNullOrWhiteSpace(pkg.PackageName) ? pkg.FullPackageName : pkg.PackageName;
                    if (!seenTargets.Add("APPX:" + targetId))
                        continue;

                    string eligState;
                    string reason;
                    if (pkg.IsProtectedByPolicy || blockedIds.Contains(targetId) || blockedIds.Contains(pkg.FullPackageName))
                    {
                        eligState = "PROTECTED";
                        reason = string.IsNullOrWhiteSpace(pkg.ProtectionReason) ? "Protected by safety policy or user blocklist." : pkg.ProtectionReason;
                    }
                    else if (!pkg.IsInstalled && !pkg.IsProvisioned)
                    {
                        eligState = "ALREADY_OPTIMIZED";
                        reason = "Package is not installed on this device.";
                    }
                    else if (pkg.RequiresAdminForProvisioned && !devCtx.IsElevated)
                    {
                        eligState = "BLOCKED";
                        reason = "Administrator elevation required to deprovision system-wide AppX package.";
                    }
                    else if (pkg.IsEligible)
                    {
                        eligState = "ELIGIBLE";
                        reason = "Installed removable AppX package eligible for clean debloat.";
                    }
                    else
                    {
                        eligState = "NOT_APPLICABLE";
                        reason = string.IsNullOrWhiteSpace(pkg.ProtectionReason) ? pkg.EligibilityStatus : pkg.ProtectionReason;
                    }

                    items.Add(new UnifiedDebloatItemDto
                    {
                        Id = $"debloat.appx.{targetId.ToLowerInvariant()}",
                        Name = string.IsNullOrWhiteSpace(pkg.DisplayName) ? targetId : pkg.DisplayName,
                        Category = "Bloatware Apps",
                        ToolboxGroup = "BLOATWARE",
                        Description = $"{pkg.Publisher} ({pkg.Version}) — Scope: {pkg.TargetScope}",
                        Risk = "Low",
                        Target = pkg.FullPackageName.Length > 0 ? pkg.FullPackageName : targetId,
                        Action = "RemoveAppxPackage",
                        CurrentValue = pkg.IsInstalled ? "Installed" : "Not Installed",
                        TargetValue = "Removed",
                        DesiredState = "Removed",
                        CurrentLiveState = pkg.IsInstalled ? "Installed" : "Absent",
                        EligibilityState = eligState,
                        Reason = reason,
                        RequiresAdmin = pkg.RequiresAdminForProvisioned
                    });
                }
            }
            catch (Exception ex)
            {
                providerErrors.Add($"AppX scan unavailable: {ex.Message}");
            }

            // 2. Microsoft OneDrive Safe Removal
            try
            {
                var (isInstalled, exePath, isRunning, localFilesExist) = DebloatEngine.Instance.QueryOneDriveStatus();
                bool blocked = blockedIds.Contains("debloat.onedrive") || blockedIds.Contains("OneDrive");
                items.Add(new UnifiedDebloatItemDto
                {
                    Id = "debloat.onedrive",
                    Name = "Microsoft OneDrive Sync Client",
                    Category = "Bloatware Apps",
                    ToolboxGroup = "BLOATWARE",
                    Description = localFilesExist
                        ? "Removes OneDrive application client while preserving your local OneDrive folder files."
                        : "Cleanly uninstalls the Microsoft OneDrive sync client.",
                    Risk = "Medium",
                    Target = string.IsNullOrWhiteSpace(exePath) ? "OneDrive.exe" : exePath,
                    Action = "UninstallOneDrive",
                    CurrentValue = isInstalled ? (isRunning ? "Running" : "Installed") : "Not Installed",
                    TargetValue = "Removed",
                    DesiredState = "Removed",
                    CurrentLiveState = isInstalled ? "Installed" : "Absent",
                    EligibilityState = blocked ? "PROTECTED" : (isInstalled ? "ELIGIBLE" : "ALREADY_OPTIMIZED"),
                    Reason = blocked
                        ? "Protected by user exclusion blocklist."
                        : (isInstalled ? "OneDrive client detected and eligible for safe uninstall." : "OneDrive is not installed."),
                    RequiresAdmin = true
                });
            }
            catch (Exception ex)
            {
                providerErrors.Add($"OneDrive probe failed: {ex.Message}");
            }

            // 3. Xbox Game Bar / GameDVR Suppression
            try
            {
                bool dvrDisabled = RemoveAppxPackageHandler.IsGameDvrDisabled();
                bool blocked = blockedIds.Contains("debloat.xbox_gamebar");
                items.Add(new UnifiedDebloatItemDto
                {
                    Id = "debloat.xbox_gamebar",
                    Name = "Xbox Game Bar & Background DVR Overlay",
                    Category = "Gaming & Overlays",
                    ToolboxGroup = "WINDOWS UI",
                    Description = "Disables background GameDVR capture & overlay hooks while leaving system Xbox Identity dependencies intact.",
                    Risk = "Low",
                    Target = @"HKCU\System\GameConfigStore\GameDVR_Enabled",
                    Action = "DisableGameBar",
                    CurrentValue = dvrDisabled ? "Disabled" : "Enabled",
                    TargetValue = "Disabled",
                    DesiredState = "Disabled",
                    CurrentLiveState = dvrDisabled ? "Disabled" : "Enabled",
                    EligibilityState = blocked ? "PROTECTED" : (dvrDisabled ? "ALREADY_OPTIMIZED" : "ELIGIBLE"),
                    Reason = blocked
                        ? "Protected by user exclusion blocklist."
                        : (dvrDisabled ? "GameDVR capture is already disabled." : "Background GameDVR overlay is active and eligible."),
                    RequiresAdmin = false
                });
            }
            catch (Exception ex)
            {
                providerErrors.Add($"GameBar probe failed: {ex.Message}");
            }

            // 4. Adaptive Debloat-Owned Windows Privacy, UI & Telemetry Policies (Build & Elevation Gated)
            bool ucpdWidgetsProtected = UniversalDeviceEligibilityProbe.IsUcpdWidgetsPolicyProtected();
            AddRegistryPolicyItem(
                items,
                blockedIds,
                id: "debloat.feature.widgets_lockscreen_disable",
                name: "Disable Taskbar & Lock Screen Widgets Feed",
                toolboxGroup: "WINDOWS UI",
                description: "Sets AllowNewsAndInterests=0 policy to stop WebView widgets background fetches.",
                hive: RegistryHive.LocalMachine,
                subKey: @"SOFTWARE\Policies\Microsoft\Dsh",
                valueName: "AllowNewsAndInterests",
                targetDword: 0,
                isOsApplicable: os.BuildNumber >= 22000,
                notApplicableReason: "Widgets feed policy applies to Windows 11 builds (22000+).",
                isElevated: devCtx.IsElevated,
                isKernelProtected: ucpdWidgetsProtected,
                kernelProtectedReason: "Blocked by active Windows kernel driver UCPD.sys (UCPDWIDGETS) protecting HKLM\\SOFTWARE\\Policies\\Microsoft\\Dsh\\AllowNewsAndInterests.");

            AddRegistryPolicyItem(
                items,
                blockedIds,
                id: "debloat.ui.start_phone_link_disable",
                name: "Disable Start Menu Phone Link Companion",
                toolboxGroup: "WINDOWS UI",
                description: "Hides the Start Menu Phone Link companion panel without uninstalling Phone Link for mobile users.",
                hive: RegistryHive.CurrentUser,
                subKey: @"Software\Microsoft\Windows\CurrentVersion\Start\Companions\Microsoft.YourPhone_8wekyb3d8bbwe",
                valueName: "IsEnabled",
                targetDword: 0,
                isOsApplicable: os.BuildNumber >= 22000 && !isLaptop,
                notApplicableReason: isLaptop ? "Preserved by default on laptops/portable companions." : "Applies to Windows 11 Start companions.",
                isElevated: true);

            AddRegistryPolicyItem(
                items,
                blockedIds,
                id: "debloat.privacy.subscribed_content_settings_ads",
                name: "Disable Settings App Suggested Content Promos",
                toolboxGroup: "PRIVACY",
                description: "Stops Windows Settings from pulling sponsored recommendations.",
                hive: RegistryHive.CurrentUser,
                subKey: @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager",
                valueName: "SubscribedContent-353694Enabled",
                targetDword: 0,
                isOsApplicable: true,
                notApplicableReason: string.Empty,
                isElevated: true);

            AddRegistryPolicyItem(
                items,
                blockedIds,
                id: "debloat.privacy.subscribed_content_start_promo",
                name: "Disable Start Menu Suggested Content Promos",
                toolboxGroup: "PRIVACY",
                description: "Prevents promotional Microsoft Store app suggestions in the Start menu.",
                hive: RegistryHive.CurrentUser,
                subKey: @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager",
                valueName: "SubscribedContent-353696Enabled",
                targetDword: 0,
                isOsApplicable: true,
                notApplicableReason: string.Empty,
                isElevated: true);

            bool braveInstalled = IsAnyFilePresent(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BraveSoftware", "Brave-Browser", "Application", "brave.exe"));
            AddRegistryPolicyItem(
                items,
                blockedIds,
                id: "debloat.browser.brave_background",
                name: "Disable Brave Browser Background Mode",
                toolboxGroup: "PRIVACY",
                description: "Prevents Brave from running background apps after the browser window closes.",
                hive: RegistryHive.LocalMachine,
                subKey: @"SOFTWARE\Policies\BraveSoftware\Brave",
                valueName: "BackgroundModeEnabled",
                targetDword: 0,
                isOsApplicable: braveInstalled,
                notApplicableReason: "Brave Browser is not installed on this device.",
                isElevated: devCtx.IsElevated);

            bool firefoxInstalled = IsAnyFilePresent(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Mozilla Firefox", "firefox.exe"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Mozilla Firefox", "firefox.exe"));
            AddRegistryPolicyItem(
                items,
                blockedIds,
                id: "debloat.browser.firefox_bg_update",
                name: "Disable Firefox Background App Update",
                toolboxGroup: "PRIVACY",
                description: "Stops Firefox background update checks while Firefox is closed (foreground updates remain available).",
                hive: RegistryHive.LocalMachine,
                subKey: @"SOFTWARE\Policies\Mozilla\Firefox",
                valueName: "BackgroundAppUpdate",
                targetDword: 0,
                isOsApplicable: firefoxInstalled,
                notApplicableReason: "Mozilla Firefox is not installed on this device.",
                isElevated: devCtx.IsElevated);

            // 5. Persistent Windows Update Control (Explicit confirmation required, high risk)
            var wuStatus = WindowsUpdateControlCoordinator.GetDebloatStatus();
            items.Add(new UnifiedDebloatItemDto
            {
                Id = WindowsUpdateControlCoordinator.CandidateId,
                Name = "Windows Update Persistent Suppression (High Risk)",
                Category = "Advanced System Controls",
                ToolboxGroup = "ADVANCED",
                Description = "Optionally pauses automatic Windows Update checks & Delivery Optimization background traffic. Requires explicit confirmation.",
                Risk = "High",
                Target = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU\NoAutoUpdate",
                Action = "WindowsUpdateControl",
                CurrentValue = wuStatus.IsDisabled ? "Suppressed" : wuStatus.LiveStatus,
                TargetValue = "Disabled",
                DesiredState = "Disabled",
                CurrentLiveState = wuStatus.LiveStatus,
                EligibilityState = blockedIds.Contains(WindowsUpdateControlCoordinator.CandidateId)
                    ? "PROTECTED"
                    : (!wuStatus.IsSupported ? "UNSUPPORTED" : (wuStatus.IsDisabled ? "ALREADY_OPTIMIZED" : (devCtx.IsElevated ? "ELIGIBLE" : "BLOCKED"))),
                Reason = wuStatus.StatusReason,
                RequiresAdmin = true
            });

            var response = new UnifiedDebloatCatalogResponse
            {
                Success = true,
                Message = $"Discovered {items.Count} adaptive Debloat items ({items.Count(i => i.EligibilityState == "ELIGIBLE")} eligible, {items.Count(i => i.EligibilityState == "ALREADY_OPTIMIZED")} already optimal).",
                OsInfo = os,
                Items = items,
                TotalCatalogCount = items.Count,
                EligibleCount = items.Count(i => i.EligibilityState == "ELIGIBLE"),
                AlreadyOptimizedCount = items.Count(i => i.EligibilityState == "ALREADY_OPTIMIZED"),
                UnsupportedCount = items.Count(i => i.EligibilityState is "UNSUPPORTED" or "NOT_APPLICABLE"),
                IneligibleCount = items.Count(i => i.EligibilityState == "INELIGIBLE"),
                BlockedCount = items.Count(i => i.EligibilityState is "PROTECTED" or "BLOCKED"),
                PartialFailure = providerErrors.Count > 0,
                FailedScanCount = providerErrors.Count,
                ProviderErrors = providerErrors,
                ScannedAtUtc = DateTime.UtcNow,
                WindowsUpdateStatus = wuStatus
            };
            return response;
        }

        public async Task<UnifiedDebloatExecuteResponse> ExecuteUnifiedAsync(
            UnifiedDebloatExecuteRequest? request,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            request ??= new UnifiedDebloatExecuteRequest();
            var freshCatalog = GetUnifiedCatalog(clearTransientFailures: request.RefreshFailedEligibility);
            var selectedSet = new HashSet<string>(request.SelectedItemIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);

            var response = new UnifiedDebloatExecuteResponse
            {
                RequestedCount = selectedSet.Count,
                SelectedCount = selectedSet.Count
            };

            if (selectedSet.Count == 0 && !request.IncludeWindowsUpdateDisable)
            {
                response.Success = true;
                response.Status = SharedAggregateStates.NoEligibleOperations;
                response.AggregateState = SharedAggregateStates.NoEligibleOperations;
                response.Message = "No Debloat operations were selected.";
                response.UpdatedCatalog = freshCatalog;
                return response;
            }

            if (request.IncludeWindowsUpdateDisable)
                selectedSet.Add(WindowsUpdateControlCoordinator.CandidateId);

            var appxPackagesToRemove = new List<string>();
            var appxItems = new List<UnifiedDebloatItemDto>();
            var directItems = new List<UnifiedDebloatItemDto>();

            foreach (var item in freshCatalog.Items)
            {
                if (!selectedSet.Contains(item.Id) && !selectedSet.Contains(item.Target))
                    continue;

                if (item.EligibilityState == "ALREADY_OPTIMIZED")
                {
                    response.AlreadyOptimizedCount++;
                    response.Operations.Add(new UnifiedDebloatOpResultDto
                    {
                        Id = item.Id,
                        Title = item.Name,
                        Category = item.Category,
                        Action = item.Action,
                        Outcome = "ALREADY_OPTIMIZED",
                        Succeeded = true,
                        AlreadyOptimized = true,
                        PreviousValue = item.CurrentValue,
                        TargetValue = item.TargetValue,
                        Message = item.Reason,
                        TargetPath = item.Target
                    });
                    continue;
                }

                if (item.EligibilityState != "ELIGIBLE")
                {
                    if (item.EligibilityState is "UNSUPPORTED" or "NOT_APPLICABLE")
                        response.UnsupportedCount++;
                    else if (item.EligibilityState is "PROTECTED" or "BLOCKED")
                        response.BlockedCount++;
                    else
                        response.SkippedCount++;

                    response.Operations.Add(new UnifiedDebloatOpResultDto
                    {
                        Id = item.Id,
                        Title = item.Name,
                        Category = item.Category,
                        Action = item.Action,
                        Outcome = item.EligibilityState is "PROTECTED" or "BLOCKED" ? "BLOCKED" : "SKIPPED",
                        Succeeded = false,
                        Skipped = item.EligibilityState is not ("PROTECTED" or "BLOCKED"),
                        Blocked = item.EligibilityState is "PROTECTED" or "BLOCKED",
                        Unsupported = item.EligibilityState is "UNSUPPORTED" or "NOT_APPLICABLE",
                        PreviousValue = item.CurrentValue,
                        TargetValue = item.TargetValue,
                        Message = item.Reason,
                        TargetPath = item.Target
                    });
                    continue;
                }

                if (item.Action.Equals("RemoveAppxPackage", StringComparison.OrdinalIgnoreCase))
                {
                    appxPackagesToRemove.Add(item.Target);
                    appxItems.Add(item);
                }
                else
                {
                    directItems.Add(item);
                }
            }

            // Execute eligible AppX removals independently per package so a failure in one never contaminates sibling outcomes
            if (appxItems.Count > 0)
            {
                for (int idx = 0; idx < appxItems.Count; idx++)
                {
                    if (ct.IsCancellationRequested) break;
                    var pkgItem = appxItems[idx];
                    progress?.Invoke(20 + (int)(((idx + 1.0) / Math.Max(1, appxItems.Count)) * 25.0), $"Removing {pkgItem.Name}...");
                    var appxRes = await DebloatEngine.Instance.RemoveSelectedPackagesAsync(new[] { pkgItem.Target }, ct).ConfigureAwait(false);
                    response.ExecutedCount++;

                    bool verifiedRemoval = appxRes.Success && !appxRes.PendingReboot && appxRes.PackagesRemoved > 0;
                    if (appxRes.AlreadyOptimized && appxRes.PackagesRemoved == 0 && !appxRes.PendingReboot)
                    {
                        response.AlreadyOptimizedCount++;
                        response.Operations.Add(new UnifiedDebloatOpResultDto
                        {
                            Id = pkgItem.Id,
                            Title = pkgItem.Name,
                            Category = pkgItem.Category,
                            Action = pkgItem.Action,
                            Outcome = "ALREADY_OPTIMIZED",
                            Succeeded = true,
                            AlreadyOptimized = true,
                            PreviousValue = pkgItem.CurrentValue,
                            TargetValue = "Removed",
                            Message = appxRes.Message,
                            TargetPath = pkgItem.Target,
                            ExecutionMethod = "DebloatPackageCoordinator"
                        });
                        continue;
                    }

                    if (appxRes.Success)
                    {
                        response.AppliedCount++;
                        if (verifiedRemoval) response.VerifiedCount++;
                        if (appxRes.PendingReboot) response.RequiresRestartCount++;
                    }
                    else
                    {
                        response.FailedCount++;
                    }

                    response.Operations.Add(new UnifiedDebloatOpResultDto
                    {
                        Id = pkgItem.Id,
                        Title = pkgItem.Name,
                        Category = pkgItem.Category,
                        Action = pkgItem.Action,
                        Outcome = appxRes.Success ? (appxRes.PendingReboot ? "REQUIRES_RESTART" : "APPLIED_AND_VERIFIED") : "FAILED",
                        Succeeded = appxRes.Success,
                        Verified = verifiedRemoval,
                        RequiresRestart = appxRes.PendingReboot,
                        PreviousValue = pkgItem.CurrentValue,
                        TargetValue = "Removed",
                        Message = appxRes.Message,
                        TargetPath = pkgItem.Target,
                        ExecutionMethod = "DebloatPackageCoordinator"
                    });
                }
            }

            int totalDirect = directItems.Count;
            for (int i = 0; i < totalDirect; i++)
            {
                if (ct.IsCancellationRequested) break;
                var item = directItems[i];
                progress?.Invoke(45 + (int)(((i + 1.0) / Math.Max(1, totalDirect)) * 50.0), $"Applying {item.Name}...");
                response.ExecutedCount++;

                var op = await ExecuteSingleDirectItemAsync(item, response.BatchId, request, ct).ConfigureAwait(false);
                response.Operations.Add(op);
                if (op.Succeeded)
                {
                    response.AppliedCount++;
                    if (op.Verified) response.VerifiedCount++;
                    if (op.RequiresRestart) response.RequiresRestartCount++;
                }
                else if (op.Blocked)
                {
                    response.BlockedCount++;
                }
                else
                {
                    response.FailedCount++;
                }
            }

            progress?.Invoke(100, "Verifying updated Debloat catalog...");
            response.UpdatedCatalog = GetUnifiedCatalog(clearTransientFailures: false);
            response.UpdatedWindowsUpdateStatus = response.UpdatedCatalog.WindowsUpdateStatus;

            int unverifiedNonRebootCount = response.Operations.Count(o => o.Succeeded && !o.Verified && !o.RequiresRestart && !o.AlreadyOptimized);
            response.Success = response.FailedCount == 0 && unverifiedNonRebootCount == 0;
            response.AggregateState = SharedAggregateStates.ComputeAggregateState(
                verifiedCount: response.VerifiedCount,
                alreadyOptimalCount: response.AlreadyOptimizedCount,
                failedCount: response.FailedCount,
                requiresRebootCount: response.RequiresRestartCount,
                rejectedCount: response.BlockedCount,
                unverifiedCount: unverifiedNonRebootCount);
            response.Status = response.AggregateState;
            response.Message = $"Debloat completed: {response.VerifiedCount} applied & verified, {response.AlreadyOptimizedCount} already optimal, {response.BlockedCount + response.UnsupportedCount + response.SkippedCount} skipped, {response.FailedCount} failed.";
            return response;
        }

        private static async Task<UnifiedDebloatOpResultDto> ExecuteSingleDirectItemAsync(
            UnifiedDebloatItemDto item,
            string batchId,
            UnifiedDebloatExecuteRequest request,
            CancellationToken ct)
        {
            if (item.Id.Equals("debloat.onedrive", StringComparison.OrdinalIgnoreCase))
            {
                var r = await DebloatEngine.Instance.ExecuteSafeOneDriveRemovalAsync(ct).ConfigureAwait(false);
                return new UnifiedDebloatOpResultDto
                {
                    Id = item.Id,
                    Title = item.Name,
                    Category = item.Category,
                    Action = item.Action,
                    Outcome = r.Success ? (r.PendingReboot ? "REQUIRES_RESTART" : "APPLIED_AND_VERIFIED") : "FAILED",
                    Succeeded = r.Success,
                    Verified = r.Success && !r.PendingReboot,
                    RequiresRestart = r.PendingReboot,
                    PreviousValue = item.CurrentValue,
                    TargetValue = "Removed",
                    Message = r.Message,
                    TargetPath = item.Target,
                    ExecutionMethod = "OneDriveUninstaller"
                };
            }

            if (item.Id.Equals("debloat.xbox_gamebar", StringComparison.OrdinalIgnoreCase))
            {
                var r = await DebloatEngine.Instance.ExecuteSafeXboxGameBarRemovalAsync(ct).ConfigureAwait(false);
                return new UnifiedDebloatOpResultDto
                {
                    Id = item.Id,
                    Title = item.Name,
                    Category = item.Category,
                    Action = item.Action,
                    Outcome = r.Success ? "APPLIED_AND_VERIFIED" : "FAILED",
                    Succeeded = r.Success,
                    Verified = r.Success,
                    PreviousValue = item.CurrentValue,
                    TargetValue = "Disabled",
                    Message = r.Message,
                    TargetPath = item.Target,
                    ExecutionMethod = "DebloatPackageCoordinator"
                };
            }

            if (item.Id.Equals(WindowsUpdateControlCoordinator.CandidateId, StringComparison.OrdinalIgnoreCase))
            {
                if (!request.WindowsUpdateConfirmed)
                {
                    return new UnifiedDebloatOpResultDto
                    {
                        Id = item.Id,
                        Title = item.Name,
                        Category = item.Category,
                        Action = item.Action,
                        Outcome = "BLOCKED",
                        Blocked = true,
                        Message = "Explicit user confirmation required for persistent Windows Update control.",
                        TargetPath = item.Target
                    };
                }

                var wuRes = WindowsUpdateControlCoordinator.ExecuteDebloatDisable(
                    new WindowsUpdateControlRequestDto { Confirmed = true, CallerIsElevated = request.CallerIsElevated, BatchId = batchId },
                    new V4RollbackEngine());
                return new UnifiedDebloatOpResultDto
                {
                    Id = item.Id,
                    Title = item.Name,
                    Category = item.Category,
                    Action = item.Action,
                    Outcome = wuRes.Success ? (wuRes.RequiresRestart ? "REQUIRES_RESTART" : "APPLIED_AND_VERIFIED") : "FAILED",
                    Succeeded = wuRes.Success,
                    Verified = wuRes.Verified,
                    RequiresRestart = wuRes.RequiresRestart,
                    Message = wuRes.Message,
                    TargetPath = item.Target,
                    ExecutionMethod = "WindowsUpdateControlCoordinator"
                };
            }

            // Standard Debloat-owned registry policy write + live readback verification + backup
            if (TrySplitRegistryTarget(item.Target, out var hive, out string subKey, out string valName) &&
                int.TryParse(item.TargetValue, out int targetVal))
            {
                if (item.Id.Equals("debloat.feature.widgets_lockscreen_disable", StringComparison.OrdinalIgnoreCase) &&
                    UniversalDeviceEligibilityProbe.IsUcpdWidgetsPolicyProtected())
                {
                    return new UnifiedDebloatOpResultDto
                    {
                        Id = item.Id,
                        Title = item.Name,
                        Category = item.Category,
                        Action = item.Action,
                        Outcome = "BLOCKED",
                        Blocked = true,
                        Message = "Blocked by active Windows kernel driver UCPD.sys (UCPDWIDGETS) protecting AllowNewsAndInterests.",
                        TargetPath = item.Target
                    };
                }
                try
                {
                    object? prev;
                    if (hive == RegistryHive.CurrentUser)
                    {
                        using var kRead = Session0RegistryHelper.OpenCurrentUserSubKey(subKey, writable: false, out _, out string readErr);
                        if (!string.IsNullOrWhiteSpace(readErr) && kRead == null && UniversalDeviceEligibilityProbe.Current.IsRunningAsSystem())
                        {
                            return new UnifiedDebloatOpResultDto
                            {
                                Id = item.Id,
                                Title = item.Name,
                                Category = item.Category,
                                Action = item.Action,
                                Outcome = "FAILED",
                                Succeeded = false,
                                Message = readErr,
                                TargetPath = item.Target
                            };
                        }
                        prev = kRead?.GetValue(valName);
                    }
                    else
                    {
                        using var baseRead = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                        using var kRead = baseRead.OpenSubKey(subKey, writable: false);
                        prev = kRead?.GetValue(valName);
                    }

                    string prevStr = prev?.ToString() ?? "Unset";
                    new V4RollbackEngine().RecordTransaction(new V4TransactionRecord
                    {
                        BatchId = batchId,
                        TargetType = "Registry",
                        TargetIdentifier = item.Target,
                        PreviousState = prevStr,
                        NewState = targetVal.ToString(),
                        ValueKind = RegistryValueKind.DWord.ToString(),
                        RegistryView = "Registry64",
                        Reason = item.Description
                    });

                    if (hive == RegistryHive.CurrentUser)
                    {
                        using var kWrite = Session0RegistryHelper.CreateCurrentUserSubKey(subKey, out _, out string createErr);
                        if (kWrite == null)
                        {
                            return new UnifiedDebloatOpResultDto
                            {
                                Id = item.Id,
                                Title = item.Name,
                                Category = item.Category,
                                Action = item.Action,
                                Outcome = "FAILED",
                                Succeeded = false,
                                Message = string.IsNullOrWhiteSpace(createErr) ? $"Unable to open HKCU\\{subKey} for write." : createErr,
                                TargetPath = item.Target
                            };
                        }
                        kWrite.SetValue(valName, targetVal, RegistryValueKind.DWord);
                        kWrite.Flush();
                    }
                    else
                    {
                        using var baseWrite = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                        using var kWrite = baseWrite.CreateSubKey(subKey, writable: true);
                        if (kWrite == null)
                        {
                            return new UnifiedDebloatOpResultDto
                            {
                                Id = item.Id,
                                Title = item.Name,
                                Category = item.Category,
                                Action = item.Action,
                                Outcome = "FAILED",
                                Succeeded = false,
                                Message = $"Unable to open HKLM\\{subKey} for write.",
                                TargetPath = item.Target
                            };
                        }
                        kWrite.SetValue(valName, targetVal, RegistryValueKind.DWord);
                        kWrite.Flush();
                    }

                    object? observed;
                    if (hive == RegistryHive.CurrentUser)
                    {
                        using var kVer = Session0RegistryHelper.OpenCurrentUserSubKey(subKey, writable: false, out _, out _);
                        observed = kVer?.GetValue(valName);
                    }
                    else
                    {
                        using var baseVer = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                        using var kVer = baseVer.OpenSubKey(subKey, writable: false);
                        observed = kVer?.GetValue(valName);
                    }

                    bool verified = observed != null && Convert.ToInt32(observed) == targetVal;
                    return new UnifiedDebloatOpResultDto
                    {
                        Id = item.Id,
                        Title = item.Name,
                        Category = item.Category,
                        Action = item.Action,
                        Outcome = verified ? "APPLIED_AND_VERIFIED" : "FAILED",
                        Succeeded = verified,
                        Verified = verified,
                        PreviousValue = prevStr,
                        TargetValue = targetVal.ToString(),
                        Message = verified ? $"Verified {valName}={targetVal}." : "Post-write readback mismatch.",
                        TargetPath = item.Target,
                        ExecutionMethod = "AdaptiveDebloatRegistry"
                    };
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException)
                {
                    return new UnifiedDebloatOpResultDto
                    {
                        Id = item.Id,
                        Title = item.Name,
                        Category = item.Category,
                        Action = item.Action,
                        Outcome = "BLOCKED",
                        Blocked = true,
                        Message = $"Blocked by OS permission or kernel driver protection ({ex.Message}).",
                        TargetPath = item.Target
                    };
                }
                catch (Exception ex)
                {
                    return new UnifiedDebloatOpResultDto
                    {
                        Id = item.Id,
                        Title = item.Name,
                        Category = item.Category,
                        Action = item.Action,
                        Outcome = "FAILED",
                        Succeeded = false,
                        Message = ex.Message,
                        TargetPath = item.Target
                    };
                }
            }

            return new UnifiedDebloatOpResultDto
            {
                Id = item.Id,
                Title = item.Name,
                Category = item.Category,
                Action = item.Action,
                Outcome = "SKIPPED",
                Skipped = true,
                Message = "Unsupported debloat action target.",
                TargetPath = item.Target
            };
        }

        private static void AddRegistryPolicyItem(
            List<UnifiedDebloatItemDto> items,
            HashSet<string> blockedIds,
            string id,
            string name,
            string toolboxGroup,
            string description,
            RegistryHive hive,
            string subKey,
            string valueName,
            int targetDword,
            bool isOsApplicable,
            string notApplicableReason,
            bool isElevated,
            bool isKernelProtected = false,
            string kernelProtectedReason = "")
        {
            string prefix = hive == RegistryHive.LocalMachine ? "HKLM" : "HKCU";
            string fullTarget = $@"{prefix}\{subKey}\{valueName}";
            object? currentRaw = null;
            try
            {
                if (hive == RegistryHive.CurrentUser)
                {
                    using var sk = Session0RegistryHelper.OpenCurrentUserSubKey(subKey, writable: false, out _, out _);
                    currentRaw = sk?.GetValue(valueName);
                }
                else
                {
                    using var bk = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                    using var sk = bk.OpenSubKey(subKey, writable: false);
                    currentRaw = sk?.GetValue(valueName);
                }
            }
            catch { }

            bool optimal = currentRaw != null && int.TryParse(currentRaw.ToString(), out int curVal) && curVal == targetDword;
            bool isBlocked = blockedIds.Contains(id) || blockedIds.Contains(fullTarget);

            string eligState;
            string reason;
            if (isBlocked)
            {
                eligState = "PROTECTED";
                reason = "Protected by user exclusion blocklist.";
            }
            else if (!isOsApplicable)
            {
                eligState = "NOT_APPLICABLE";
                reason = notApplicableReason;
            }
            else if (optimal)
            {
                eligState = "ALREADY_OPTIMIZED";
                reason = $"Already set to optimal value ({targetDword}).";
            }
            else if (isKernelProtected)
            {
                eligState = "PROTECTED";
                reason = string.IsNullOrWhiteSpace(kernelProtectedReason)
                    ? "Protected by active Windows kernel driver policy."
                    : kernelProtectedReason;
            }
            else if (hive == RegistryHive.LocalMachine && !isElevated)
            {
                eligState = "BLOCKED";
                reason = "Administrator elevation required to write machine policy.";
            }
            else
            {
                eligState = "ELIGIBLE";
                reason = "Eligible for safe Debloat policy optimization.";
            }

            items.Add(new UnifiedDebloatItemDto
            {
                Id = id,
                Name = name,
                Category = toolboxGroup == "PRIVACY" ? "Privacy & Telemetry" : "Windows UI & Experience",
                ToolboxGroup = toolboxGroup,
                Description = description,
                Risk = "Low",
                Target = fullTarget,
                Action = "SetRegistryValue",
                CurrentValue = currentRaw?.ToString() ?? "Unset",
                TargetValue = targetDword.ToString(),
                DesiredState = targetDword.ToString(),
                CurrentLiveState = currentRaw?.ToString() ?? "Unset",
                EligibilityState = eligState,
                Reason = reason,
                RequiresAdmin = hive == RegistryHive.LocalMachine
            });
        }

        private static bool IsAnyFilePresent(params string[] paths)
        {
            foreach (var p in paths)
            {
                try { if (!string.IsNullOrWhiteSpace(p) && File.Exists(p)) return true; } catch { }
            }
            return false;
        }

        private static bool TrySplitRegistryTarget(string fullTarget, out RegistryHive hive, out string subKey, out string valueName)
        {
            hive = RegistryHive.CurrentUser;
            subKey = string.Empty;
            valueName = string.Empty;
            if (string.IsNullOrWhiteSpace(fullTarget)) return false;

            string p = fullTarget.Trim();
            if (p.StartsWith("HKLM\\", StringComparison.OrdinalIgnoreCase))
            {
                hive = RegistryHive.LocalMachine;
                p = p[5..];
            }
            else if (p.StartsWith("HKCU\\", StringComparison.OrdinalIgnoreCase))
            {
                hive = RegistryHive.CurrentUser;
                p = p[5..];
            }
            else
            {
                return false;
            }

            int idx = p.LastIndexOf('\\');
            if (idx <= 0 || idx >= p.Length - 1) return false;
            subKey = p[..idx];
            valueName = p[(idx + 1)..];
            return true;
        }
    }
}

