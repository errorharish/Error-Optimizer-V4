#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Architecture;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("UnifiedSettingsSerial")]
    public class InputOptimizerVerificationRepairTests
    {
        [Fact]
        public void EnhancePointerPrecision_ConsolidatesThresholds_ResolvesWinUtilAndWin11DebloatAliases_AndChecksSpiFailure()
        {
            // Verify single canonical Enhance Pointer Precision detector and alias consolidation
            var expanded = InputOptimizerEngine.ExpandSelectedIds(new[]
            {
                "mouse-accel",
                "DisableMouseAcceleration",
                "WPFToggleMouseAcceleration",
                "mouse.threshold1",
                "mouse.threshold2"
            });
            Assert.Contains("mouse.speed", expanded);
            Assert.Equal("mouse-accel", InputOptimizerEngine.ResolveFrontendAlias("mouse.speed"));

            var detector = new MouseSpeedDetector();
            Assert.Equal("0,0,0", detector.GetTargetState());
            Assert.Equal(@"HKEY_CURRENT_USER\Control Panel\Mouse\MouseSpeed", detector.TechnicalLocation);

            // Verify SPI_SETMOUSE failure is surfaced honestly (never assumed succeeded)
            InputOptimizerEngine.InteractiveSpiHookForTests = (id, _) => id == "mouse.speed"
                ? (false, "SPI_SETMOUSE=False(0x00000005)", "SystemParametersInfo(SPI_SETMOUSE) failed (0x00000005).")
                : (true, "NOT_REQUIRED", string.Empty);
            try
            {
                var spiFail = InputOptimizerEngine.TryApplyAndVerifyItemInteractiveSpi("mouse.speed", "0,0,0");
                Assert.False(spiFail.Ok);
                Assert.Contains("SPI_SETMOUSE=False", spiFail.ApiStatus);
                Assert.Contains("0x00000005", spiFail.Error);

                InputOptimizerEngine.InteractiveSpiHookForTests = (id, _) => id == "mouse.speed"
                    ? (true, "SPI_SETMOUSE=True; SPI_GETMOUSE=[0,0,0]", string.Empty)
                    : (true, "NOT_REQUIRED", string.Empty);
                var spiOk = InputOptimizerEngine.TryApplyAndVerifyItemInteractiveSpi("mouse.speed", "0,0,0");
                Assert.True(spiOk.Ok);
                Assert.Contains("SPI_GETMOUSE=[0,0,0]", spiOk.ApiStatus);
            }
            finally
            {
                InputOptimizerEngine.InteractiveSpiHookForTests = null;
            }
        }

        [Fact]
        public void ActiveWindowTracking_And_StickyKeys_AcceptNativeDwordOrString_WithoutFalseIneligible()
        {
            var sim = new SimulatedDeviceAdapter();
            sim.RegistryProbeOverride = (hive, subKey, valName, expectedKind, allowCreate) => new RegistryWriteProbeResult
            {
                Exists = true,
                KeyExists = true,
                ParentExists = true,
                ValueExists = true,
                CurrentValue = 0,
                CurrentValueKind = RegistryValueKind.DWord,
                TypeMatches = expectedKind == RegistryValueKind.DWord,
                CanWrite = true,
                ResolvedPath = $"{hive}\\{subKey}\\{valName}"
            };

            UniversalDeviceEligibilityProbe.SetAdapter(sim);
            try
            {
                var awt = new ActiveWindowTrackingDetector();
                var (awtState, awtReason) = InputUserHiveHelper.EvaluateRegistryDetector(
                    awt.RootKey, awt.SubKeyPath, awt.ValueName, RegistryValueKind.DWord,
                    awt.AllowKeyCreation, "0", awt.GetTargetState(), awt.AllowDwordOrString);
                Assert.Equal(InputOptimizationState.AlreadyOptimal, awtState);

                // Even if WinUtil wrote StickyKeys\Flags as DWord, AllowDwordOrString prevents false TypeMatches failure
                var sticky = new StickyKeysFlagsDetector();
                var (skState, _) = InputUserHiveHelper.EvaluateRegistryDetector(
                    sticky.RootKey, sticky.SubKeyPath, sticky.ValueName, RegistryValueKind.String,
                    sticky.AllowKeyCreation, "506", sticky.GetTargetState(), sticky.AllowDwordOrString);
                Assert.Equal(InputOptimizationState.AlreadyOptimal, skState);
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }
        }

        [Fact]
        public void Session0_MissingOrUnloadedUserHive_RefusesExecution_AndNeverMutatesSystemHkcu()
        {
            // 1. Missing active SID in Session 0
            var simMissing = new SimulatedDeviceAdapter();
            simMissing.Context.IsRunningAsSystem = true;
            simMissing.ActiveUserSidValue = null;
            simMissing.ActiveUserUnavailableReason = "No interactive console user logged in.";
            UniversalDeviceEligibilityProbe.SetAdapter(simMissing);
            try
            {
                bool opened = InputUserHiveHelper.TryOpenLoadedActiveUserSubKey(@"Control Panel\Mouse", false, out var k, out _, out string diag);
                Assert.False(opened);
                Assert.Null(k);
                Assert.Contains("No interactive", diag, StringComparison.OrdinalIgnoreCase);

                var res = new MouseSpeedDetector().Apply(BackupManager.Instance);
                Assert.False(res.Success);
                Assert.Contains("interactive", res.FailureReason, StringComparison.OrdinalIgnoreCase);

                var (st, _) = new MouseSpeedDetector().DetectApplicability();
                Assert.Equal(InputOptimizationState.Ineligible, st);
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }

            // 2. Non-existent / unloaded SID hive under HKEY_USERS
            var simUnloaded = new SimulatedDeviceAdapter();
            simUnloaded.Context.IsRunningAsSystem = true;
            simUnloaded.ActiveUserSidValue = "S-1-5-21-999999999-888888888-777777777-1099";
            UniversalDeviceEligibilityProbe.SetAdapter(simUnloaded);
            try
            {
                bool opened = InputUserHiveHelper.TryOpenLoadedActiveUserSubKey(@"Control Panel\Mouse", true, out var k, out _, out string diag);
                Assert.False(opened);
                Assert.Null(k);
                Assert.Contains("not loaded", diag, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }
        }

        [Fact]
        public void InputApplyResponseAndReport_EmitExplicitVerificationFlags_AndAccuratePhase7Counts()
        {
            var planBefore = new InputOptimizationPlan
            {
                TotalCatalogCount = 3,
                EligibleCount = 2,
                AlreadyOptimizedCount = 1,
                UnsupportedCount = 0,
                Actions = new List<InputOptimizationAction>
                {
                    new() { Id = "mouse.speed", Name = "Disable Enhance Pointer Precision", Category = "Mouse", TechnicalLocation = @"HKEY_CURRENT_USER\Control Panel\Mouse\MouseSpeed", CurrentValue = "1,6,10", TargetValue = "0,0,0", Status = "PENDING", Applicable = true, Reason = "Active" },
                    new() { Id = "queue.mouclass_size", Name = "Mouse Data Queue Size", Category = "Mouse Queue", TechnicalLocation = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize", CurrentValue = "100", TargetValue = "20", Status = "PENDING", Applicable = true, RequiresReboot = true, Reason = "Needs tuning" }
                },
                ExcludedActions = new List<InputOptimizationAction>
                {
                    new() { Id = "keyboard.speed", Name = "Keyboard Repeat Rate", Category = "Keyboard", TechnicalLocation = @"HKEY_CURRENT_USER\Control Panel\Keyboard\KeyboardSpeed", CurrentValue = "31", TargetValue = "31", Status = "OPTIMIZED", AlreadyOptimized = true, Applicable = true, Reason = "Already optimal" }
                }
            };

            var planAfter = new InputOptimizationPlan
            {
                TotalCatalogCount = 3,
                EligibleCount = 0,
                AlreadyOptimizedCount = 2,
                PendingRebootCount = 1,
                ExcludedActions = new List<InputOptimizationAction>
                {
                    new() { Id = "mouse.speed", Name = "Disable Enhance Pointer Precision", Category = "Mouse", TechnicalLocation = @"HKEY_CURRENT_USER\Control Panel\Mouse\MouseSpeed", CurrentValue = "0,0,0", TargetValue = "0,0,0", Status = "OPTIMIZED", AlreadyOptimized = true },
                    new() { Id = "queue.mouclass_size", Name = "Mouse Data Queue Size", Category = "Mouse Queue", TechnicalLocation = @"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize", CurrentValue = "20", TargetValue = "20", Status = "PENDING_REBOOT", RequiresReboot = true },
                    new() { Id = "keyboard.speed", Name = "Keyboard Repeat Rate", Category = "Keyboard", TechnicalLocation = @"HKEY_CURRENT_USER\Control Panel\Keyboard\KeyboardSpeed", CurrentValue = "31", TargetValue = "31", Status = "OPTIMIZED", AlreadyOptimized = true }
                }
            };

            var txAfter = new InputOptimizerTransaction
            {
                TransactionId = "TX-INP-VERIFY",
                Items = new List<InputTransactionItem>
                {
                    new()
                    {
                        OptimizationId = "mouse.speed",
                        BeforeState = "1,6,10",
                        TargetState = "0,0,0",
                        AfterState = "0,0,0",
                        ExpectedValues = "0,0,0",
                        ActualReadbackValues = "0,0,0",
                        RegistryWriteResult = "VERIFIED",
                        ApiResult = "SPI_SETMOUSE=True; SPI_GETMOUSE=[0,0,0]",
                        IndependentVerificationResult = "MouseSpeed=0, MouseThreshold1=0, MouseThreshold2=0 and live SPI_GETMOUSE [0,0,0] verified.",
                        VerificationOutcome = "VERIFIED",
                        VerifiedAtUtc = DateTime.UtcNow,
                        State = InputOptimizationState.Verified,
                        ApplyResult = "SUCCESS",
                        TargetSid = "S-1-5-21-1000-1000-1000-1001",
                        ExecutionIdentity = @"DESKTOP\User"
                    },
                    new()
                    {
                        OptimizationId = "queue.mouclass_size",
                        BeforeState = "100",
                        TargetState = "20",
                        AfterState = "20",
                        RequiresReboot = true,
                        VerificationPending = true,
                        RegistryWriteResult = "VERIFIED",
                        ApiResult = "NOT_REQUIRED",
                        IndependentVerificationResult = "Registry value verified (20); reboot required to activate driver queue.",
                        VerificationOutcome = "VERIFIED",
                        VerifiedAtUtc = DateTime.UtcNow,
                        State = InputOptimizationState.AppliedPendingReboot,
                        ApplyResult = "SUCCESS"
                    }
                }
            };

            var payload = InputOptimizerEngine.BuildApplyResponsePayload(
                planBefore,
                (true, "Applied 2 optimizations"),
                txAfter,
                planAfter,
                new[] { "mouse.speed", "queue.mouclass_size" });

            Assert.True(payload.Success);
            Assert.Equal(2, payload.Operations.Count);
            Assert.All(payload.Operations, op =>
            {
                Assert.True(op.executed);
                Assert.True(op.ok);
                Assert.True(op.verified);
                Assert.True(op.readbackVerified);
                Assert.True(op.mandatoryVerificationPassed);
                Assert.Equal("VERIFIED", op.verificationOutcome);
                Assert.Empty(op.missingVerificationChecks);
                Assert.False(string.IsNullOrWhiteSpace(op.activeUserSid));
                Assert.False(string.IsNullOrWhiteSpace(op.targetPath));
                Assert.False(string.IsNullOrWhiteSpace(op.expectedValues));
                Assert.False(string.IsNullOrWhiteSpace(op.actualReadbackValues));
                Assert.False(string.IsNullOrWhiteSpace(op.independentVerificationResult));
            });

            var summary = InputOptimizerEngine.BuildExecutionReportSummary(planBefore, planAfter, payload.Operations, requestedSelectedCount: 2);
            Assert.Equal(3, summary.totalCatalogItems);
            Assert.Equal(0, summary.eligible);
            Assert.Equal(2, summary.selected);
            Assert.Equal(1, summary.appliedAndVerified);
            Assert.Equal(1, summary.restartRequired);
            Assert.Equal(0, summary.partiallyVerified);
            Assert.Equal(0, summary.verificationFailed);
            Assert.Equal(0, summary.executionFailed);

            var (agg, _) = InputOptimizerEngine.BuildCanonicalExecutionSummary(planBefore, txAfter, payload.Operations);
            Assert.Equal(SharedAggregateStates.PendingReboot, agg);
        }

        [Fact]
        public void RebootReconciliation_DetectsRebootViaBootSessionStartUtc_EvenWhenNewUptimeIsHigher()
        {
            string journalFolder = Path.Combine(BiosOptimizer.Core.Common.HostIsolation.CommonAppData, "ErrorOptimizer", "InputOptimizer");
            string journalFile = Path.Combine(journalFolder, "input_transaction_journal.json");
            string? backupContent = File.Exists(journalFile) ? File.ReadAllText(journalFile) : null;

            try
            {
                var journal = new InputTransactionJournal();
                var oldBootStart = new DateTime(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);
                var tx = new InputOptimizerTransaction
                {
                    TransactionId = "TX-REBOOT-TEST",
                    Status = "WAITING_FOR_REBOOT",
                    BootSessionStartUtc = oldBootStart,
                    SystemBootTimeMs = 1000,
                    Items = new List<InputTransactionItem>
                    {
                        new()
                        {
                            OptimizationId = "queue.kbdclass_size",
                            Name = "Keyboard Class Data Queue Size",
                            RegistryPath = @"SYSTEM\CurrentControlSet\Services\kbdclass\Parameters",
                            ValueName = "KeyboardDataQueueSize",
                            TargetState = "999999", // Intentional non-matching value to trigger VerificationFailed only after reboot
                            RequiresReboot = true,
                            VerificationPending = true,
                            State = InputOptimizationState.AppliedPendingReboot,
                            BootUptimeAtApplyMs = 1000,
                            BootSessionStartUtc = oldBootStart
                        }
                    }
                };
                journal.SaveTransaction(tx);

                // First simulate same boot session (same BootSessionStartUtc within 5s) -> stays AppliedPendingReboot
                InputOptimizerEngine.BootSessionStartUtcProviderForTests = () => oldBootStart.AddSeconds(1);
                var engineSameBoot = new InputOptimizerEngine(BackupManager.Instance);
                var loadedSame = engineSameBoot.GetLatestTransaction();
                Assert.NotNull(loadedSame);
                Assert.Equal(InputOptimizationState.AppliedPendingReboot, loadedSame!.Items[0].State);

                // Now simulate a later reboot (new BootSessionStartUtc shifted by 3 minutes) -> must reconcile to VerificationFailed cleanly
                InputOptimizerEngine.BootSessionStartUtcProviderForTests = () => oldBootStart.AddMinutes(3);
                engineSameBoot.ReconcilePendingReboots();
                var loadedAfterReboot = engineSameBoot.GetLatestTransaction();
                Assert.NotNull(loadedAfterReboot);
                Assert.Equal(InputOptimizationState.VerificationFailed, loadedAfterReboot!.Items[0].State);
                Assert.False(loadedAfterReboot.Items[0].VerificationPending);
            }
            finally
            {
                InputOptimizerEngine.BootSessionStartUtcProviderForTests = null;
                if (backupContent != null)
                {
                    Directory.CreateDirectory(journalFolder);
                    File.WriteAllText(journalFile, backupContent);
                }
                else if (File.Exists(journalFile))
                {
                    File.Delete(journalFile);
                }
            }
        }

        [Fact]
        public void MouseSpeedPolicy_AcceptsConsolidatedZeroTriple_AndSingleZero()
        {
            var reg = BiosOptimizer.Core.V4.Architecture.GlobalSystemSettingRegistry.Instance;
            Assert.True(reg.ValidateExecution("InputOptimizer", @"REG:HKCU\CONTROL PANEL\MOUSE\MOUSESPEED", "0", out string err0), err0);
            Assert.True(reg.ValidateExecution("InputOptimizer", @"REG:HKCU\CONTROL PANEL\MOUSE\MOUSESPEED", "0,0,0", out string errTriple), errTriple);
            Assert.False(reg.ValidateExecution("InputOptimizer", @"REG:HKCU\CONTROL PANEL\MOUSE\MOUSESPEED", "1", out _));
            Assert.True(InputOptimizerEngine.SupportsLiveInteractiveSpi("mouse.hover_time"));
        }

        [Fact]
        public void Session0_DeferredInteractiveSpi_NeverReturnsVerified_OverRawIpc()
        {
            var planBefore = new InputOptimizationPlan
            {
                TotalCatalogCount = 1,
                EligibleCount = 1,
                Actions = new List<InputOptimizationAction>
                {
                    new() { Id = "mouse.speed", Name = "Disable Enhance Pointer Precision", Category = "Mouse", TechnicalLocation = @"HKEY_CURRENT_USER\Control Panel\Mouse\MouseSpeed", CurrentValue = "1,6,10", TargetValue = "0,0,0", Status = "PENDING", Applicable = true }
                }
            };
            var planAfter = new InputOptimizationPlan
            {
                TotalCatalogCount = 1,
                EligibleCount = 0,
                AlreadyOptimizedCount = 1,
                ExcludedActions = new List<InputOptimizationAction>
                {
                    new() { Id = "mouse.speed", Name = "Disable Enhance Pointer Precision", Category = "Mouse", TechnicalLocation = @"HKEY_CURRENT_USER\Control Panel\Mouse\MouseSpeed", CurrentValue = "0,0,0", TargetValue = "0,0,0", Status = "PARTIALLY_VERIFIED" }
                }
            };
            var txAfter = new InputOptimizerTransaction
            {
                TransactionId = "TX-INP-DEFERRED",
                Items = new List<InputTransactionItem>
                {
                    new()
                    {
                        OptimizationId = "mouse.speed",
                        BeforeState = "1,6,10",
                        TargetState = "0,0,0",
                        AfterState = "0,0,0",
                        ExpectedValues = "0,0,0",
                        ActualReadbackValues = "0,0,0",
                        RegistryWriteResult = "VERIFIED",
                        ApiResult = "DEFERRED_TO_INTERACTIVE_SESSION",
                        VerificationOutcome = "PARTIALLY_VERIFIED",
                        VerificationPending = true,
                        MissingVerificationChecks = new List<string> { "InteractiveSpiExecution", "InteractiveSpiReadback" },
                        State = InputOptimizationState.Applied,
                        ApplyResult = "SUCCESS"
                    }
                }
            };

            var payload = InputOptimizerEngine.BuildApplyResponsePayload(
                planBefore,
                (true, "Applied"),
                txAfter,
                planAfter,
                new[] { "mouse.speed" });

            Assert.False(payload.Success);
            var op = Assert.Single(payload.Operations);
            Assert.Equal("PARTIALLY_VERIFIED", op.canonicalStatus);
            Assert.False(op.verified);
            Assert.False(op.mandatoryVerificationPassed);
            Assert.True(op.readbackVerified);
            Assert.Contains("InteractiveSpiExecution", op.missingVerificationChecks);
            Assert.Contains("InteractiveSpiReadback", op.missingVerificationChecks);
        }

        [Fact]
        public async Task RegBinary_Rollback_VerifiesExactByteEquality_InIsolatedVault()
        {
            string tempVault = Path.Combine(Path.GetTempPath(), $"eo_inprollback_{Guid.NewGuid():N}");
            string testSubKey = $@"Software\ErrorOptimizer_InputBinTest_{Guid.NewGuid():N}";
            Directory.CreateDirectory(tempVault);
            try
            {
                byte[] orig = { 0x00, 0x01, 0x02, 0x03, 0xAA, 0xBB };
                byte[] modified = { 0xFF, 0xEE, 0xDD, 0xCC, 0x11, 0x22 };
                using (var k = Registry.CurrentUser.CreateSubKey(testSubKey, true))
                    k!.SetValue("TestCurve", orig, RegistryValueKind.Binary);

                var bm = new BackupManager(tempVault);
                var tx = bm.CaptureRegistryTweak("AntiGravity.InputOptimizer", "mouse.pointer_curves", "HKCU", testSubKey, "TestCurve", orig, "REG_BINARY", modified);
                using (var k = Registry.CurrentUser.OpenSubKey(testSubKey, true))
                    k!.SetValue("TestCurve", modified, RegistryValueKind.Binary);

                var res = await bm.RestoreSingleTransactionAsync(tx.TransactionId);
                Assert.True(res.Success, res.Message);

                using (var k = Registry.CurrentUser.OpenSubKey(testSubKey, false))
                {
                    var readBack = k?.GetValue("TestCurve") as byte[];
                    Assert.NotNull(readBack);
                    Assert.True(orig.SequenceEqual(readBack!));
                }
            }
            finally
            {
                try { Registry.CurrentUser.DeleteSubKeyTree(testSubKey, false); } catch { }
                try { Directory.Delete(tempVault, true); } catch { }
            }
        }
    }
}
