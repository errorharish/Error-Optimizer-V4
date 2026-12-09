#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Apex;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Backup;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.IPC.Contracts;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [CollectionDefinition("SequentialWuAndUcpdHooks", DisableParallelization = true)]
    public sealed class SequentialWuAndUcpdHooksCollection { }

    [Collection("SequentialWuAndUcpdHooks")]
    public sealed class WindowsUpdateAndWidgetsFixTests
    {
        private sealed class EmptyProfileRepo : IProfileRepository
        {
            public ProfileDef? LoadProfile(string tierId) => new ProfileDef { Id = tierId, Entries = new List<OptimizationEntry>() };
            public ProfileDef? LoadResolvedProfile(string tierId) => LoadProfile(tierId);
            public bool ValidateProfile(ProfileDef profile) => true;
        }

        private sealed class FakeRegistry : IActionRegistry
        {
            private readonly Dictionary<string, IActionHandler> _map = new(StringComparer.OrdinalIgnoreCase);
            public void RegisterHandler(IActionHandler handler) => _map[handler.ActionName] = handler;
            public IActionHandler? GetHandler(string actionName) => _map.TryGetValue(actionName, out var h) ? h : null;
        }

        private sealed class FakeDeniedRegistryManager : IRegistryManager
        {
            public bool DenyDsh { get; set; } = true;
            public Dictionary<string, RegistryValueData> Store { get; } = new(StringComparer.OrdinalIgnoreCase);

            private static string Key(string hive, string path, string name) => $"{hive}\\{path}\\{name}";

            public RegistryValueData? ReadValue(string hive, string path, string valueName)
                => Store.TryGetValue(Key(hive, path, valueName), out var info) ? info : null;

            public bool WriteValue(string hive, string path, string valueName, object value, RegistryValueType type)
            {
                string full = Key(hive, path, valueName);
                if (DenyDsh && full.Equals(@"HKLM\SOFTWARE\Policies\Microsoft\Dsh\AllowNewsAndInterests", StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException("Requested registry access is not allowed.") { HResult = unchecked((int)0x80070005) };

                Store[full] = new RegistryValueData { Hive = hive, Path = path, ValueName = valueName, Value = value, ValueType = type };
                return true;
            }

            public bool DeleteValue(string hive, string path, string valueName) => Store.Remove(Key(hive, path, valueName));
            public bool BackupValue(string hive, string path, string valueName, string backupFilePath) => true;
            public bool RestoreValue(string backupFilePath) => true;
        }

        private static ApexHardwareProfileDto AdminWin11Hw() => new()
        {
            CpuName = "Test Desktop CPU",
            PhysicalCores = 8,
            LogicalProcessors = 16,
            GpuName = "Test GPU",
            VramGb = 12,
            IsDiscreteGpu = true,
            SupportsHags = true,
            TotalRamGb = 32,
            AvailableRamGb = 20,
            HasNvmeStorage = true,
            IsOnAcPower = true,
            OsName = "Windows 11 Pro",
            IsWindows11 = true,
            IsAdministrator = true
        };

        [Fact]
        public void ApexCatalog_DefaultExcludesDuplicateWindowsUpdate_WhileInternalFlagPreservesContract()
        {
            var defaultCatalog = new ApexCatalogBuilder().BuildCatalog();
            Assert.DoesNotContain(defaultCatalog.Candidates, c => c.CandidateId == WindowsUpdateControlCoordinator.CandidateId);
            Assert.DoesNotContain(defaultCatalog.Candidates, c => c.CandidateId == "ultimate.service.wuauserv");

            var optInCatalog = new ApexCatalogBuilder().BuildCatalog(includeWindowsUpdateControl: true);
            var wuCandidates = optInCatalog.Candidates
                .Where(c => c.CandidateId == WindowsUpdateControlCoordinator.CandidateId)
                .ToList();

            var wu = Assert.Single(wuCandidates);
            Assert.Equal("Disable Windows Automatic Updates", wu.DisplayName);
            Assert.Equal("Persistent Windows Update control", wu.Description);
            Assert.Equal("High", wu.Risk);
            Assert.Equal(ApexCategory.SystemIntegrity, wu.Category);
            Assert.True(wu.SupportsBackup);
            Assert.DoesNotContain(optInCatalog.Candidates, c => c.CandidateId == "ultimate.service.wuauserv");

            var cap = OptimizationBackupCapabilityResolver.Instance.ResolveOperation(
                wu.CandidateId, wu.ActionType, wu.Target, wu.CategoryName, profileHint: "Apex");
            Assert.True(cap.SupportsBackup);
            Assert.Equal("WindowsUpdateVault", cap.BackupType);
        }

        [Fact]
        public async Task ApexWindowsUpdateControl_EnforcesConfirmation_PersistsCompletion_AndRestoresToEligible()
        {
            bool simulatedDisabled = false;
            bool verifyShouldFail = false;
            int applyCalls = 0;

            try
            {
                WindowsUpdateControlCoordinator.ProbeHook = () => new WindowsUpdateControlProbe
                {
                    IsSupported = true,
                    IsAlreadyOptimal = simulatedDisabled,
                    NoAutoUpdateEnabled = simulatedDisabled,
                    AuOptionsDisabled = simulatedDisabled,
                    DeliveryOptDisabled = simulatedDisabled,
                    ControlledServicesCount = 3,
                    DisabledServicesCount = simulatedDisabled ? 3 : 0,
                    EnabledUpdateTasksCount = simulatedDisabled ? 0 : 12,
                    StatusReason = simulatedDisabled ? "Disabled" : "Active"
                };
                WindowsUpdateControlCoordinator.ApplyHook = (batchId, rb) =>
                {
                    applyCalls++;
                    if (!verifyShouldFail) simulatedDisabled = true;
                    return (true, "Applied disable");
                };
                WindowsUpdateControlCoordinator.VerifyHook = () => (!verifyShouldFail && simulatedDisabled, verifyShouldFail ? "Drift remains" : "Verified disabled");
                WindowsUpdateControlCoordinator.RestoreHook = (batchId, rb) =>
                {
                    simulatedDisabled = false;
                    return (true, false, "Restored defaults");
                };

                var repo = new EmptyProfileRepo();
                var registry = new FakeRegistry();
                bool BackupOk(string batchId, out string err) { err = string.Empty; return true; }

                // 1. Initial plan -> Eligible and NOT auto-selected in global batch
                var initialCatalog = new ApexCatalogBuilder().BuildCatalog(repo, "MaximumPerformance", includeWindowsUpdateControl: true);
                Assert.Contains(initialCatalog.Candidates, c => c.CandidateId == WindowsUpdateControlCoordinator.CandidateId);

                // Default ApexEligibilityEvaluator no longer exposes debloat.wu.persistent_disable in user-facing APEX plans
                var eval = new ApexEligibilityEvaluator();
                string profilesDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "profiles"));
                IProfileRepository realRepo = new ProfileRepository(profilesDir);

                var planBefore = await eval.GeneratePlanAsync(new ApexExecutionOptions(), realRepo, registry, AdminWin11Hw());
                Assert.DoesNotContain(planBefore.Candidates, c => c.CandidateId == WindowsUpdateControlCoordinator.CandidateId);

                // Coordinator & internal executor contract still enforce confirmation, verification & rollback cleanly
                var noConfirmWu = WindowsUpdateControlCoordinator.ExecuteDebloatDisable(
                    new WindowsUpdateControlRequestDto { Confirmed = false, CallerIsElevated = true });
                Assert.False(noConfirmWu.Success);
                Assert.Equal("REQUIRES_CONFIRMATION", noConfirmWu.Outcome);
                Assert.Equal(0, applyCalls);
                Assert.False(simulatedDisabled);

                // Execution where verification fails -> NEVER marked Completed
                verifyShouldFail = true;
                var failedVerifyExec = WindowsUpdateControlCoordinator.ExecuteDebloatDisable(
                    new WindowsUpdateControlRequestDto { Confirmed = true, CallerIsElevated = true });
                Assert.False(failedVerifyExec.Success);
                Assert.Equal("FAILED", failedVerifyExec.Outcome);

                // Confirmed & verified execution -> transitions to VERIFIED & subsequent run is ALREADY_OPTIMIZED
                verifyShouldFail = false;
                var verifiedExec = WindowsUpdateControlCoordinator.ExecuteDebloatDisable(
                    new WindowsUpdateControlRequestDto { Confirmed = true, CallerIsElevated = true });
                Assert.True(verifiedExec.Success);
                Assert.Equal("VERIFIED", verifiedExec.Outcome);

                var secondExec = WindowsUpdateControlCoordinator.ExecuteDebloatDisable(
                    new WindowsUpdateControlRequestDto { Confirmed = true, CallerIsElevated = true });
                Assert.True(secondExec.Success);
                Assert.Equal("ALREADY_OPTIMIZED", secondExec.Outcome);
                Assert.Equal(2, applyCalls); // Not called again on second idempotent run

                // Explicit Restore returns status back to Active cleanly
                var restored = WindowsUpdateControlCoordinator.ExecuteDebloatRestore(
                    new WindowsUpdateControlRequestDto { CallerIsElevated = true });
                Assert.True(restored.Success);
                Assert.False(restored.UpdatedStatus?.IsDisabled ?? true);
            }
            finally
            {
                WindowsUpdateControlCoordinator.ProbeHook = null;
                WindowsUpdateControlCoordinator.ApplyHook = null;
                WindowsUpdateControlCoordinator.VerifyHook = null;
                WindowsUpdateControlCoordinator.RestoreHook = null;
            }
        }

        [Fact]
        public void WidgetsDshPolicy_WithActiveUcpdProtection_ReportsProtectedInPreflight_AndNeverFakesBackupOrCompletionOnDeniedWrite()
        {
            if (!OperatingSystem.IsWindows()) return;

            var fakeReg = new FakeDeniedRegistryManager { DenyDsh = true };
            var handler = new SetRegistryValueHandler(fakeReg);
            var entry = new OptimizationEntry
            {
                Id = "debloat.feature.widgets_lockscreen_disable",
                DisplayName = "Disable Widgets on Taskbar & Lock Screen (Policy)",
                Category = "Windows UI",
                Action = "SetRegistryValue",
                Target = @"HKLM\SOFTWARE\Policies\Microsoft\Dsh\AllowNewsAndInterests",
                Value = 0,
                ValueType = "REG_DWORD"
            };

            try
            {
                // 1. Active UCPD.sys Widgets kernel protection -> non-mutating probe classifies Protected (0x80070005)
                UniversalDeviceEligibilityProbe.UcpdWidgetsProtectionHook = () => true;
                var probeProtected = UniversalDeviceEligibilityProbe.Current.ProbeRegistryWrite(
                    "HKLM", @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", Microsoft.Win32.RegistryValueKind.DWord, allowCreateSubKey: true);
                Assert.False(probeProtected.CanWrite);
                Assert.True(probeProtected.PermissionDeniedByAcl);
                Assert.Equal(unchecked((int)0x80070005), probeProtected.NativeErrorCode);
                Assert.Contains("UCPD", probeProtected.Reason, StringComparison.OrdinalIgnoreCase);

                var availProtected = handler.CheckAvailability(entry, new EnvironmentContext());
                Assert.Equal(TargetState.Protected, availProtected);

                // 2. Inactive UCPD protection -> does NOT falsely classify Dsh target as UCPD-blocked (when elevated)
                UniversalDeviceEligibilityProbe.UcpdWidgetsProtectionHook = () => false;
                var probeUnprotected = UniversalDeviceEligibilityProbe.Current.ProbeRegistryWrite(
                    "HKLM", @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests", Microsoft.Win32.RegistryValueKind.DWord, allowCreateSubKey: true);
                Assert.False(probeUnprotected.Reason.Contains("UCPDWIDGETS", StringComparison.OrdinalIgnoreCase));

                // 3. Simulated runtime 0x80070005 in Apply returns Blocked AND cleans up any orphaned BackupManager tx
                int beforeCount = BackupManager.Instance.GetAllTransactions()
                    .Count(t => t.TargetKey.EndsWith(@"Microsoft\Dsh", StringComparison.OrdinalIgnoreCase));
                var applyRes = handler.Apply(entry);
                Assert.Equal(ResultStatus.Blocked, applyRes.Status);
                Assert.Contains("0x80070005", applyRes.Message, StringComparison.OrdinalIgnoreCase);
                int afterCount = BackupManager.Instance.GetAllTransactions()
                    .Count(t => t.TargetKey.EndsWith(@"Microsoft\Dsh", StringComparison.OrdinalIgnoreCase));
                Assert.Equal(beforeCount, afterCount);
            }
            finally
            {
                UniversalDeviceEligibilityProbe.UcpdWidgetsProtectionHook = null;
            }
        }
    }
}
