#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Recommendations;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    /// <summary>
    /// Complete-elimination pass (follow-up to PerformanceRegressionRemediationTests).
    /// Unit / mocked tests only: registry writes go through RegistryWriteHook, catalog writers run in dry-run
    /// or fail before any mutation, and Session 0 is simulated through the device adapter. No live tuning.
    /// </summary>
    internal static class EliminationTestData
    {
        // Core (MaximumPerformancePlanner -> SystemPerformanceOptimizer) IDs eliminated in this pass.
        public static readonly string[] NewlyEliminatedCoreIds =
        {
            "TUNE_MEMORY_COMPRESSION_TUNING",
            "TUNE_CORE_KERNEL_IRQ_AFFINITY_BALANCING",
            "TUNE_CORE_WORKLOAD_THREAD_STARVATION_SHIELD",
            "TUNE_CORE_KERNEL_THREAD_POOL_CONCURRENCY_BOOST",
            "TUNE_CORE_BG_APP_SUSPEND_RESUME_COOLDOWN"
        };

        public static readonly string[] EliminatedValueNames =
        {
            "DisablePagingCombining", "DistributeTimers", "AdditionalWorkerThreads",
            "AdditionalCriticalWorkerThreads", "GlobalUserDisabled", "DpcWatchdogPeriod"
        };

        public static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "profiles")) &&
                    Directory.Exists(Path.Combine(dir.FullName, "src")))
                    return dir.FullName;
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("Repository root not found.");
        }
    }

    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class CompleteEliminationCoreExecutionTests
    {
        [Fact]
        public void Core_NewlyEliminatedCandidates_FailClosed_WithZeroRegistryWrites()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_elim_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var writes = new List<(string SubKey, string Name, object Value)>();
            try
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                SystemPerformanceOptimizer.RegistryWriteHook = (sub, name, val, kind) => writes.Add((sub, name, val));
                var optimizer = new SystemPerformanceOptimizer(new V4RollbackEngine(tempDir));

                foreach (var id in EliminationTestData.NewlyEliminatedCoreIds)
                {
                    Assert.False(optimizer.ApplySingleCandidate(id, "ELIM-TEST", false, "Unified"),
                        $"'{id}' must fail closed.");
                }

                Assert.Empty(writes);
            }
            finally
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void Core_WriterLevelGuard_BlocksRegressiveValues_AndKeepsSafeWritesFunctional()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_elim_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var writes = new List<(string SubKey, string Name, object Value)>();
            try
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                SystemPerformanceOptimizer.RegistryWriteHook = (sub, name, val, kind) => writes.Add((sub, name, val));
                var optimizer = new SystemPerformanceOptimizer(new V4RollbackEngine(tempDir));

                // Duplicate/alternate writers cannot reintroduce a blocked value through the private setters.
                var setHklmDword = typeof(SystemPerformanceOptimizer).GetMethod("SetHklmDword", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var setHkcuDword = typeof(SystemPerformanceOptimizer).GetMethod("SetHkcuDword", BindingFlags.Instance | BindingFlags.NonPublic)!;
                Assert.False((bool)setHklmDword.Invoke(optimizer, new object[] { @"SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "DistributeTimers", 1, "B", "t" })!);
                Assert.False((bool)setHklmDword.Invoke(optimizer, new object[] { @"SYSTEM\CurrentControlSet\Control\Session Manager\Executive", "AdditionalWorkerThreads", 16, "B", "t" })!);
                Assert.False((bool)setHklmDword.Invoke(optimizer, new object[] { @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "LargeSystemCache", 1, "B", "t" })!);
                Assert.False((bool)setHklmDword.Invoke(optimizer, new object[] { @"SYSTEM\CurrentControlSet\Services\mouclass\Parameters", "MouseDataQueueSize", 20, "B", "t" })!);
                Assert.False((bool)setHkcuDword.Invoke(optimizer, new object[] { @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1, "B", "t" })!);
                Assert.Empty(writes);

                // Validated optimizations keep working (value-aware guard allows Windows-default-safe values).
                Assert.True(optimizer.ApplySingleCandidate("TUNE_MMCSS_RESPONSIVENESS", "ELIM-TEST", false, "Unified"));
                Assert.True(optimizer.ApplySingleCandidate("TUNE_CORE_GAMING_INPUT_RAW_MESSAGE_LOOP", "ELIM-TEST", false, "Gaming"));
                Assert.Contains(writes, w => w.Name == "SystemResponsiveness" && Convert.ToInt32(w.Value) == 10);
                Assert.Contains(writes, w => w.Name == "MouseDataQueueSize" && Convert.ToInt32(w.Value) == 100);
                Assert.DoesNotContain(writes, w => EliminationTestData.EliminatedValueNames.Contains(w.Name, StringComparer.OrdinalIgnoreCase));
            }
            finally
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class CompleteEliminationLegacyRecoveryTests
    {
        [Fact]
        public void LegacyRecovery_RevertsNewlyEliminatedValuesOnlyWithEoOwnership_AndIsIdempotent()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_elim_legacy_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            const string Missing = "VALUE_DID_NOT_EXIST";
            const string DistTimers = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\kernel\DistributeTimers";
            const string Workers = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Executive\AdditionalWorkerThreads";
            const string BgApps = @"HKCU\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\GlobalUserDisabled";
            const string Dpc = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Kernel\DpcWatchdogPeriod";
            try
            {
                var rollback = new V4RollbackEngine(tempDir);
                var t0 = DateTime.UtcNow.AddDays(-7);
                foreach (var (target, applied) in new[] { (DistTimers, "1"), (Workers, "16"), (BgApps, "1") })
                {
                    rollback.RecordTransaction(new V4TransactionRecord
                    {
                        BatchId = "OLD-ELIM-BATCH",
                        TargetType = "Registry",
                        TargetIdentifier = target,
                        PreviousState = Missing,
                        NewState = applied,
                        Timestamp = t0,
                        Restored = false
                    });
                }

                var liveReg = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    [DistTimers] = "1",
                    [Workers] = "16",
                    [BgApps] = "1",
                    [Dpc] = "30000" // harmful value present but NO EO ownership evidence -> must not be touched
                };
                int writes = 0;
                var opts = new LegacyRecoveryOptions
                {
                    RegistryReader = key => (true, liveReg.TryGetValue(key, out var v) ? v : Missing, null),
                    RegistryWriter = (key, val, _) => { writes++; liveReg[key] = val; return (true, val, string.Empty); },
                    AppliedStateProvider = () => Array.Empty<GlobalAppliedTargetRecord>(),
                    RegistryJournalPath = Path.Combine(tempDir, "no_journal.jsonl"),
                    BackupTransactionsDir = Path.Combine(tempDir, "no_backup_txs"),
                    UpdateGlobalAppliedState = false
                };

                var report = rollback.RecoverLegacyHarmfulSettings(opts);
                Assert.Equal(Missing, liveReg[DistTimers]);
                Assert.Equal(Missing, liveReg[Workers]);
                Assert.Equal(Missing, liveReg[BgApps]);
                Assert.Equal("30000", liveReg[Dpc]);
                Assert.Equal(3, writes);
                Assert.NotEqual(LegacyRecoveryStatus.Restored, report.Items.Single(i => i.TargetIdentifier == Dpc).Status);

                writes = 0;
                var report2 = rollback.RecoverLegacyHarmfulSettings(opts);
                Assert.Equal(0, writes);
                Assert.Equal(0, report2.RestoredCount);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    [Collection("UnifiedSettingsSerial")]
    public sealed class CompleteEliminationRoutingTests
    {
        [Fact]
        public void ConflictAndEligibility_RejectEveryEliminatedId_EvenWhenCustomSelected()
        {
            var ids = OptimizationConflictEngine.EliminatedCandidateIds.ToList();
            foreach (var id in EliminationTestData.NewlyEliminatedCoreIds)
                Assert.Contains(id, ids);

            foreach (var id in ids)
                Assert.True(OptimizationConflictEngine.Instance.HasConflict(id, "Gaming", isAcPower: true, out _), id);

            var candidates = EliminationTestData.NewlyEliminatedCoreIds.Select(id => new OptimizationCandidateDto
            {
                CandidateId = id,
                TargetType = "KernelSetting",
                TargetIdentifier = "HKLM\\SYSTEM\\Test\\" + id,
                Category = "System Performance",
                Classification = "Recommended",
                IsSelected = true
            }).ToList();

            BiosOptimizer.Core.V4.Architecture.UniversalEligibilityEngine.Instance.EvaluateEligibility(candidates, "Gaming", isCustomSelection: true);
            Assert.All(candidates, c =>
            {
                Assert.False(c.IsSelected, c.CandidateId);
                Assert.Equal(OptimizationEligibilityStatus.PROTECTED_BY_POLICY, c.EligibilityStatus);
                Assert.Equal("NotApplicable", c.Classification);
            });
        }

        [Fact]
        public async Task MaximumPerformancePlanner_NeverSelectsNewlyEliminatedCandidates()
        {
            var plan = await new MaximumPerformancePlanner().GeneratePlanAsync(passNumber: 1, workloadProfile: "Unified");
            foreach (var id in OptimizationConflictEngine.EliminatedCandidateIds)
            {
                var c = plan.Candidates.SingleOrDefault(x => x.CandidateId == id);
                if (c != null)
                {
                    Assert.False(c.IsSelected, $"Planner auto-selected eliminated candidate '{id}'.");
                    Assert.False(c.IsActionable && c.EligibilityStatus == OptimizationEligibilityStatus.ELIGIBLE, id);
                }
            }
        }

        [Theory]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Executive\AdditionalWorkerThreads", "16")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Executive\AdditionalCriticalWorkerThreads", "2")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Kernel\DpcWatchdogPeriod", "30000")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DisablePagingCombining", "1")]
        [InlineData(@"HKCU\Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications\GlobalUserDisabled", "1")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity\Enabled", "0")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000\LargeMemoryRange", "1")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\TCPNoDelay", "1")]
        public void SetRegistryValueHandler_BlocksProfileRoutesToEliminatedTargets(string target, string value)
        {
            Assert.True(HardProtectRegistry.IsRegressiveRegistryWrite(target, value, out _), target);
            var handler = new SetRegistryValueHandler(new ThrowingRegistryManager());
            var entry = new OptimizationEntry { Id = "elim.test", DisplayName = "t", Category = "Registry", Action = "SetRegistryValue", Target = target, Value = value };
            Assert.Equal(TargetState.Protected, handler.CheckAvailability(entry, new EnvironmentContext()));
            Assert.Equal(ResultStatus.Protected, handler.Apply(entry).Status);
        }

        [Theory]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{11111111-2222-3333-4444-555555555555}\TCPNoDelay", "1")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{11111111-2222-3333-4444-555555555555}\TcpAckFrequency", "1")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\PriorityControl\Win32PrioritySeparation", "38")]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Services\mouclass\Parameters\MouseDataQueueSize", "100")]
        public void HardProtect_DoesNotBlockValidatedPerInterfaceOrDefaultSafeValues(string target, string value)
        {
            Assert.False(HardProtectRegistry.IsRegressiveRegistryWrite(target, value, out string reason), reason);
        }

        [Fact]
        public void EveryProfileRegistryEntry_PassesRegressiveGuard_AndSchedulingValuesAreUnified()
        {
            string profilesDir = Path.Combine(EliminationTestData.FindRepoRoot(), "profiles");
            var eliminatedIds = new HashSet<string>(OptimizationConflictEngine.EliminatedCandidateIds, StringComparer.OrdinalIgnoreCase);
            var violations = new List<string>();

            foreach (var file in Directory.GetFiles(profilesDir, "*.json", SearchOption.AllDirectories))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                    !doc.RootElement.TryGetProperty("entries", out var entries)) continue;

                foreach (var e in entries.EnumerateArray())
                {
                    string id = e.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
                    string action = e.TryGetProperty("action", out var a) ? a.GetString() ?? "" : "";
                    string target = e.TryGetProperty("target", out var t) ? t.GetString() ?? "" : "";
                    string value = e.TryGetProperty("value", out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()) : "";
                    string name = Path.GetFileName(file);

                    if (eliminatedIds.Contains(id))
                        violations.Add($"{name} still contains eliminated entry '{id}'.");
                    if (action.Equals("SetRegistryValue", StringComparison.OrdinalIgnoreCase) &&
                        HardProtectRegistry.IsRegressiveRegistryWrite(target, value, out string reason))
                        violations.Add($"{name}:{id} writes blocked target '{target}={value}': {reason}");
                    if (action.Equals("SetForegroundPriority", StringComparison.OrdinalIgnoreCase) && value is not ("38" or "24"))
                        violations.Add($"{name}:{id} Win32PrioritySeparation must be 38 (0x26) or 24 (0x18), was {value}.");
                }
            }

            Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
        }

        [Fact]
        public void Catalog_DpcWatchdogIneligible_AndDirectWritersFailClosedBeforeMutation()
        {
            var dpc = OptimizationCatalog.Instance.GetById("CPU.KERNEL_DPC_WATCHDOG_LATENCY");
            Assert.NotNull(dpc);
            Assert.Equal(OptimizationAuditStatus.NotApplicable, dpc!.Evaluator!(new HardwareSnapshot()).Status);
            Assert.False(dpc.Execute!(true).Success);
            Assert.NotNull(dpc.Rollback); // prior installs can still be restored

            var flags = BindingFlags.Static | BindingFlags.NonPublic;
            var hklm = typeof(OptimizationCatalog).GetMethod("ExecuteRegistryDword", flags)!;
            var hkcu = typeof(OptimizationCatalog).GetMethod("ExecuteRegistryCurrentUserDword", flags)!;
            var res1 = ((bool Success, string Message, object? BackupData))hklm.Invoke(null, new object[] { @"SYSTEM\CurrentControlSet\Control\Session Manager\kernel", "DistributeTimers", 1, true })!;
            var res2 = ((bool Success, string Message, object? BackupData))hkcu.Invoke(null, new object[] { @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1, true })!;
            Assert.False(res1.Success);
            Assert.False(res2.Success);
            Assert.Contains("Blocked fail-closed", res1.Message);
        }

        [Fact]
        public async Task Recommendations_And_Coordinator_DoNotRouteGlobalBackgroundAppDisable()
        {
            var recs = await MasterRecommendationEngine.Instance.GenerateRecommendationsAsync();
            Assert.DoesNotContain(recs, r => r.Id == "rec.profile.normal.bg_apps" || r.OperationId == "normal.power.background_app_throttling");
            Assert.DoesNotContain(recs, r =>
                (OptimizationConflictEngine.IsEliminatedRegressiveCandidate(r.OperationId, out _) ||
                 OptimizationConflictEngine.IsEliminatedRegressiveCandidate(r.Id, out _)) &&
                r.LifecycleState == RecommendationLifecycle.Recommended);

            var res = await MasterExecutionCoordinator.Instance.ExecuteRecommendationAsync("rec.profile.normal.bg_apps");
            Assert.False(res.Success);
        }

        private sealed class ThrowingRegistryManager : BiosOptimizer.Core.Interfaces.IRegistryManager
        {
            public RegistryValueData? ReadValue(string hive, string path, string valueName) => null;
            public bool WriteValue(string hive, string path, string valueName, object value, RegistryValueType type) => throw new InvalidOperationException("Blocked target must never reach the registry writer.");
            public bool DeleteValue(string hive, string path, string valueName) => throw new InvalidOperationException("Blocked target must never reach the registry writer.");
            public bool BackupValue(string hive, string path, string valueName, string backupFilePath) => false;
            public bool RestoreValue(string backupFilePath) => false;
        }
    }

    /// <summary>U1–U4 final remediation (unit / mocked: registry hooks, dry-run catalog, fake package manager).</summary>
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class FinalRemediationU1U4Tests
    {
        private const string GamesKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games";

        [Fact]
        public void U1_MmcssGames_SingleOwner_OnlySchedulingAndSfio_NeverPriorityOrGpuPriority()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_u1_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var writes = new List<(string SubKey, string Name, object Value)>();
            try
            {
                // Core route writes only the two owned values.
                SystemPerformanceOptimizer.ResetTestHooks();
                SystemPerformanceOptimizer.RegistryWriteHook = (sub, name, val, kind) => writes.Add((sub, name, val));
                var optimizer = new SystemPerformanceOptimizer(new V4RollbackEngine(tempDir));
                Assert.True(optimizer.ApplySingleCandidate("TUNE_CORE_AUDIO_GLITCH_RESILIENCE_LOCK", "U1", false, "Gaming"));
                var gamesWrites = writes.Where(w => w.SubKey.Equals(GamesKey, StringComparison.OrdinalIgnoreCase)).ToList();
                Assert.Equal(new[] { "SFIO Priority", "Scheduling Category" }, gamesWrites.Select(w => w.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray());
                Assert.All(gamesWrites, w => Assert.Equal("High", w.Value.ToString()));
                Assert.DoesNotContain(writes, w => w.Name is "Priority" or "GPU Priority");

                // Owner refuses the ineffective values (fails before any registry access).
                var gpu = BiosOptimizer.Core.Implementations.RegistryValues.GpuRegistryValueEngine.Instance;
                foreach (var id in new[] { "gpu.mmcss.priority", "gpu.mmcss.gpu_priority" })
                {
                    var (ok, msg) = gpu.ApplyOptimization(new BiosOptimizer.Core.Implementations.RegistryValues.GpuRegistryItem
                    {
                        Id = id,
                        RegistryPath = @"HKLM\" + GamesKey,
                        ValueName = id.EndsWith("gpu_priority") ? "GPU Priority" : "Priority",
                        TargetValueRaw = 6
                    });
                    Assert.False(ok, id);
                    Assert.Contains("Windows defaults are preserved", msg);
                }
                Assert.Equal(new[] { "gpu.mmcss.scheduling_category", "gpu.mmcss.sfio_priority" },
                    BiosOptimizer.Core.Implementations.RegistryValues.GpuRegistryValueEngine.AuthoritativeMmcssGamesItemIds);

                // Catalog route captures exactly the two values it changes (dry run: no mutation).
                var cat = OptimizationCatalog.Instance.GetById("GAMING.MMCSS_GAMES_PRIORITY")!;
                var dry = cat.Execute!(true);
                Assert.True(dry.Success);
                var keys = ((Dictionary<string, object?>)dry.BackupData!).Keys.OrderBy(k => k, StringComparer.Ordinal).ToArray();
                Assert.Equal(new[] { "SFIO Priority", "Scheduling Category" }, keys);

                // Ownership metadata is consistent with what is (not) written.
                var assignments = GlobalOptimizationRegistry.Instance.GetAllAssignments().Values;
                Assert.Equal("2", assignments.Single(a => a.CanonicalId == "opt.pro.games_priority").OptimalValue);
            }
            finally
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void U2_LargeSystemCache_HarmfulRejected_CorrectiveAllowed_DuplicateWriterBlocked_LegacyRestores()
        {
            const string Lsc = @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\LargeSystemCache";
            Assert.True(HardProtectRegistry.IsRegressiveRegistryWrite(Lsc, "1", out _));
            Assert.False(HardProtectRegistry.IsRegressiveRegistryWrite(Lsc, "0", out string r0), r0);

            // Single corrective owner: RAM.LARGE_SYSTEM_CACHE (writes 0, genuine backup/rollback/verify). Dry run only.
            var corrective = OptimizationCatalog.Instance.GetById("RAM.LARGE_SYSTEM_CACHE")!;
            Assert.True(corrective.Execute!(true).Success);
            Assert.NotNull(corrective.Rollback);
            var hklm = typeof(OptimizationCatalog).GetMethod("ExecuteRegistryDword", BindingFlags.Static | BindingFlags.NonPublic)!;
            var harmful = ((bool Success, string Message, object? BackupData))hklm.Invoke(null, new object[] { @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management", "LargeSystemCache", 1, true })!;
            Assert.False(harmful.Success);

            // The Core duplicate writer stays eliminated; ownership metadata no longer declares 1 optimal.
            Assert.True(OptimizationConflictEngine.IsEliminatedRegressiveCandidate("TUNE_REG_LARGE_SYSTEM_CACHE", out _));
            var assignments = GlobalOptimizationRegistry.Instance.GetAllAssignments().Values;
            Assert.Equal("0", assignments.Single(a => a.CanonicalId == "opt.ultimate.large_system_cache").OptimalValue);
            Assert.Equal("0", assignments.Single(a => a.CanonicalId == "opt.ultimate.disable_paging_exec").OptimalValue);

            // Legitimate restoration (independent of forward protection): EO-owned 1 -> verified original 0.
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_u2_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var rollback = new V4RollbackEngine(tempDir);
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = "OLD-U2", TargetType = "Registry", TargetIdentifier = Lsc,
                    PreviousState = "0", NewState = "1", Timestamp = DateTime.UtcNow.AddDays(-3), Restored = false
                });
                var live = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { [Lsc] = "1" };
                var opts = new LegacyRecoveryOptions
                {
                    RegistryReader = k => (true, live.TryGetValue(k, out var v) ? v : "VALUE_DID_NOT_EXIST", null),
                    RegistryWriter = (k, v, _) => { live[k] = v; return (true, v, string.Empty); },
                    AppliedStateProvider = () => Array.Empty<GlobalAppliedTargetRecord>(),
                    RegistryJournalPath = Path.Combine(tempDir, "none.jsonl"),
                    BackupTransactionsDir = Path.Combine(tempDir, "none"),
                    UpdateGlobalAppliedState = false
                };
                var report = rollback.RecoverLegacyHarmfulSettings(opts);
                Assert.Equal("0", live[Lsc]);
                Assert.Equal(LegacyRecoveryStatus.Restored, report.Items.Single(i => i.TargetIdentifier == Lsc).Status);

                // Without EO ownership a third-party "1" is never touched.
                var rollback2 = new V4RollbackEngine(Path.Combine(tempDir, "fresh"));
                live[Lsc] = "1";
                rollback2.RecoverLegacyHarmfulSettings(opts);
                Assert.Equal("1", live[Lsc]);
            }
            finally
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Theory]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\TdrDelay", "8", true)]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\TdrDelay", "15", true)]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\GraphicsDrivers\TdrDelay", "2", false)]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsMemoryUsage", "2", true)]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\NtfsMemoryUsage", "1", false)]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\MaximumTunnelEntries", "0", true)]
        [InlineData(@"HKLM\SYSTEM\CurrentControlSet\Control\FileSystem\MaximumTunnelEntries", "1024", false)]
        [InlineData(@"HKLM\SOFTWARE\Policies\Microsoft\Windows\Psched\NonBestEffortLimit", "0", true)]
        [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex", "4294967295", false)]
        public void U3_ModerateEvidenceDecisions_AreEnforcedByTheGuard(string target, string value, bool blocked)
        {
            Assert.Equal(blocked, HardProtectRegistry.IsRegressiveRegistryWrite(target, value, out _));
        }

        [Fact]
        public void U3_BlockedRoutesFailClosed_AndKeptNetworkThrottlingStillApplies()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "eo_u3_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            var writes = new List<(string SubKey, string Name, object Value)>();
            try
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                SystemPerformanceOptimizer.RegistryWriteHook = (sub, name, val, kind) => writes.Add((sub, name, val));
                var optimizer = new SystemPerformanceOptimizer(new V4RollbackEngine(tempDir));
                foreach (var id in new[] { "TUNE_CORE_GPU_TDR_DELAY_RELIABILITY_CALIBRATION", "TUNE_CORE_STORAGE_WRITE_CACHE_FLUSH_OPTIMIZE",
                                           "TUNE_CORE_STORAGE_NTFS_TUNNELING_CACHE_DISABLE", "TUNE_CORE_NETWORK_QOS_TIMING_RESOLUTION" })
                    Assert.False(optimizer.ApplySingleCandidate(id, "U3", false, "Unified"), id);
                Assert.Empty(writes);

                Assert.True(optimizer.ApplySingleCandidate("TUNE_NETWORK_THROTTLING", "U3", false, "Gaming"));
                Assert.Contains(writes, w => w.Name == "NetworkThrottlingIndex");

                var tdr = OptimizationCatalog.Instance.GetById("GPU.TDR_DELAY_EXTENSION")!;
                Assert.Equal(OptimizationAuditStatus.NotApplicable, tdr.Evaluator!(new HardwareSnapshot()).Status);
                Assert.False(tdr.Execute!(true).Success);
                Assert.NotNull(tdr.Rollback);
            }
            finally
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void U4_XboxGameBarPackageRemoval_PreservedOnEveryRoute_WhileUserChoiceRemovalsRemain()
        {
            Assert.True(BiosOptimizer.Core.Implementations.Debloat.DebloatBlocklistStore.IsDailyUsePreserved("Microsoft.XboxGamingOverlay"));
            Assert.True(BiosOptimizer.Core.Implementations.Debloat.DebloatBlocklistStore.IsDailyUsePreserved("Microsoft.XboxGamingOverlay_7.325.0.0_x64__8wekyb3d8bbwe"));
            Assert.False(BiosOptimizer.Core.Implementations.Debloat.DebloatBlocklistStore.IsDailyUsePreserved("Microsoft.YourPhone"));

            var pm = new RecordingPackageManager();
            var handler = new RemoveAppxPackageHandler(pm, new BiosOptimizer.Safety.ProtectedTargetsPolicy(), new BiosOptimizer.Safety.VerificationEngine());
            var entry = new OptimizationEntry { Id = "debloat.appx.xbox_gamebar", DisplayName = "Xbox", Category = "Bloatware", Action = "RemoveAppxPackage", Target = "Microsoft.XboxGamingOverlay", Value = "Removed" };
            Assert.Equal(TargetState.Protected, handler.CheckAvailability(entry, new EnvironmentContext()));
            Assert.Equal(ResultStatus.Protected, handler.Apply(entry).Status);
            Assert.Equal(0, pm.RemoveCalls);

            foreach (var id in new[] { "debloat.appx.xbox_gamebar", "rec.debloat.xbox_gamebar", "debloat.xbox_gamebar.safe_overlay_removal" })
                Assert.True(OptimizationConflictEngine.IsEliminatedRegressiveCandidate(id, out _), id);

            // Reversible Game DVR disable remains available with a genuine snapshot rollback.
            var dvr = OptimizationCatalog.Instance.GetById("GAMING.GAME_DVR_DISABLE");
            Assert.NotNull(dvr);
            Assert.NotNull(dvr!.Rollback);

            // Phone Link / Quick Assist stay explicit, user-selected Debloater items (not eliminated).
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(EliminationTestData.FindRepoRoot(), "profiles", "Debloat.json")));
            var ids = doc.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("id").GetString()).ToList();
            Assert.DoesNotContain("debloat.appx.xbox_gamebar", ids);
            Assert.Contains("debloat.appx.phone_link", ids);
            Assert.Contains("debloat.appx.quick_assist", ids);
            Assert.Contains("debloat.feature.gamebar_overlay_disable_preserve_gamepass", ids);
        }

        [Fact]
        public void FallbackProfiles_ContainNoEliminatedIdsOrBlockedWrites()
        {
            string missing = Path.Combine(Path.GetTempPath(), "eo_missing_profiles_" + Guid.NewGuid().ToString("N"), "none");
            var repo = new ProfileRepository(missing);
            var violations = new List<string>();
            foreach (var name in new[] { "Normal", "Pro", "Ultimate", "MaximumPerformance", "Apex", "AaaGaming", "AfterEffectsTurbo",
                                         "LowEndRescue", "TopazAI", "EmulatorMax", "BiosSafe", "Debloat" })
            {
                var profile = repo.LoadResolvedProfile(name);
                if (profile == null) continue;
                foreach (var e in profile.Entries)
                {
                    if (OptimizationConflictEngine.IsEliminatedRegressiveCandidate(e.Id, out _))
                        violations.Add($"fallback {name}: eliminated id {e.Id}");
                    if (string.Equals(e.Action, "SetRegistryValue", StringComparison.OrdinalIgnoreCase) &&
                        HardProtectRegistry.IsRegressiveRegistryWrite(e.Target ?? "", e.Value?.ToString(), out string reason))
                        violations.Add($"fallback {name}: {e.Id} {e.Target}={e.Value}: {reason}");
                }
            }
            Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
        }

        private sealed class RecordingPackageManager : IPackageManager
        {
            public int RemoveCalls;
            private readonly InstalledPackage _xbox = new()
            {
                Name = "Microsoft.XboxGamingOverlay",
                FullName = "Microsoft.XboxGamingOverlay_7.325.0.0_x64__8wekyb3d8bbwe",
                Version = "7.325.0.0",
                IsInstalledForActiveUser = true
            };
            public List<InstalledPackage> GetInstalledPackages() => new() { _xbox };
            public InstalledPackage? GetPackage(string name) => _xbox;
            public InstalledPackage? GetPackage(string name, bool activeUserOnly) => _xbox;
            public PackageStateEvaluation EvaluatePackageState(string name) => throw new InvalidOperationException("Preserved package must not be evaluated for removal.");
            public bool RemovePackage(string fullName, bool allUsers) { RemoveCalls++; return true; }
            public bool RestorePackage(string familyName) => false;
        }
    }

    [Collection("DeviceProbeTests")]
    public sealed class CompleteEliminationSession0Tests
    {
        [Fact]
        public void CatalogHkcuWriter_InSession0WithoutInteractiveUser_FailsClosedInsteadOfWritingSystemProfile()
        {
            var sim = new SimulatedDeviceAdapter();
            sim.Context.IsRunningAsSystem = true;
            sim.ActiveUserSidValue = null;
            UniversalDeviceEligibilityProbe.SetAdapter(sim);
            try
            {
                Assert.Null(Session0RegistryHelper.CreateCurrentUserSubKey(@"Software\BiosOptimizerTests\Session0Elimination", out string reason));
                Assert.False(string.IsNullOrWhiteSpace(reason));

                var hkcu = typeof(OptimizationCatalog).GetMethod("ExecuteRegistryCurrentUserDword", BindingFlags.Static | BindingFlags.NonPublic)!;
                var res = ((bool Success, string Message, object? BackupData))hkcu.Invoke(null, new object[] { @"Software\BiosOptimizerTests\Session0Elimination", "Probe", 1, false })!;
                Assert.False(res.Success);
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }
        }
    }
}
