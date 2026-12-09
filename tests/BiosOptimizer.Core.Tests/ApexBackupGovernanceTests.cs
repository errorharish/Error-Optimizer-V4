#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Threading;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Apex;
using BiosOptimizer.Core.V4.Backup;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests
{
    public class ApexBackupGovernanceTests : IDisposable
    {
        private readonly string _tempVault;

        public ApexBackupGovernanceTests()
        {
            _tempVault = Path.Combine(Path.GetTempPath(), $"eo_apex_bk_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempVault);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempVault))
                    Directory.Delete(_tempVault, recursive: true);
            }
            catch
            {
            }
        }

        private sealed class FakeProfileRepo : IProfileRepository
        {
            private readonly ProfileDef _profile;
            private readonly string _tier;
            public FakeProfileRepo(string tier, ProfileDef profile) { _tier = tier; _profile = profile; }
            public ProfileDef? LoadProfile(string tierId) => string.Equals(tierId, _tier, StringComparison.OrdinalIgnoreCase) ? _profile : null;
            public ProfileDef? LoadResolvedProfile(string tierId) => LoadProfile(tierId);
            public bool ValidateProfile(ProfileDef profile) => profile != null;
        }

        private sealed class FakeActionRegistry : IActionRegistry
        {
            private readonly Dictionary<string, IActionHandler> _map = new(StringComparer.OrdinalIgnoreCase);
            public void RegisterHandler(IActionHandler handler) => _map[handler.ActionName] = handler;
            public IActionHandler? GetHandler(string actionName) => _map.TryGetValue(actionName, out var h) ? h : null;
        }

        private sealed class TrackingHandler : IActionHandler
        {
            public bool Executed { get; private set; }
            public string ActionName => "SetRegistryValue";
            public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context) => TargetState.Ready;
            public OptimizationResult Apply(OptimizationEntry entry)
            {
                Executed = true;
                return new OptimizationResult { Status = ResultStatus.Success, ItemId = entry.Id };
            }
            public string GetCurrentValueDisplay(OptimizationEntry entry) => Executed ? "1" : "0";
        }

        [Fact]
        public void Phase1_ApexHandlerMappings_ResolveExactBackupCapabilities()
        {
            var resolver = new OptimizationBackupCapabilityResolver(_tempVault);

            var regCap = resolver.ResolveOperation("apex.reg", explicitAction: "SetRegistryValue", explicitTarget: @"HKLM\SOFTWARE\Test\Val");
            Assert.True(regCap.SupportsBackup);
            Assert.Equal("RegistryValue", regCap.BackupType);

            var svcCap = resolver.ResolveOperation("apex.svc", explicitAction: "SetServiceStartup", explicitTarget: "DiagTrack");
            Assert.True(svcCap.SupportsBackup);
            Assert.Equal("ServiceConfig", svcCap.BackupType);

            var pwrCap = resolver.ResolveOperation("apex.pwr", explicitAction: "SetPowerPlan", explicitTarget: "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
            Assert.True(pwrCap.SupportsBackup);
            Assert.Equal("PowerPlanExport", pwrCap.BackupType);

            var taskCap = resolver.ResolveOperation("apex.task", explicitAction: "DisableScheduledTask", explicitTarget: @"\Microsoft\Windows\Test\Task");
            Assert.True(taskCap.SupportsBackup);
            Assert.Equal("ScheduledTaskXml", taskCap.BackupType);

            var netCap = resolver.ResolveOperation("apex.net", explicitAction: "SetTcpAutoTuning", explicitTarget: "netsh:autotuninglevel");
            Assert.True(netCap.SupportsBackup);
            Assert.Equal("NetworkConfig", netCap.BackupType);

            var stCap = resolver.ResolveOperation("apex.startup", explicitAction: "DisableStartupEntry", explicitTarget: "OneDrive");
            Assert.True(stCap.SupportsBackup);
            Assert.Equal("StartupEntryState", stCap.BackupType);

            var unsupCap = resolver.ResolveOperation("apex.proc", explicitAction: "SetProcessPriority", explicitTarget: "csrss.exe");
            Assert.False(unsupCap.SupportsBackup);
            Assert.Equal("None", unsupCap.BackupType);
        }

        [Fact]
        public async Task Scenario01_ApexRegistryBackupAndRollback_VerifiesValueAndKindReadback()
        {
            string testSubKey = $@"Software\ErrorOptimizer_ApexRegRollback_{Guid.NewGuid():N}";
            var bm = new BackupManager(_tempVault);
            string batchId = bm.BeginBatchTransaction("Apex", "APEX Optimization", "Apex");

            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(testSubKey, true))
                    k!.SetValue("TestDword", 1, RegistryValueKind.DWord);

                var tx = bm.CaptureRegistryTweak(
                    "Apex", "apex.reg.test", "HKCU", testSubKey, "TestDword",
                    1, "DWord", 2, parentBatchId: batchId);
                Assert.True(bm.ValidateTransactionIntegrity(tx.TransactionId).Valid);

                using (var k = Registry.CurrentUser.OpenSubKey(testSubKey, true))
                    k!.SetValue("TestDword", 2, RegistryValueKind.DWord);

                var rb = await bm.RestoreSingleTransactionAsync(tx.TransactionId);
                Assert.True(rb.Success, rb.Message);

                using (var k = Registry.CurrentUser.OpenSubKey(testSubKey, false))
                {
                    Assert.Equal(1, k?.GetValue("TestDword"));
                    Assert.Equal(RegistryValueKind.DWord, k?.GetValueKind("TestDword"));
                }
            }
            finally
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(testSubKey, false); } catch { }
            }
        }

        [Fact]
        public void Scenario02_ApexServiceBackup_CapturesStartupAccountDependenciesAndValidatesIntegrity()
        {
            var bm = new BackupManager(_tempVault);
            string batchId = bm.BeginBatchTransaction("Apex", "APEX Optimization", "Services");
            var tx = bm.CaptureServiceTweak("Apex", "W32Time", "Manual", "Disabled", "Stopped", parentBatchId: batchId);

            Assert.Equal(batchId, tx.ParentTransactionId);
            Assert.True(tx.RestoreSupported);
            Assert.Contains("DelayedAutoStart:", tx.BeforeState);
            Assert.True(bm.ValidateTransactionIntegrity(tx.TransactionId).Valid);
        }

        [Fact]
        public void Scenario03_ApexPowerPlanBackup_ExportsPowWithSha256Integrity()
        {
            var bm = new BackupManager(_tempVault);
            string batchId = bm.BeginBatchTransaction("Apex", "APEX Optimization", "Power");
            string prevGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
            string newGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";

            var tx = bm.CapturePowerPlanTweakWithExporter(
                "Apex", "High performance", prevGuid, newGuid,
                parentBatchId: batchId,
                exportSchemeHook: (guid, path) =>
                {
                    File.WriteAllBytes(path, Encoding.UTF8.GetBytes($"APEX_POW_{guid}"));
                    return true;
                });

            Assert.True(File.Exists(tx.ArtifactPath));
            Assert.False(string.IsNullOrWhiteSpace(tx.ArtifactSha256));
            Assert.True(bm.ValidateTransactionIntegrity(tx.TransactionId).Valid);
        }

        [Fact]
        public void Scenario04_UnsupportedApexOperation_ReportsNoBackupSupport()
        {
            var resolver = new OptimizationBackupCapabilityResolver(_tempVault);
            var batch = resolver.ResolveBatch(new BackupCapabilityResolveRequest
            {
                Profile = "APEX Optimization",
                Operations = new List<BackupCapabilityLookupItem>
                {
                    new() { Id = "apex.proc.prio", Action = "SetProcessPriority", Target = "explorer.exe" },
                    new() { Id = "apex.dns.flush", Action = "DnsFlush", Target = "ipconfig /flushdns" }
                }
            });

            Assert.False(batch.SupportsBackup);
            Assert.Equal("None", batch.BackupType);
            Assert.Equal(0, batch.BackupSupportedCount);
            Assert.Equal(2, batch.BackupUnsupportedCount);
        }

        [Fact]
        public async Task Scenario05_ApexBackupFailure_AbortsCleanlyAndPreventsMutation()
        {
            string uniqueSubKey = $@"Software\ErrorOptimizer_ApexBackupFail_{Guid.NewGuid():N}";
            using (var k = Registry.CurrentUser.CreateSubKey(uniqueSubKey, true))
                k!.SetValue("NoMutate", 0, RegistryValueKind.DWord);

            try
            {
                var profile = new ProfileDef
                {
                    Entries = new List<OptimizationEntry>
                    {
                        new()
                        {
                            Id = "apex.fail.reg",
                            DisplayName = "Fail Backup Reg Test",
                            Action = "SetRegistryValue",
                            Target = $@"HKCU\{uniqueSubKey}\NoMutate",
                            Value = 1,
                            ValueType = "DWord",
                            Risk = "Safe"
                        }
                    }
                };
                var repo = new FakeProfileRepo("Normal", profile);
                var tracker = new TrackingHandler();
                var reg = new FakeActionRegistry();
                reg.RegisterHandler(tracker);
                var hw = new ApexHardwareProfileDto
                {
                    OsBuild = "26300",
                    IsWindows11 = true,
                    IsAdministrator = true,
                    IsOnAcPower = true
                };

                bool BackupFails(string _, out string err)
                {
                    err = "Simulated backup vault write denial.";
                    return false;
                }

                var exec = new ApexOptimizationExecutor();
                var res = await exec.ExecuteAsync(
                    new ApexExecutionOptions { Profile = "Normal", IsCustomSelection = true, SelectedCandidateIds = new List<string> { "apex.fail.reg" }, FailIfBackupUnavailable = true },
                    CancellationToken.None,
                    null,
                    null,
                    repo,
                    reg,
                    hw,
                    BackupFails);

                Assert.False(res.Success);
                Assert.Equal("BACKUP_FAILED", res.Status);
                Assert.False(tracker.Executed);
            }
            finally
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(uniqueSubKey, false); } catch { }
            }
        }

        [Fact]
        public void Scenario06_MixedApexBatch_SeparatesSupportedAndExcludedIds()
        {
            var resolver = new OptimizationBackupCapabilityResolver(_tempVault);
            var batch = resolver.ResolveBatch(new BackupCapabilityResolveRequest
            {
                Profile = "APEX Optimization",
                Operations = new List<BackupCapabilityLookupItem>
                {
                    new() { Id = "apex.reg.1", Action = "SetRegistryValue", Target = @"HKCU\Control Panel\Desktop\MenuShowDelay" },
                    new() { Id = "apex.svc.1", Action = "SetServiceStartup", Target = "DiagTrack" },
                    new() { Id = "apex.proc.1", Action = "SetProcessPriority", Target = "dwm.exe" },
                    new() { Id = "apex.bios.1", Action = "SetBiosSetting", Target = "XMP" }
                }
            });

            Assert.True(batch.SupportsBackup);
            Assert.Equal(4, batch.TotalSelectedCount);
            Assert.Equal(2, batch.BackupSupportedCount);
            Assert.Equal(2, batch.BackupUnsupportedCount);
            Assert.Equal(new[] { "apex.reg.1", "apex.svc.1" }, batch.SupportedOperationIds);
            Assert.Equal(new[] { "apex.proc.1", "apex.bios.1" }, batch.UnsupportedOperationIds);
        }

        [Fact]
        public void Scenario07_DuplicateApexTargetsInBatch_ReuseSingleTransaction()
        {
            var bm = new BackupManager(_tempVault);
            string batchId = bm.BeginBatchTransaction("Apex", "APEX Optimization", "Apex");

            var tx1 = bm.CaptureRegistryTweak("Apex", "apex.alias.1", "HKCU", @"Software\ApexDupTest", "Flag", 0, "DWord", 1, parentBatchId: batchId);
            var tx2 = bm.CaptureRegistryTweak("Apex", "apex.alias.2", "HKCU", @"Software\ApexDupTest", "Flag", 0, "DWord", 1, parentBatchId: batchId);

            Assert.Equal(tx1.TransactionId, tx2.TransactionId);
        }

        [Fact]
        public void Scenario08_ArtifactTampering_IsDetectedBySha256IntegrityCheck()
        {
            var bm = new BackupManager(_tempVault);
            var tx = bm.CaptureScheduledTaskBackup("Apex", @"\Microsoft\Windows\ApexTask", "Enabled", "<Task version=\"1.4\"><Settings><Enabled>true</Enabled></Settings></Task>");
            Assert.True(bm.ValidateTransactionIntegrity(tx.TransactionId).Valid);

            File.WriteAllText(tx.ArtifactPath, "<Task><Tampered/></Task>");
            var (valid, reason) = bm.ValidateTransactionIntegrity(tx.TransactionId);
            Assert.False(valid);
            Assert.Contains("SHA-256", reason, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task Scenario09_RestartPersistence_FreshBackupManagerRestoresPersistedTransaction()
        {
            string testSubKey = $@"Software\ErrorOptimizer_ApexPersist_{Guid.NewGuid():N}";
            string txId;
            try
            {
                using (var k = Registry.CurrentUser.CreateSubKey(testSubKey, true))
                    k!.SetValue("PersistVal", "before_reboot", RegistryValueKind.String);

                var bmBeforeRestart = new BackupManager(_tempVault);
                var tx = bmBeforeRestart.CaptureRegistryTweak("Apex", "apex.persist", "HKCU", testSubKey, "PersistVal", "before_reboot", "String", "after_apply");
                txId = tx.TransactionId;

                using (var k = Registry.CurrentUser.OpenSubKey(testSubKey, true))
                    k!.SetValue("PersistVal", "after_apply", RegistryValueKind.String);

                // Simulate fresh process instance after restart reading from same persisted vault
                var bmAfterRestart = new BackupManager(_tempVault);
                Assert.True(bmAfterRestart.ValidateTransactionIntegrity(txId).Valid);
                var rb = await bmAfterRestart.RestoreSingleTransactionAsync(txId);
                Assert.True(rb.Success, rb.Message);

                using (var k = Registry.CurrentUser.OpenSubKey(testSubKey, false))
                    Assert.Equal("before_reboot", k?.GetValue("PersistVal")?.ToString());
            }
            finally
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(testSubKey, false); } catch { }
            }
        }
    }
}
