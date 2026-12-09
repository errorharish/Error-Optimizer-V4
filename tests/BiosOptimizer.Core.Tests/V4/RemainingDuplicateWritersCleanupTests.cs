#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Profiles;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Tuning;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class RemainingDuplicateWritersCleanupTests
    {
        private static string CreateTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "eo_dup_cleanup_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void DeleteTempDir(string dir)
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, true); } catch { }
        }

        [Fact]
        public async Task NetworkOptimizerEngine_DelegatesMmcssAndThrottlingWrites_ToMachineRegistryValueEngine_WithIdempotencyAndRollback()
        {
            string tempDir = CreateTempDir();
            var fakeState = new Dictionary<string, (object? Value, RegistryValueKind Kind)>(StringComparer.OrdinalIgnoreCase)
            {
                [@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex"] = (10, RegistryValueKind.DWord),
                [@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\SystemResponsiveness"] = (20, RegistryValueKind.DWord)
            };
            var writes = new List<(string SubKey, string ValueName, object? Value)>();

            try
            {
                MachineRegistryValueEngine.ResetTestHooks();
                MachineRegistryValueEngine.SnapshotDirectoryOverrideForTests = tempDir;
                MachineRegistryValueEngine.RegistryReadHookForTests = (subKey, valName) =>
                {
                    string k = $@"{subKey}\{valName}";
                    return fakeState.TryGetValue(k, out var entry)
                        ? (true, entry.Value, entry.Kind)
                        : (false, null, RegistryValueKind.Unknown);
                };
                MachineRegistryValueEngine.RegistryWriteHookForTests = (subKey, valName, val, kind) =>
                {
                    writes.Add((subKey, valName, val));
                    fakeState[$@"{subKey}\{valName}"] = (val, kind);
                };

                var engine = new NetworkOptimizerEngine(null!);

                // 1. Apply SystemResponsiveness through Network One-Click action
                var respRes = await engine.ApplyNetworkActionDetailedAsync("net.mmcss.systemresponsiveness");
                Assert.True(respRes.Success, respRes.Message);
                Assert.Equal("OPTIMIZED", respRes.FinalState);
                Assert.Contains(writes, w => w.ValueName == "SystemResponsiveness" && Convert.ToInt32(w.Value) == 10);

                // 2. Apply NetworkThrottlingIndex through Network One-Click action
                var throttleRes = await engine.ApplyNetworkActionDetailedAsync("net.mmcss.networkthrottling");
                Assert.True(throttleRes.Success, throttleRes.Message);
                Assert.Equal("OPTIMIZED", throttleRes.FinalState);
                Assert.Contains(writes, w => w.ValueName == "NetworkThrottlingIndex" && unchecked((uint)Convert.ToInt32(w.Value)) == 0xFFFFFFFFu);

                // 3. Repeated application must be idempotent without re-writing
                int writeCountBeforeRepeat = writes.Count;
                var repeatResp = await engine.ApplyNetworkActionDetailedAsync("net.mmcss.systemresponsiveness");
                Assert.True(repeatResp.Success);
                Assert.Equal("ALREADY_OPTIMAL", repeatResp.FinalState);
                Assert.Equal(writeCountBeforeRepeat, writes.Count);

                // 4. Rollback via authoritative MachineRegistryValueEngine restores original values (20 and 10)
                var items = MachineRegistryValueEngine.Instance.ScanAllValues();
                var respItem = items.First(i => i.Id == "val.mmcss.system_responsiveness");
                var throttleItem = items.First(i => i.Id == "val.network.throttling_index");
                Assert.True(MachineRegistryValueEngine.Instance.RollbackRegistryValue(respItem, out string rb1), rb1);
                Assert.True(MachineRegistryValueEngine.Instance.RollbackRegistryValue(throttleItem, out string rb2), rb2);
                Assert.Equal(20, Convert.ToInt32(fakeState[@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\SystemResponsiveness"].Value));
                Assert.Equal(10, Convert.ToInt32(fakeState[@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex"].Value));
            }
            finally
            {
                MachineRegistryValueEngine.ResetTestHooks();
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public async Task MasterOptimizationRegistry_SeparatesMetricsOnlyDescriptors_AndDelegatesRegistryWrites()
        {
            string tempDir = CreateTempDir();
            var fakeState = new Dictionary<string, (object? Value, RegistryValueKind Kind)>(StringComparer.OrdinalIgnoreCase)
            {
                [@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex"] = (10, RegistryValueKind.DWord),
                [@"SYSTEM\CurrentControlSet\Control\PriorityControl\Win32PrioritySeparation"] = (2, RegistryValueKind.DWord)
            };
            var writes = new List<string>();

            try
            {
                MachineRegistryValueEngine.ResetTestHooks();
                MachineRegistryValueEngine.SnapshotDirectoryOverrideForTests = tempDir;
                MachineRegistryValueEngine.RegistryReadHookForTests = (subKey, valName) =>
                {
                    string k = $@"{subKey}\{valName}";
                    return fakeState.TryGetValue(k, out var entry)
                        ? (true, entry.Value, entry.Kind)
                        : (false, null, RegistryValueKind.Unknown);
                };
                MachineRegistryValueEngine.RegistryWriteHookForTests = (subKey, valName, val, kind) =>
                {
                    writes.Add(valName);
                    fakeState[$@"{subKey}\{valName}"] = (val, kind);
                };

                var reg = MasterOptimizationRegistry.Instance;
                var visualMin = reg.GetDefinition("VISUAL.MINIMIZE_ANIMATIONS");
                var ptrSpeed = reg.GetDefinition("INPUT.POINTER_SPEED_DEFAULT");
                Assert.NotNull(visualMin);
                Assert.NotNull(ptrSpeed);
                Assert.True(visualMin!.IsMetricsOnly);
                Assert.True(ptrSpeed!.IsMetricsOnly);

                // Metrics-only descriptors must never mutate in MasterProfileEngine.ExecuteItemAsync
                var metricsPlanItem = new ProfilePlanItem { Definition = visualMin, State = ApplicabilityState.Applicable };
                bool metricsExecuted = await MasterProfileEngine.Instance.ExecuteItemAsync(metricsPlanItem, "Pro");
                Assert.False(metricsExecuted);
                Assert.Contains("Metrics-only", metricsPlanItem.FailureReason, StringComparison.OrdinalIgnoreCase);

                // Delegated item NETWORK.THROTTLING_INDEX executes strictly through MachineRegistryValueEngine
                var netDef = reg.GetDefinition("NETWORK.THROTTLING_INDEX");
                Assert.NotNull(netDef);
                Assert.False(netDef!.IsMetricsOnly);
                object? backupToken = netDef.ApplyHandler();
                Assert.IsType<MachineRegistryValueItem>(backupToken);
                Assert.Contains("NetworkThrottlingIndex", writes);
                Assert.True(netDef.VerificationHandler());

                netDef.RollbackHandler?.Invoke(backupToken);
                Assert.Equal(10, Convert.ToInt32(fakeState[@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex"].Value));
            }
            finally
            {
                MachineRegistryValueEngine.ResetTestHooks();
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public async Task SystemPerformanceOptimizer_DelegatesAuthoritativeTargets_AndCoordinatesReentrancyAcrossEngines()
        {
            string tempDir = CreateTempDir();
            var fakeState = new Dictionary<string, (object? Value, RegistryValueKind Kind)>(StringComparer.OrdinalIgnoreCase)
            {
                [@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\SystemResponsiveness"] = (20, RegistryValueKind.DWord),
                [@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex"] = (10, RegistryValueKind.DWord),
                [@"SYSTEM\CurrentControlSet\Control\PriorityControl\Win32PrioritySeparation"] = (2, RegistryValueKind.DWord)
            };
            var delegatedWrites = new List<(string ValueName, int Value)>();

            try
            {
                MachineRegistryValueEngine.ResetTestHooks();
                SystemPerformanceOptimizer.ResetTestHooks();
                MachineRegistryValueEngine.SnapshotDirectoryOverrideForTests = tempDir;
                SystemPerformanceOptimizer.RouteAuthoritativeTargetsThroughOwnersEvenInTests = true;

                MachineRegistryValueEngine.RegistryReadHookForTests = (subKey, valName) =>
                {
                    string k = $@"{subKey}\{valName}";
                    return fakeState.TryGetValue(k, out var entry)
                        ? (true, entry.Value, entry.Kind)
                        : (false, null, RegistryValueKind.Unknown);
                };
                MachineRegistryValueEngine.RegistryWriteHookForTests = (subKey, valName, val, kind) =>
                {
                    delegatedWrites.Add((valName, Convert.ToInt32(val)));
                    fakeState[$@"{subKey}\{valName}"] = (val, kind);
                };

                var rollback = new V4RollbackEngine(tempDir);
                var optimizer = new SystemPerformanceOptimizer(rollback);

                // Verify shared canonical TargetExecutionCoordinator lock prevents conflicting concurrent writers,
                // while MaximumPerformanceExecutor-style outer lock handoff (acquireCoordinatorLock: false) succeeds cleanly.
                string respTarget = GlobalOptimizationRegistry.NormalizeTarget(
                    "SetRegistryValue", @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\SystemResponsiveness");
                using (var outerLease = TargetExecutionCoordinator.Instance.TryAcquire(respTarget, TimeSpan.FromSeconds(2)))
                {
                    Assert.NotNull(outerLease);

                    // Conflicting independent caller MUST be blocked while outer lease is held
                    bool blockedOnSeparateFlow = await Task.Run(() =>
                    {
                        using var contended = TargetExecutionCoordinator.Instance.TryAcquire(respTarget, TimeSpan.FromMilliseconds(40));
                        return contended == null;
                    });
                    Assert.True(blockedOnSeparateFlow, "Another async flow must not concurrently enter a held canonical target lock.");

                    // Executor holding outer lock hands off via acquireCoordinatorLock: false without deadlocking
                    Assert.True(optimizer.ApplySingleCandidate(
                        "TUNE_MMCSS_RESPONSIVENESS", "BATCH-DELEGATE-1",
                        isEmulatorActive: false, workloadProfile: "Unified", acquireCoordinatorLock: false));
                }

                // Direct non-executor calls cleanly acquire the canonical TargetExecutionCoordinator lock
                Assert.True(optimizer.ApplySingleCandidate("TUNE_NETWORK_THROTTLING", "BATCH-DELEGATE-2"));
                Assert.True(optimizer.ApplySingleCandidate("TUNE_WIN32_PRIORITY", "BATCH-DELEGATE-3", isEmulatorActive: false, workloadProfile: "VideoEditing"));

                Assert.Contains(delegatedWrites, w => w.ValueName == "SystemResponsiveness" && w.Value == 10);
                Assert.Contains(delegatedWrites, w => w.ValueName == "NetworkThrottlingIndex" && w.Value == -1);
                Assert.Contains(delegatedWrites, w => w.ValueName == "Win32PrioritySeparation" && w.Value == 24);

                // Planner must identify authoritative ownership for shared registry settings
                var planner = new MaximumPerformancePlanner();
                var plan = await planner.GeneratePlanAsync(passNumber: 1, workloadProfile: "Unified");
                var mmcssPlan = plan.Candidates.FirstOrDefault(c => c.CandidateId == "TUNE_MMCSS_RESPONSIVENESS");
                Assert.NotNull(mmcssPlan);
                Assert.Contains("MachineRegistryValueEngine", mmcssPlan!.BackendHandler, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                SystemPerformanceOptimizer.ResetTestHooks();
                MachineRegistryValueEngine.ResetTestHooks();
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public void RemoveAppxPackageHandler_IsSingleAuthoritativeGameDvrWriter_AndDebloatHasNoDuplicateGameDvrWrites()
        {
            var writes = new List<(string Hive, string SubKey, string ValueName, object? Value)>();
            try
            {
                RemoveAppxPackageHandler.GameDvrReadHookForTests = null;
                RemoveAppxPackageHandler.GameDvrWriteHookForTests = (hive, subKey, valName, val, _) =>
                {
                    writes.Add((hive, subKey, valName, val));
                };

                bool ok = RemoveAppxPackageHandler.DisableGameDvrRegistry(out string err);
                Assert.True(ok, err);
                Assert.Contains(writes, w => w.ValueName == "GameDVR_Enabled" && Convert.ToInt32(w.Value) == 0);
                Assert.Contains(writes, w => w.ValueName == "AppCaptureEnabled" && Convert.ToInt32(w.Value) == 0);
                Assert.Contains(writes, w => w.ValueName == "AllowGameDVR" && Convert.ToInt32(w.Value) == 0);

                RemoveAppxPackageHandler.GameDvrReadHookForTests = (hive, subKey, valName) => (true, 0);
                Assert.True(RemoveAppxPackageHandler.IsGameDvrDisabled());

                // Verify source-level elimination of duplicate raw GameDVR writes in DebloatEngine & MasterOptimizationRegistry
                string cur = AppContext.BaseDirectory;
                string? repoRoot = null;
                for (int i = 0; i < 8 && !string.IsNullOrWhiteSpace(cur); i++)
                {
                    if (Directory.Exists(Path.Combine(cur, "src")))
                    {
                        repoRoot = cur;
                        break;
                    }
                    cur = Directory.GetParent(cur)?.FullName ?? "";
                }
                Assert.NotNull(repoRoot);

                string debloatSrc = File.ReadAllText(Path.Combine(repoRoot!, "src", "BiosOptimizer.Core", "Implementations", "Debloat", "DebloatEngine.cs"));
                Assert.DoesNotContain("SetValue(\"AppCaptureEnabled\"", debloatSrc);
                Assert.DoesNotContain("SetValue(\"GameDVR_Enabled\"", debloatSrc);
                Assert.DoesNotContain("SetValue(\"AllowGameDVR\"", debloatSrc);

                string masterRegSrc = File.ReadAllText(Path.Combine(repoRoot!, "src", "BiosOptimizer.Core", "Implementations", "Profiles", "MasterOptimizationRegistry.cs"));
                Assert.DoesNotContain(".SetValue(", masterRegSrc);

                string netEngineSrc = File.ReadAllText(Path.Combine(repoRoot!, "src", "BiosOptimizer.Core", "Implementations", "NetworkOptimizerEngine.cs"));
                Assert.DoesNotContain("key.SetValue(\"NetworkThrottlingIndex\"", netEngineSrc);
                Assert.DoesNotContain("key.SetValue(\"SystemResponsiveness\"", netEngineSrc);

                string catalogSrc = File.ReadAllText(Path.Combine(repoRoot!, "src", "BiosOptimizer.Core", "Implementations", "OptimizationCatalog.cs"));
                Assert.DoesNotContain("ExecuteRegistryDword(@\"SYSTEM\\CurrentControlSet\\Control\\GraphicsDrivers\", \"HwSchMode\"", catalogSrc);
                Assert.DoesNotContain("ExecuteRegistryDword(@\"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Multimedia\\SystemProfile\", \"NetworkThrottlingIndex\"", catalogSrc);
                Assert.DoesNotContain("ExecuteRegistryDword(@\"SYSTEM\\CurrentControlSet\\Control\\PriorityControl\", \"Win32PrioritySeparation\"", catalogSrc);
                Assert.DoesNotContain("ExecuteRegistryDword(@\"SOFTWARE\\Microsoft\\Windows NT\\CurrentVersion\\Multimedia\\SystemProfile\", \"SystemResponsiveness\"", catalogSrc);
                Assert.DoesNotContain("CreateSubKey(@\"System\\GameConfigStore\")", catalogSrc);
            }
            finally
            {
                RemoveAppxPackageHandler.GameDvrWriteHookForTests = null;
                RemoveAppxPackageHandler.GameDvrReadHookForTests = null;
            }
        }

        [Fact]
        public void OptimizationCatalog_FiveTargetsDelegate_ThroughAuthoritativeOwners_WithDryRunVerifyAndRollback()
        {
            string tempDir = CreateTempDir();
            var fakeMachine = new Dictionary<string, (object? Value, RegistryValueKind Kind)>(StringComparer.OrdinalIgnoreCase)
            {
                [@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex"] = (10, RegistryValueKind.DWord),
                [@"SYSTEM\CurrentControlSet\Control\PriorityControl\Win32PrioritySeparation"] = (2, RegistryValueKind.DWord),
                [@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\SystemResponsiveness"] = (30, RegistryValueKind.DWord)
            };
            var machineWrites = new List<(string ValueName, int Value)>();

            var fakeGpu = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                [@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode"] = 1
            };
            var gpuWrites = new List<(string ValueName, int Value)>();

            var fakeGameDvr = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["GameDVR_Enabled"] = 1,
                ["AppCaptureEnabled"] = 1
            };
            var gameDvrWrites = new List<(string ValueName, int? Value)>();

            try
            {
                MachineRegistryValueEngine.ResetTestHooks();
                GpuRegistryValueEngine.ResetTestHooks();
                MachineRegistryValueEngine.SnapshotDirectoryOverrideForTests = tempDir;
                GpuRegistryValueEngine.SnapshotDirectoryOverrideForTests = tempDir;

                MachineRegistryValueEngine.RegistryReadHookForTests = (subKey, valName) =>
                {
                    string k = $@"{subKey}\{valName}";
                    return fakeMachine.TryGetValue(k, out var e) ? (true, e.Value, e.Kind) : (false, null, RegistryValueKind.Unknown);
                };
                MachineRegistryValueEngine.RegistryWriteHookForTests = (subKey, valName, val, kind) =>
                {
                    machineWrites.Add((valName, Convert.ToInt32(val)));
                    fakeMachine[$@"{subKey}\{valName}"] = (val, kind);
                };

                GpuRegistryValueEngine.RegistryReadHookForTests = (_, subKey, valName) =>
                {
                    string k = $@"{subKey}\{valName}";
                    return fakeGpu.TryGetValue(k, out var v) ? (true, v) : (false, null);
                };
                GpuRegistryValueEngine.RegistryWriteHookForTests = (subKey, valName, val, _) =>
                {
                    int v = Convert.ToInt32(val ?? 1);
                    gpuWrites.Add((valName, v));
                    fakeGpu[$@"{subKey}\{valName}"] = v;
                };

                RemoveAppxPackageHandler.GameDvrReadHookForTests = (_, _, valName) =>
                    fakeGameDvr.TryGetValue(valName, out int dv) ? (true, dv) : (false, null);
                RemoveAppxPackageHandler.GameDvrWriteHookForTests = (_, _, valName, val, _) =>
                {
                    int? iv = val == null ? null : Convert.ToInt32(val);
                    gameDvrWrites.Add((valName, iv));
                    if (iv.HasValue) fakeGameDvr[valName] = iv.Value;
                    else fakeGameDvr.Remove(valName);
                };

                var cat = OptimizationCatalog.Instance;

                // 1. NETWORK.DISABLE_THROTTLING_INDEX -> MachineRegistryValueEngine
                var netOpt = cat.GetById("NETWORK.DISABLE_THROTTLING_INDEX")!;
                var (netDryOk, _, _) = netOpt.Execute!(true);
                Assert.True(netDryOk);
                Assert.Empty(machineWrites);
                var (netOk, netMsg, netPrev) = netOpt.Execute!(false);
                Assert.True(netOk, netMsg);
                Assert.True(netOpt.Verify!());
                Assert.Contains(machineWrites, w => w.ValueName == "NetworkThrottlingIndex" && w.Value == -1);
                Assert.True(netOpt.Rollback!(netPrev));
                Assert.Equal(10, Convert.ToInt32(fakeMachine[@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex"].Value));

                // 2. CPU.WIN32_PRIORITY_SEPARATION -> MachineRegistryValueEngine
                var cpuOpt = cat.GetById("CPU.WIN32_PRIORITY_SEPARATION")!;
                var (cpuOk, cpuMsg, cpuPrev) = cpuOpt.Execute!(false);
                Assert.True(cpuOk, cpuMsg);
                Assert.True(cpuOpt.Verify!());
                Assert.Contains(machineWrites, w => w.ValueName == "Win32PrioritySeparation" && w.Value == 38);
                Assert.True(cpuOpt.Rollback!(cpuPrev));
                Assert.Equal(2, Convert.ToInt32(fakeMachine[@"SYSTEM\CurrentControlSet\Control\PriorityControl\Win32PrioritySeparation"].Value));

                // 3. SYSTEM.MMCSS_SYSTEM_RESPONSIVENESS_CLAMP -> MachineRegistryValueEngine
                var srOpt = cat.GetById("SYSTEM.MMCSS_SYSTEM_RESPONSIVENESS_CLAMP")!;
                var (srOk, srMsg, srPrev) = srOpt.Execute!(false);
                Assert.True(srOk, srMsg);
                Assert.True(srOpt.Verify!());
                Assert.Contains(machineWrites, w => w.ValueName == "SystemResponsiveness" && w.Value == 20);
                Assert.True(srOpt.Rollback!(srPrev));
                Assert.Equal(30, Convert.ToInt32(fakeMachine[@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\SystemResponsiveness"].Value));

                // 4. GPU.UNIVERSAL_HAGS -> GpuRegistryValueEngine (when GPU supports HAGS)
                var hagsOpt = cat.GetById("GPU.UNIVERSAL_HAGS")!;
                var hagsEval = hagsOpt.Evaluator!(null!);
                if (hagsEval.Status != OptimizationAuditStatus.Unsupported)
                {
                    var (hagsOk, hagsMsg, hagsPrev) = hagsOpt.Execute!(false);
                    Assert.True(hagsOk, hagsMsg);
                    Assert.True(hagsOpt.Verify!());
                    Assert.Contains(gpuWrites, w => w.ValueName == "HwSchMode" && w.Value == 2);
                    Assert.True(hagsOpt.Rollback!(hagsPrev));
                    Assert.Equal(1, Convert.ToInt32(fakeGpu[@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers\HwSchMode"]));
                }

                // 5. GAMING.GAME_DVR_DISABLE -> RemoveAppxPackageHandler
                var dvrOpt = cat.GetById("GAMING.GAME_DVR_DISABLE")!;
                var (dvrDryOk, _, _) = dvrOpt.Execute!(true);
                Assert.True(dvrDryOk);
                Assert.Empty(gameDvrWrites);
                var (dvrOk, dvrMsg, dvrPrev) = dvrOpt.Execute!(false);
                Assert.True(dvrOk, dvrMsg);
                Assert.True(dvrOpt.Verify!());
                Assert.Contains(gameDvrWrites, w => w.ValueName == "GameDVR_Enabled" && w.Value == 0);
                Assert.Contains(gameDvrWrites, w => w.ValueName == "AppCaptureEnabled" && w.Value == 0);
                Assert.Contains(gameDvrWrites, w => w.ValueName == "AllowGameDVR" && w.Value == 0);
                Assert.True(dvrOpt.Rollback!(dvrPrev));
                Assert.Equal(1, fakeGameDvr["GameDVR_Enabled"]);
                Assert.Equal(1, fakeGameDvr["AppCaptureEnabled"]);
            }
            finally
            {
                MachineRegistryValueEngine.ResetTestHooks();
                GpuRegistryValueEngine.ResetTestHooks();
                RemoveAppxPackageHandler.GameDvrWriteHookForTests = null;
                RemoveAppxPackageHandler.GameDvrReadHookForTests = null;
                DeleteTempDir(tempDir);
            }
        }

        [Fact]
        public async Task WindowsUpdateControlCoordinator_ProbeHook_IsIsolatedAcrossConcurrentAsyncFlows()
        {
            var t1 = Task.Run(async () =>
            {
                BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.ProbeHook = () =>
                    new BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlProbe
                    {
                        IsSupported = false,
                        StatusReason = "Flow1-Unsupported"
                    };
                await Task.Delay(35);
                var st = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.GetDebloatStatus();
                Assert.False(st.IsSupported);
                Assert.Equal("Unsupported", st.State);
                BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.ProbeHook = null;
            });

            var t2 = Task.Run(async () =>
            {
                BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.ProbeHook = () =>
                    new BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlProbe
                    {
                        IsSupported = true,
                        IsAlreadyOptimal = false,
                        ControlledServicesCount = 3,
                        AnyControlledServiceRunning = true,
                        EnabledUpdateTasksCount = 4
                    };
                await Task.Delay(35);
                var st = BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.GetDebloatStatus();
                Assert.True(st.IsSupported);
                Assert.Equal("AUTOMATIC_UPDATES_ENABLED", st.LiveStatus);
                BiosOptimizer.Core.V4.Tuning.WindowsUpdateControlCoordinator.ProbeHook = null;
            });

            await Task.WhenAll(t1, t2);
        }
    }
}
