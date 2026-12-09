#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Backup;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests
{
    public class BackupGovernanceTests : IDisposable
    {
        private readonly string _tempVault;

        public BackupGovernanceTests()
        {
            _tempVault = Path.Combine(Path.GetTempPath(), $"eo_backup_test_{Guid.NewGuid():N}");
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

        private sealed class FakeTaskManager : IScheduledTaskManager
        {
            public TaskState CurrentState { get; set; } = TaskState.Enabled;
            public bool DisableResult { get; set; } = true;
            public string? LastError { get; set; }

            public ScheduledTaskState? FindTask(string taskPath) => new() { TaskPath = taskPath, TaskName = Path.GetFileName(taskPath), State = CurrentState };
            public bool Disable(string taskPath)
            {
                if (!DisableResult) return false;
                CurrentState = TaskState.Disabled;
                return true;
            }
            public bool Enable(string taskPath)
            {
                CurrentState = TaskState.Enabled;
                return true;
            }
            public bool Restore(string taskPath, TaskState originalState)
            {
                CurrentState = originalState;
                return true;
            }
            public TaskState GetState(string taskPath) => CurrentState;
        }

        [Fact]
        public void Scenario01_RegistryBackup_CreatesVerifiedSha256Transaction()
        {
            var bm = new BackupManager(_tempVault);
            var tx = bm.CaptureRegistryTweak(
                "TestProfile", "reg.test", "HKCU", @"Software\ErrorOptimizer_Mock",
                "TestDword", 1, "DWord", 0);

            Assert.NotEqual("BACKUP_WRITE_FAILED", tx.Status);
            Assert.True(File.Exists(tx.BackupLocation));
            Assert.False(string.IsNullOrWhiteSpace(tx.FileSha256));
            Assert.False(string.IsNullOrWhiteSpace(tx.IntegrityHash));

            var (valid, reason) = bm.ValidateTransactionIntegrity(tx.TransactionId);
            Assert.True(valid, reason);
            Assert.True(tx.CanRollback);
            Assert.True(tx.RestoreSupported);
        }

        [Fact]
        public void Scenario02_RegistryBackup_PreservesMissingVsEmptyAndStringValues()
        {
            var bm = new BackupManager(_tempVault);
            var missingTx = bm.CaptureRegistryTweak(
                "TestProfile", "reg.missing", "HKCU", @"Software\ErrorOptimizer_Mock",
                "NonExistent", null, "String", "optimized");
            Assert.False(missingTx.PreviousExists);
            Assert.Equal("VALUE DID NOT EXIST", missingTx.BeforeState);

            var emptyTx = bm.CaptureRegistryTweak(
                "TestProfile", "reg.empty", "HKCU", @"Software\ErrorOptimizer_Mock",
                "EmptyVal", string.Empty, "String", "set");
            Assert.True(emptyTx.PreviousExists);
            Assert.Equal(string.Empty, emptyTx.BeforeState);
        }

        [Fact]
        public void Scenario03_ServiceBackup_CapturesStartupStateAccountAndDependencies()
        {
            var bm = new BackupManager(_tempVault);
            // W32Time is a standard Windows service registry entry readable without admin rights
            var tx = bm.CaptureServiceTweak("TestProfile", "W32Time", "Manual", "Disabled", "Stopped");

            Assert.Equal("ServiceConfig", tx.OperationType);
            Assert.Contains("Startup: Manual", tx.BeforeState);
            Assert.Contains("Account:", tx.BeforeState);
            Assert.Contains("DelayedAutoStart:", tx.BeforeState);
            Assert.Contains(tx.AffectedPaths, p => p.StartsWith("Account=", StringComparison.Ordinal));
            Assert.True(tx.RestoreSupported);

            var (valid, reason) = bm.ValidateTransactionIntegrity(tx.TransactionId);
            Assert.True(valid, reason);
        }

        [Fact]
        public void Scenario04_ScheduledTaskBackup_ExportsXmlArtifactAndVerifiesSha256()
        {
            var bm = new BackupManager(_tempVault);
            const string sampleTaskXml = @"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.4"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo><Author>Microsoft Corporation</Author></RegistrationInfo>
  <Settings><Enabled>true</Enabled></Settings>
  <Actions Context=""Author""><Exec><Command>cmd.exe</Command></Exec></Actions>
</Task>";
            var tx = bm.CaptureScheduledTaskBackup("TestProfile", @"\Microsoft\Windows\TestTask", "Ready", sampleTaskXml);

            Assert.Equal("ScheduledTask", tx.OperationType);
            Assert.NotEqual("BACKUP_WRITE_FAILED", tx.Status);
            Assert.True(tx.RestoreSupported);
            Assert.False(string.IsNullOrWhiteSpace(tx.ArtifactPath));
            Assert.True(File.Exists(tx.ArtifactPath));
            Assert.False(string.IsNullOrWhiteSpace(tx.ArtifactSha256));
            Assert.Contains("<Task", File.ReadAllText(tx.ArtifactPath));

            var (valid, reason) = bm.ValidateTransactionIntegrity(tx.TransactionId);
            Assert.True(valid, reason);
        }

        [Fact]
        public void Scenario05_InputOptimizerCapability_TargetsInteractiveUserSidHive()
        {
            var resolver = new OptimizationBackupCapabilityResolver(_tempVault);
            var batch = resolver.ResolveBatch(new BackupCapabilityResolveRequest
            {
                Profile = "Input Latency",
                Operations = new List<BackupCapabilityLookupItem>
                {
                    new() { Id = "mouse.accel.disable", Category = "Mouse", Title = "Disable Pointer Precision" },
                    new() { Id = "keyboard.delay", Category = "Keyboard", Title = "Keyboard Repeat Delay" },
                }
            });

            Assert.True(batch.SupportsBackup);
            Assert.Equal("InputUserHiveRegistry", batch.BackupType);
            Assert.Equal("InteractiveUserHive", batch.BackupScope);
            Assert.All(batch.Capabilities, c => Assert.Contains(@"HKEY_USERS\{SID}", c.BackupDescription));
            Assert.True(batch.RestoreSupported);
        }

        [Fact]
        public void Scenario06_NetworkConfigBackup_CapturesNetshAndRegistryParameters()
        {
            var bm = new BackupManager(_tempVault);
            var tx = bm.CaptureNetworkTweak("AntiGravity.NetworkOptimizer", "net.tcp.autotuning", "netsh:autotuninglevel", "normal", "normal");

            Assert.Equal("NetworkTweak", tx.OperationType);
            Assert.Equal("netsh:autotuninglevel", tx.TargetKey);
            Assert.Equal("normal", tx.BeforeState);
            Assert.Equal("NetworkTweakRestore", tx.RollbackMethod);
            Assert.True(bm.ValidateTransactionIntegrity(tx.TransactionId).Valid);

            var resolver = new OptimizationBackupCapabilityResolver(_tempVault);
            var batch = resolver.ResolveBatch(new BackupCapabilityResolveRequest
            {
                Profile = "Network Optimizer",
                Operations = new List<BackupCapabilityLookupItem>
                {
                    new() { Id = "net.tcp.autotuning", Category = "TCP", Title = "TCP Auto-Tuning" },
                    new() { Id = "net.dns.optimize", Category = "DNS", Title = "Cloudflare DNS" },
                }
            });
            Assert.True(batch.SupportsBackup);
            Assert.Equal("NetworkConfig", batch.BackupType);
            Assert.True(batch.RestoreSupported);
        }

        [Fact]
        public void Scenario07_PowerPlanBackup_ExportsPowArtifactAndVerifiesIntegrity()
        {
            var bm = new BackupManager(_tempVault);
            string prevGuid = "381b4222-f694-41f0-9685-ff5bb260df2e";
            string newGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";

            var tx = bm.CapturePowerPlanTweakWithExporter(
                "Core",
                "High performance",
                prevGuid,
                newGuid,
                exportSchemeHook: (guid, path) =>
                {
                    File.WriteAllBytes(path, Encoding.UTF8.GetBytes($"POW_EXPORT_{guid}"));
                    return true;
                });

            Assert.Equal("PowerPlan", tx.OperationType);
            Assert.True(File.Exists(tx.ArtifactPath));
            Assert.False(string.IsNullOrWhiteSpace(tx.ArtifactSha256));
            Assert.True(tx.RestoreSupported);

            var (valid, reason) = bm.ValidateTransactionIntegrity(tx.TransactionId);
            Assert.True(valid, reason);
        }

        [Fact]
        public void Scenario08_StorageCleanup_ExposesNoBackupCapability()
        {
            var resolver = new OptimizationBackupCapabilityResolver(_tempVault);
            var batch = resolver.ResolveBatch(new BackupCapabilityResolveRequest
            {
                Route = "storage",
                Profile = "Storage Cleaner",
                Operations = new List<BackupCapabilityLookupItem>
                {
                    new() { Id = "temp-windows", Category = "Deep Clean", Title = "Windows temporary files" },
                    new() { Id = "sys-shader", Category = "Smart Clean", Title = "DirectX shader cache" },
                }
            });

            Assert.False(batch.SupportsBackup);
            Assert.Equal("None", batch.BackupType);
            Assert.False(batch.RestoreSupported);
            Assert.Equal(0, batch.BackupSupportedCount);
            Assert.Equal(2, batch.BackupUnsupportedCount);
        }

        [Fact]
        public void Scenario09_Win32Uninstall_ExposesNoBackupCapability()
        {
            var resolver = new OptimizationBackupCapabilityResolver(_tempVault);
            var batch = resolver.ResolveBatch(new BackupCapabilityResolveRequest
            {
                Route = "debloat:apps-uninstall",
                Profile = "Installed Applications",
                Operations = new List<BackupCapabilityLookupItem>
                {
                    new() { Id = "win32.sampleapp", Title = "Sample App (Contoso)" }
                }
            });

            Assert.False(batch.SupportsBackup);
            Assert.Equal("None", batch.BackupType);
            Assert.False(batch.RestoreSupported);
            Assert.Single(batch.UnsupportedOperationIds);
        }

        [Fact]
        public void Scenario10_AppxRemoval_ExposesNoBackupCapability()
        {
            var resolver = new OptimizationBackupCapabilityResolver(_tempVault);
            var op = resolver.ResolveOperation("app.bingnews", explicitAction: "RemoveAppxPackage", explicitTarget: "Microsoft.BingNews");

            Assert.False(op.SupportsBackup);
            Assert.Equal("None", op.BackupType);
            Assert.False(op.RestoreSupported);
        }

        [Fact]
        public void Scenario11_WindowsUpdateControl_ExposesVerifiedVaultBackupCapability()
        {
            var resolver = new OptimizationBackupCapabilityResolver(_tempVault);
            var batch = resolver.ResolveBatch(new BackupCapabilityResolveRequest
            {
                Route = "debloat:windows-update-disable",
                Profile = "Windows Update Control",
                Operations = new List<BackupCapabilityLookupItem>
                {
                    new() { Id = "debloat.wu.persistent_disable", Title = "Disable Windows Automatic Updates" }
                }
            });

            Assert.True(batch.SupportsBackup);
            Assert.Equal("WindowsUpdateVault", batch.BackupType);
            Assert.Equal("FileArchiveSha256", batch.VerificationMethod);
            Assert.True(batch.RestoreSupported);
        }

        [Fact]
        public void Scenario12_EmulatorUninstallVsSafeDisable_CapabilitySplit()
        {
            var resolver = new OptimizationBackupCapabilityResolver(_tempVault);
            var uninstallBatch = resolver.ResolveBatch(new BackupCapabilityResolveRequest
            {
                Route = "emulator-debloater:advanced-uninstall",
                Operations = new List<BackupCapabilityLookupItem>
                {
                    new() { Id = "com.android.bloat", Title = "Bloatware" }
                }
            });
            Assert.False(uninstallBatch.SupportsBackup);
            Assert.False(uninstallBatch.RestoreSupported);

            var disableBatch = resolver.ResolveBatch(new BackupCapabilityResolveRequest
            {
                Route = "emulator-debloater:safe-debloat",
                Operations = new List<BackupCapabilityLookupItem>
                {
                    new() { Id = "com.android.bloat", Title = "Bloatware" }
                }
            });
            Assert.True(disableBatch.SupportsBackup);
            Assert.Equal("EmulatorGuestState", disableBatch.BackupType);
            Assert.True(disableBatch.RestoreSupported);
        }

        [Fact]
        public void Scenario13_ProcessPriorityDnsFlushMemPurgeAndReadOnlyBios_NoBackupCapability()
        {
            var resolver = new OptimizationBackupCapabilityResolver(_tempVault);
            var batch = resolver.ResolveBatch(new BackupCapabilityResolveRequest
            {
                Operations = new List<BackupCapabilityLookupItem>
                {
                    new() { Id = "net.dns.cacheflush", Title = "DNS Cache Flush" },
                    new() { Id = "mem-standby", Title = "Purge Standby List" },
                    new() { Id = "proc.priority", Title = "Set Process Priority" },
                }
            });

            Assert.False(batch.SupportsBackup);
            Assert.Equal(3, batch.BackupUnsupportedCount);

            var procOp = resolver.ResolveOperation("proc.prio", explicitAction: "SetProcessPriority");
            var biosOp = resolver.ResolveOperation("bios.xmp", explicitAction: "SetBiosSetting");
            Assert.False(procOp.SupportsBackup);
            Assert.False(biosOp.SupportsBackup);
        }

        [Fact]
        public void Scenario14_BackupCreationFailure_AbortsCleanlyWithoutMutation()
        {
            // Blocked vault path (file blocking directory creation)
            string blockingFile = Path.Combine(_tempVault, "blocked_vault");
            File.WriteAllText(blockingFile, "not a directory");
            var brokenBm = new BackupManager(blockingFile);
            Assert.False(brokenBm.VerifyVaultWritable(out string? err));
            Assert.False(string.IsNullOrWhiteSpace(err));

            // DisableScheduledTaskHandler with failing XML capture must abort BEFORE calling taskManager.Disable
            var validBm = new BackupManager(_tempVault);
            var fakeTasks = new FakeTaskManager();
            var handler = new DisableScheduledTaskHandler(fakeTasks, validBm, _ => null);
            var res = handler.Apply(new OptimizationEntry
            {
                Id = "task.test.fail",
                DisplayName = "Test Fail Task",
                Target = @"\NonExistent\FakeTask\WillFail",
                SourceProfile = "TestProfile"
            });

            Assert.Equal(ResultStatus.Failed, res.Status);
            Assert.Equal(TaskState.Enabled, fakeTasks.CurrentState); // Task NEVER modified!
        }

        [Fact]
        public void Scenario15_TamperedBackupArtifact_FailsIntegrityCheck()
        {
            var bm = new BackupManager(_tempVault);
            var tx = bm.CaptureScheduledTaskBackup(
                "TestProfile",
                @"\Microsoft\Windows\TamperTask",
                "Ready",
                "<Task version=\"1.4\"><Settings><Enabled>true</Enabled></Settings></Task>");

            Assert.True(bm.ValidateTransactionIntegrity(tx.TransactionId).Valid);

            // Corrupt the exported XML artifact on disk
            File.WriteAllText(tx.ArtifactPath, "<Task><Corrupted/></Task>");
            var (valid, reason) = bm.ValidateTransactionIntegrity(tx.TransactionId);

            Assert.False(valid);
            Assert.Contains("SHA-256", reason, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void Scenario16_MissingArtifactFile_FailsIntegrityValidation()
        {
            var bm = new BackupManager(_tempVault);
            var tx = bm.CapturePowerPlanTweakWithExporter(
                "TestProfile",
                "High performance",
                "381b4222-f694-41f0-9685-ff5bb260df2e",
                "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c",
                exportSchemeHook: (_, path) =>
                {
                    File.WriteAllBytes(path, new byte[] { 1, 2, 3, 4 });
                    return true;
                });

            Assert.True(bm.ValidateTransactionIntegrity(tx.TransactionId).Valid);

            File.Delete(tx.ArtifactPath);
            var (valid, reason) = bm.ValidateTransactionIntegrity(tx.TransactionId);

            Assert.False(valid);
            Assert.Contains("missing", reason, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task Scenario17_RegistryRollback_RestoresOriginalValueAndVerifiesReadback()
        {
            string testSubKey = $@"Software\ErrorOptimizer_BackupGovTest_{Guid.NewGuid():N}";
            var bm = new BackupManager(_tempVault);

            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(testSubKey, true))
                {
                    key!.SetValue("TestSetting", "original_baseline", RegistryValueKind.String);
                }

                var tx = bm.CaptureRegistryTweak(
                    "TestProfile",
                    "test.reg.restore",
                    "HKCU",
                    testSubKey,
                    "TestSetting",
                    "original_baseline",
                    "String",
                    "optimized_value");

                using (var key = Registry.CurrentUser.OpenSubKey(testSubKey, true))
                {
                    key!.SetValue("TestSetting", "optimized_value", RegistryValueKind.String);
                }

                var restoreResult = await bm.RestoreSingleTransactionAsync(tx.TransactionId);
                Assert.True(restoreResult.Success, restoreResult.Message);
                Assert.Equal(1, restoreResult.RestoredCount);

                using (var key = Registry.CurrentUser.OpenSubKey(testSubKey, false))
                {
                    Assert.Equal("original_baseline", key?.GetValue("TestSetting")?.ToString());
                }

                var refreshed = bm.GetTransactionById(tx.TransactionId);
                Assert.NotNull(refreshed);
                Assert.Equal("ROLLED_BACK", refreshed!.Status);
                Assert.Equal("RESTORED", refreshed.RollbackStatus);
            }
            finally
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(testSubKey, false); } catch { }
            }
        }

        [Fact]
        public void Scenario18_DuplicateTargetWithinSameBatch_ReturnsSingleBackupTransaction()
        {
            var bm = new BackupManager(_tempVault);
            string batchId = bm.BeginBatchTransaction("TestProfile", "Test Profile", "Registry");

            var tx1 = bm.CaptureRegistryTweak(
                "TestProfile", "op.one", "HKCU", @"Software\ErrorOptimizer_DupTest",
                "DuplicateVal", 10, "DWord", 20, parentBatchId: batchId);
            var tx2 = bm.CaptureRegistryTweak(
                "TestProfile", "op.two", "HKCU", @"Software\ErrorOptimizer_DupTest",
                "DuplicateVal", 15, "DWord", 25, parentBatchId: batchId);

            Assert.Equal(tx1.TransactionId, tx2.TransactionId);
            var childTxs = bm.GetAllTransactions()
                .Where(t => string.Equals(t.ParentTransactionId, batchId, StringComparison.OrdinalIgnoreCase))
                .ToList();
            Assert.Single(childTxs);
        }

        [Fact]
        public void Scenario19_MixedBatchCapabilitySplit_SeparatesSupportedFromUnsupported()
        {
            var resolver = new OptimizationBackupCapabilityResolver(_tempVault);
            var batch = resolver.ResolveBatch(new BackupCapabilityResolveRequest
            {
                Profile = "Mixed Batch",
                Operations = new List<BackupCapabilityLookupItem>
                {
                    new() { Id = "mouse.accel.disable", Category = "Input", Title = "Disable Acceleration" },
                    new() { Id = "net.tcp.autotuning", Category = "Network", Title = "TCP Auto-Tuning" },
                    new() { Id = "temp-windows", Category = "Storage", Title = "Clean Temp Files" },
                    new() { Id = "net.dns.cacheflush", Category = "Network", Title = "Flush DNS Cache" },
                }
            });

            Assert.True(batch.SupportsBackup);
            Assert.Equal(4, batch.TotalSelectedCount);
            Assert.Equal(2, batch.BackupSupportedCount);
            Assert.Equal(2, batch.BackupUnsupportedCount);
            Assert.Contains("mouse.accel.disable", batch.SupportedOperationIds);
            Assert.Contains("net.tcp.autotuning", batch.SupportedOperationIds);
            Assert.Contains("temp-windows", batch.UnsupportedOperationIds);
            Assert.Contains("net.dns.cacheflush", batch.UnsupportedOperationIds);
            Assert.Contains("2 supported", batch.PolicyMessage);
        }
    }
}
