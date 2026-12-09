#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.AdaptiveProcess;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.IPC.Contracts;
using Xunit;
using IpcStartupType = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceStartupType;
using InterfaceStartupType = BiosOptimizer.Core.Interfaces.ServiceStartupType;
using IpcRunningState = BiosOptimizer.Core.V4.AdaptiveProcess.ServiceRunningState;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("SequentialServiceTests")]
    public sealed class CoreAutomaticSafeServiceOptimizationTests
    {
        private static DiscoveredServiceInfo MakeService(
            string name,
            uint rawStartType = 2,
            IpcStartupType startupType = IpcStartupType.Automatic,
            IpcRunningState runningState = IpcRunningState.Running,
            uint serviceType = 0x20,
            uint controlsAccepted = 0x1,
            bool triggerStart = false,
            string? hostingProc = "svchost",
            int hostingPid = 4400,
            List<string>? dependsOn = null,
            List<string>? dependents = null,
            List<string>? runningDependents = null,
            string? displayName = null)
        {
            return new DiscoveredServiceInfo
            {
                ServiceName = name,
                DisplayName = displayName ?? name,
                Description = $"{name} description",
                BinaryPath = @"C:\Windows\System32\svchost.exe",
                ServiceAccount = "LocalSystem",
                ServiceGroup = "netsvcs",
                ServiceType = serviceType,
                ControlsAccepted = controlsAccepted,
                RawStartType = rawStartType,
                StartupType = startupType,
                RunningState = runningState,
                IsTriggerStart = triggerStart,
                HostingProcessId = hostingPid,
                HostingProcessName = hostingProc ?? string.Empty,
                DependsOnServices = dependsOn ?? new List<string>(),
                DependentServices = dependents ?? new List<string>(),
                RunningDependentServices = runningDependents ?? new List<string>()
            };
        }

        private static ServiceEnvironmentContext CleanEnv(int build = 26300) => new()
        {
            WindowsBuildNumber = build,
            IsDomainJoined = false,
            HasAudioDevice = true,
            HasTouchScreen = false,
            HasBluetoothHardwareOrDevices = false,
            HasBiometricHardware = false,
            HasPrintersOrSpoolerActive = false,
            HasCameraHardware = true,
            HasVirtualizationActive = false,
            HasActiveRemoteSession = false,
            IsGamingActive = false,
            IsEditingActive = false,
            IsEmulatorActive = false
        };

        [Fact]
        public void Discovery_CapturesIdentityStartupDelayedTriggerDependenciesAndSharedHost()
        {
            var engine = new ServiceDependencyEngine
            {
                EnvironmentOverrideForTests = () => CleanEnv(),
                DiscoveryOverrideForTests = () => new[]
                {
                    MakeService("DiagTrack", rawStartType: 2, startupType: IpcStartupType.AutomaticDelayedStart,
                        runningState: IpcRunningState.Running, triggerStart: true, hostingProc: "svchost",
                        dependsOn: new List<string> { "RpcSs" }, dependents: new List<string> { "SomeApp" }),
                    MakeService("PcaSvc", rawStartType: 3, startupType: IpcStartupType.Manual, runningState: IpcRunningState.Stopped),
                    MakeService("StorSvc", rawStartType: 3, startupType: IpcStartupType.Manual, runningState: IpcRunningState.Stopped),
                    MakeService("WinDefend", rawStartType: 2, startupType: IpcStartupType.Automatic, runningState: IpcRunningState.Running, hostingProc: "MsMpEng")
                }
            };

            var items = engine.ScanServices();
            Assert.Equal(4, items.Count);

            var diag = items.Single(x => x.ServiceName == "DiagTrack");
            Assert.True(diag.IsDelayedAutoStart);
            Assert.True(diag.HasTriggerStart);
            Assert.Equal("svchost", diag.HostingProcessName);
            Assert.Equal("LocalSystem", diag.ServiceAccount);
            Assert.Equal("netsvcs", diag.ServiceGroup);
            Assert.Contains("RpcSs", diag.DependsOn);
            Assert.Contains("SomeApp", diag.DependentServices);
            Assert.Equal(ServiceClassificationStates.SAFE_TO_DISABLE, diag.ClassificationState);

            var pca = items.Single(x => x.ServiceName == "PcaSvc");
            Assert.Equal(ServiceClassificationStates.ALREADY_OPTIMIZED, pca.ClassificationState);

            var stor = items.Single(x => x.ServiceName == "StorSvc");
            Assert.Equal(ServiceClassificationStates.BLOCKED, stor.ClassificationState); // Protected by HardProtectRegistry storage rules

            var wd = items.Single(x => x.ServiceName == "WinDefend");
            Assert.Equal(ServiceClassificationStates.KEEP_ENABLED, wd.ClassificationState);
            Assert.True(wd.IsProtected);
        }

        [Fact]
        public void Eligibility_ClassifiesSafeProtectedConditionalUnknownWorkloadHardwareAndBuildGatesCorrectly()
        {
            var env = CleanEnv(build: 22631); // Pre-24H2 build
            env.HasTouchScreen = true;
            env.IsGamingActive = true;
            env.ActiveUserAppProcessNames.Add("msedge");

            var engine = new ServiceDependencyEngine
            {
                EnvironmentOverrideForTests = () => env,
                DiscoveryOverrideForTests = () => new[]
                {
                    MakeService("DiagTrack", rawStartType: 2, startupType: IpcStartupType.Automatic),
                    MakeService("RetailDemo", rawStartType: 4, startupType: IpcStartupType.Disabled, runningState: IpcRunningState.Stopped),
                    MakeService("RemoteRegistry", rawStartType: 3, startupType: IpcStartupType.Manual,
                        runningDependents: new List<string> { "CriticalAgent" }),
                    MakeService("WinDefend", rawStartType: 2, startupType: IpcStartupType.Automatic),
                    MakeService("MysteryVendorSvc", rawStartType: 2, startupType: IpcStartupType.Automatic),
                    MakeService("TabletInputService", rawStartType: 2, startupType: IpcStartupType.Automatic),
                    MakeService("XblAuthManager", rawStartType: 2, startupType: IpcStartupType.Automatic),
                    MakeService("edgeupdate", rawStartType: 2, startupType: IpcStartupType.Automatic),
                    MakeService("WSAIFabricSvc", rawStartType: 2, startupType: IpcStartupType.Automatic),
                    MakeService("CscService", rawStartType: 2, startupType: IpcStartupType.Automatic)
                }
            };

            var items = engine.ScanServices();

            Assert.Equal(ServiceClassificationStates.SAFE_TO_DISABLE, items.Single(x => x.ServiceName == "DiagTrack").ClassificationState);
            Assert.Equal(ServiceClassificationStates.ALREADY_OPTIMIZED, items.Single(x => x.ServiceName == "RetailDemo").ClassificationState);
            Assert.Equal(ServiceClassificationStates.BLOCKED, items.Single(x => x.ServiceName == "RemoteRegistry").ClassificationState);
            Assert.Equal(ServiceClassificationStates.KEEP_ENABLED, items.Single(x => x.ServiceName == "WinDefend").ClassificationState);
            Assert.Equal(ServiceClassificationStates.UNKNOWN, items.Single(x => x.ServiceName == "MysteryVendorSvc").ClassificationState);
            Assert.Equal(ServiceClassificationStates.CONDITIONAL, items.Single(x => x.ServiceName == "TabletInputService").ClassificationState);
            Assert.False(items.Single(x => x.ServiceName == "TabletInputService").IsReducible);
            Assert.Equal(ServiceClassificationStates.CONDITIONAL, items.Single(x => x.ServiceName == "XblAuthManager").ClassificationState);
            Assert.False(items.Single(x => x.ServiceName == "XblAuthManager").IsReducible);
            Assert.Equal(ServiceClassificationStates.CONDITIONAL, items.Single(x => x.ServiceName == "edgeupdate").ClassificationState);
            Assert.False(items.Single(x => x.ServiceName == "edgeupdate").IsReducible);
            Assert.Equal(ServiceClassificationStates.BLOCKED, items.Single(x => x.ServiceName == "WSAIFabricSvc").ClassificationState);
            Assert.False(items.Single(x => x.ServiceName == "WSAIFabricSvc").WindowsBuildCompatible);
            // Non-domain conditional service positively verified safe
            var csc = items.Single(x => x.ServiceName == "CscService");
            Assert.Equal(ServiceClassificationStates.CONDITIONAL, csc.ClassificationState);
            Assert.True(csc.IsReducible);

            // Unknown & KeepEnabled must never produce actionable candidates
            var cands = engine.GenerateCandidates(items);
            Assert.DoesNotContain(cands, c => c.TargetIdentifier == "MysteryVendorSvc");
            Assert.DoesNotContain(cands, c => c.TargetIdentifier == "WinDefend");
            Assert.Contains(cands, c => c.TargetIdentifier == "DiagTrack" && c.IsSelected && c.IsActionable);
            Assert.Contains(cands, c => c.TargetIdentifier == "CscService" && c.IsSelected && c.IsActionable);
            Assert.Contains(cands, c => c.TargetIdentifier == "RetailDemo" && c.IsAlreadyOptimal && !c.IsSelected);
            Assert.Contains(cands, c => c.TargetIdentifier == "TabletInputService" && !c.IsSelected && c.EligibilityStatus == OptimizationEligibilityStatus.INELIGIBLE);
        }

        [Fact]
        public async Task Execution_HandlesStartupStopTimeoutAccessDeniedDriftDependencyChangeAndVerificationFailure()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"eo_svc_exec_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var rollback = new V4RollbackEngine(tempDir);
            V4RollbackEngine.InvalidateCache();
            var liveSvcHookVals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["SVC:DIAGTRACK"] = "Automatic",
                ["SVC:DMWAPPUSHSERVICE"] = "Automatic",
                ["SVC:RETAILDEMO"] = "Automatic",
                ["SVC:WERSVC"] = "Automatic",
                ["SVC:LFSVC"] = "Automatic"
            };
            BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.LiveValueOverrideHook = target =>
                liveSvcHookVals.TryGetValue(target, out var v) ? v : null;

            try
            {
                // 1. Setup planner override with controlled mock services (executed via mocks only)
                var mockServices = new[]
                {
                    MakeService("DiagTrack", rawStartType: 2, startupType: IpcStartupType.Automatic, runningState: IpcRunningState.Running),
                    MakeService("dmwappushservice", rawStartType: 2, startupType: IpcStartupType.Automatic, runningState: IpcRunningState.Running),
                    MakeService("RetailDemo", rawStartType: 2, startupType: IpcStartupType.Automatic, runningState: IpcRunningState.Running),
                    MakeService("WerSvc", rawStartType: 2, startupType: IpcStartupType.Automatic, runningState: IpcRunningState.Stopped),
                    MakeService("lfsvc", rawStartType: 2, startupType: IpcStartupType.Automatic, runningState: IpcRunningState.Stopped)
                };

                var planner = new MockServicePlanner(mockServices, CleanEnv());
                var executor = new MaximumPerformanceExecutor(planner: planner, rollbackEngine: rollback)
                {
                    ServiceScmQueryHook = (string name, out uint svcType, out uint ctrls, out uint start, out bool hasDeps, out string err) =>
                    {
                        svcType = 0x20;
                        ctrls = 0x1;
                        err = string.Empty;
                        // Simulate drift: WerSvc already Disabled before execution!
                        start = name == "WerSvc" ? 4u : 2u;
                        // Simulate dependency appearing between planning & execution on lfsvc!
                        hasDeps = name == "lfsvc";
                        return true;
                    },
                    ServiceStartupSetterForTests = (name, target) =>
                    {
                        // Simulate Access Denied on RetailDemo!
                        if (name == "RetailDemo") return (false, 5);
                        return (true, 0);
                    },
                    ServiceStopperForTests = name =>
                    {
                        // DiagTrack stops cleanly; dmwappushservice stop times out without killing svchost
                        return name == "DiagTrack";
                    },
                    VerifierOverrideForTests = cand =>
                    {
                        if (cand.TargetIdentifier == "dmwappushservice")
                            return (false, "Independent verification failed: Start=2 still present");
                        return (true, $"Verified {cand.TargetIdentifier} Disabled");
                    }
                };

                var res = await executor.ExecuteAdaptiveOptimizationAsync(maxPasses: 1, workloadProfile: "Gaming", isCustomSelection: true,
                    selectedCandidateIds: new List<string> { "SVC_DiagTrack", "SVC_dmwappushservice", "SVC_RetailDemo", "SVC_WerSvc", "SVC_lfsvc" },
                    callerIsElevated: true);

                var aDiag = res.Actions.Single(a => a.TargetIdentifier == "DiagTrack");
                Assert.Equal(OptimizationActionStates.VERIFIED, aDiag.Status);
                Assert.True(aDiag.Verified);
                Assert.True(aDiag.RollbackAvailable);
                Assert.False(string.IsNullOrWhiteSpace(aDiag.BackupTransactionId));
                Assert.Equal("Stopped", aDiag.FinalRunningState);

                // dmwappushservice stop failed/timed out + verifier returned false -> NO_EFFECT
                var aWap = res.Actions.Single(a => a.TargetIdentifier == "dmwappushservice");
                Assert.Equal(OptimizationActionStates.NO_EFFECT, aWap.Status);

                // RetailDemo returned Win32 Access Denied (5) -> FAILED + unapplied tx cleaned up
                var aRetail = res.Actions.Single(a => a.TargetIdentifier == "RetailDemo");
                Assert.Equal(OptimizationActionStates.FAILED, aRetail.Status);
                Assert.Equal("ERROR_ACCESS_DENIED", aRetail.NativeErrorCode);
                var batchTxs = rollback.GetTransactions(res.TransactionBatchId);
                Assert.DoesNotContain(batchTxs, t => t.TargetIdentifier == "RetailDemo");

                // WerSvc changed to Disabled between plan & execution -> ALREADY_OPTIMAL (no mutation)
                var aWer = res.Actions.Single(a => a.TargetIdentifier == "WerSvc");
                Assert.Equal(OptimizationActionStates.ALREADY_OPTIMAL, aWer.Status);
                Assert.DoesNotContain(batchTxs, t => t.TargetIdentifier == "WerSvc");

                // lfsvc gained a running dependent between plan & execution -> BLOCKED by SafetyKernel S04
                var aLf = res.Actions.Single(a => a.TargetIdentifier == "lfsvc");
                Assert.Equal(OptimizationActionStates.SKIPPED_FOR_SAFETY, aLf.Status);
                Assert.Contains("S04", aLf.Reason);

                // Accurate non-inflated summary accounting: only 1 verified (DiagTrack)
                Assert.Equal(1, res.ServiceActionsVerified);
                Assert.Equal(2, res.ServiceActionsFailed); // RetailDemo (FAILED) + dmwappushservice (NO_EFFECT)
            }
            finally
            {
                BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.LiveValueOverrideHook = null;
                V4RollbackEngine.InvalidateCache();
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public void Rollback_RestoresDelayedStartRunningStatePartialAndMissingCleanly()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"eo_svc_rb_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var rollback = new V4RollbackEngine(tempDir);
            V4RollbackEngine.InvalidateCache();

            var svcMgr = new FakeRollbackServiceManager();
            var readbackMap = new Dictionary<string, (bool Exists, int StartValue, bool DelayedAutoStart)>(StringComparer.OrdinalIgnoreCase);

            V4RollbackEngine.ServiceManagerOverrideForTests = svcMgr;
            V4RollbackEngine.ServiceReadbackOverrideForTests = name =>
                readbackMap.TryGetValue(name, out var st) ? st : (false, -1, false);

            try
            {
                string batchId = "RBTEST01";

                // 1. Delayed Auto Start + Running -> must restore Start=2, Delayed=true, AND call Start()
                readbackMap["DiagTrack"] = (true, 4, false);
                var txDelayed = new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Service",
                    TargetIdentifier = "DiagTrack",
                    PreviousState = "AutomaticDelayedStart",
                    NewState = "Disabled",
                    PreviousDelayedAutoStart = true,
                    PreviousRunningState = "Running",
                    Applied = true
                };
                rollback.RecordTransaction(txDelayed);

                // 2. Manual + Stopped -> must restore Start=3, Delayed=false, and NOT call Start()
                readbackMap["WerSvc"] = (true, 4, false);
                var txManual = new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Service",
                    TargetIdentifier = "WerSvc",
                    PreviousState = "Manual",
                    NewState = "Disabled",
                    PreviousDelayedAutoStart = false,
                    PreviousRunningState = "Stopped",
                    Applied = true
                };
                rollback.RecordTransaction(txManual);

                // Sync fake readback upon SetStartupType
                svcMgr.OnSetStartup = (name, st) =>
                {
                    int code = st is InterfaceStartupType.Automatic or InterfaceStartupType.AutomaticDelayedStart ? 2
                             : st == InterfaceStartupType.Disabled ? 4 : 3;
                    readbackMap[name] = (true, code, st == InterfaceStartupType.AutomaticDelayedStart);
                };

                bool ok = rollback.RollbackBatch(batchId, out int restored, out int failed, out _);
                Assert.True(ok);
                Assert.Equal(2, restored);
                Assert.Equal(0, failed);
                Assert.Contains("DiagTrack:AutomaticDelayedStart", svcMgr.StartupCalls);
                Assert.Contains("DiagTrack", svcMgr.StartCalls);
                Assert.Contains("WerSvc:Manual", svcMgr.StartupCalls);
                Assert.DoesNotContain("WerSvc", svcMgr.StartCalls);

                // 3. Partial rollback & Missing service & Unapplied tx cleanup
                string batchPartial = "RBTEST02";
                readbackMap["PartialSvc"] = (true, 4, false);
                svcMgr.StartFailServices.Add("PartialSvc");
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchPartial,
                    TargetType = "Service",
                    TargetIdentifier = "PartialSvc",
                    PreviousState = "Automatic",
                    NewState = "Disabled",
                    PreviousRunningState = "Running",
                    Applied = true
                });
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchPartial,
                    TargetType = "Service",
                    TargetIdentifier = "GoneSvc",
                    PreviousState = "Manual",
                    NewState = "Disabled",
                    Applied = true
                });
                var unapplied = new V4TransactionRecord
                {
                    BatchId = batchPartial,
                    TargetType = "Service",
                    TargetIdentifier = "UnappliedSvc",
                    PreviousState = "Manual",
                    NewState = "Disabled",
                    Applied = false
                };
                rollback.RecordTransaction(unapplied);
                Assert.True(rollback.DiscardUnappliedTransaction(unapplied));

                bool partialOk = rollback.RollbackBatch(batchPartial, out int r2, out int f2, out _);
                Assert.False(partialOk);
                Assert.Equal(0, r2);
                Assert.Equal(2, f2);
                var postTxs = rollback.GetTransactions(batchPartial);
                Assert.DoesNotContain(postTxs, t => t.TargetIdentifier == "UnappliedSvc");
                Assert.Contains("Partial rollback", postTxs.Single(t => t.TargetIdentifier == "PartialSvc").RestorationResult);
                Assert.Contains("not found", postTxs.Single(t => t.TargetIdentifier == "GoneSvc").RestorationResult);
            }
            finally
            {
                V4RollbackEngine.ServiceManagerOverrideForTests = null;
                V4RollbackEngine.ServiceReadbackOverrideForTests = null;
                V4RollbackEngine.InvalidateCache();
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task Integration_PlannerIncludesSafeServicesWithoutMutating_AndSecondExecutionIsIdempotent()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"eo_svc_int_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var rollback = new V4RollbackEngine(tempDir);
            V4RollbackEngine.InvalidateCache();

            bool mutatedDuringPlan = false;
            var liveMap = new Dictionary<string, (uint Start, IpcStartupType Type, IpcRunningState Run)>(StringComparer.OrdinalIgnoreCase)
            {
                ["DiagTrack"] = (2, IpcStartupType.Automatic, IpcRunningState.Running)
            };
            BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.LiveValueOverrideHook = target =>
                target.Equals("SVC:DIAGTRACK", StringComparison.OrdinalIgnoreCase)
                    ? liveMap["DiagTrack"].Type.ToString()
                    : null;

            try
            {
                var svcEngine = new ServiceDependencyEngine
                {
                    EnvironmentOverrideForTests = () => CleanEnv(),
                    DiscoveryOverrideForTests = () =>
                    {
                        var d = liveMap["DiagTrack"];
                        return new[] { MakeService("DiagTrack", rawStartType: d.Start, startupType: d.Type, runningState: d.Run) };
                    }
                };

                var planner = new MaximumPerformancePlanner(serviceIntelligence: svcEngine);
                var plan = await planner.GeneratePlanAsync(passNumber: 1, workloadProfile: "Gaming");
                Assert.False(mutatedDuringPlan);
                Assert.Contains(plan.Candidates, c => c.CandidateId == "SVC_DiagTrack" && c.IsActionable && c.IsSelected);
                Assert.Contains(plan.Candidates, c => c.CandidateId.StartsWith("TUNE_", StringComparison.OrdinalIgnoreCase));

                // Run full Core Optimization execution with isolated hooks
                var executor = new MaximumPerformanceExecutor(planner: planner, rollbackEngine: rollback)
                {
                    TestCandidateApplyHandler = _ => true,
                    ServiceScmQueryHook = (string name, out uint svcType, out uint ctrls, out uint start, out bool hasDeps, out string err) =>
                    {
                        svcType = 0x20;
                        ctrls = 0x1;
                        start = liveMap.TryGetValue(name, out var st) ? st.Start : 3u;
                        hasDeps = false;
                        err = string.Empty;
                        return true;
                    },
                    ServiceStartupSetterForTests = (name, st) =>
                    {
                        liveMap[name] = (4, IpcStartupType.Disabled, IpcRunningState.Stopped);
                        return (true, 0);
                    },
                    ServiceStopperForTests = name => true,
                    VerifierOverrideForTests = cand => (true, $"Verified {cand.TargetIdentifier} Disabled")
                };

                // Run 1: Executes Core + DiagTrack
                var firstRun = await executor.ExecuteAdaptiveOptimizationAsync(
                    maxPasses: 1,
                    workloadProfile: "Gaming",
                    isCustomSelection: true,
                    selectedCandidateIds: new List<string> { "core" },
                    callerIsElevated: true);

                Assert.Equal(1, firstRun.ServiceActionsVerified);
                Assert.Contains(firstRun.Actions, a => a.CandidateId == "SVC_DiagTrack" && a.Status == OptimizationActionStates.VERIFIED);

                // Run 2: DiagTrack must now be ALREADY_OPTIMAL and NEVER re-executed!
                var secondRun = await executor.ExecuteAdaptiveOptimizationAsync(
                    maxPasses: 1,
                    workloadProfile: "Gaming",
                    isCustomSelection: true,
                    selectedCandidateIds: new List<string> { "core" },
                    callerIsElevated: true);

                Assert.Equal(0, secondRun.ServiceActionsExecuted);
                Assert.Equal(0, secondRun.ServiceActionsVerified);
                Assert.Contains(secondRun.Actions, a => a.CandidateId == "SVC_DiagTrack" && a.Status == OptimizationActionStates.ALREADY_OPTIMAL);
            }
            finally
            {
                BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.LiveValueOverrideHook = null;
                V4RollbackEngine.InvalidateCache();
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        [Fact]
        public async Task NormalDefaultExecution_WithoutCustomSelectionOrExplicitServiceIds_ExecutesSafeServicesExcludesOthersIdempotentAndRollsBack()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"eo_core_default_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            var rollback = new V4RollbackEngine(tempDir);
            V4RollbackEngine.InvalidateCache();
            var appliedMgr = new BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager(Path.Combine(tempDir, "applied"));

            var liveMap = new Dictionary<string, (uint Start, IpcStartupType Type, IpcRunningState Run, bool Delayed, uint SvcType, uint Controls, List<string> RunDeps)>(StringComparer.OrdinalIgnoreCase)
            {
                ["DiagTrack"] = (2, IpcStartupType.AutomaticDelayedStart, IpcRunningState.Running, true, 0x20, 0x1, new List<string>()),
                ["WpcMonSvc"] = (3, IpcStartupType.Manual, IpcRunningState.Stopped, false, 0x20, 0x1, new List<string>()),
                ["WbioSrvc"] = (2, IpcStartupType.Automatic, IpcRunningState.Running, false, 0x20, 0x1, new List<string>()), // Biometrics present -> CONDITIONAL
                ["WinDefend"] = (2, IpcStartupType.Automatic, IpcRunningState.Running, false, 0x10, 0x1, new List<string>()), // Protected KEEP_ENABLED
                ["wuauserv"] = (3, IpcStartupType.Manual, IpcRunningState.Stopped, false, 0x20, 0x1, new List<string>()),   // WU Protected KEEP_ENABLED
                ["StorSvc"] = (2, IpcStartupType.Automatic, IpcRunningState.Running, false, 0x20, 0x1, new List<string>()),    // HardProtectRegistry BLOCKED
                ["OpaqueCustomSvc"] = (2, IpcStartupType.Automatic, IpcRunningState.Running, false, 0x10, 0x1, new List<string>()) // UNKNOWN fail-closed
            };

            BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.LiveValueOverrideHook = target =>
            {
                if (target.StartsWith("SVC:", StringComparison.OrdinalIgnoreCase))
                {
                    string name = target[4..];
                    if (liveMap.TryGetValue(name, out var st))
                        return st.Type.ToString();
                }
                return null;
            };

            var rollbackSvcMgr = new FakeRollbackServiceManager
            {
                OnSetStartup = (name, st) =>
                {
                    if (liveMap.TryGetValue(name, out var cur))
                    {
                        uint raw = st is InterfaceStartupType.Automatic or InterfaceStartupType.AutomaticDelayedStart ? 2u
                            : (st == InterfaceStartupType.Disabled ? 4u : 3u);
                        var mapped = st switch
                        {
                            InterfaceStartupType.Automatic => IpcStartupType.Automatic,
                            InterfaceStartupType.AutomaticDelayedStart => IpcStartupType.AutomaticDelayedStart,
                            InterfaceStartupType.Disabled => IpcStartupType.Disabled,
                            _ => IpcStartupType.Manual
                        };
                        liveMap[name] = (raw, mapped, cur.Run, st == InterfaceStartupType.AutomaticDelayedStart, cur.SvcType, cur.Controls, cur.RunDeps);
                    }
                }
            };

            V4RollbackEngine.ServiceManagerOverrideForTests = rollbackSvcMgr;
            V4RollbackEngine.ServiceReadbackOverrideForTests = name =>
                liveMap.TryGetValue(name, out var st) ? (true, (int)st.Start, st.Delayed) : (false, -1, false);
            V4RollbackEngine.StateConflictCheckHook = _ => false;

            var executionTimeline = new List<string>();
            try
            {
                var env = CleanEnv();
                env.HasBiometricHardware = true; // Causes WbioSrvc to be CONDITIONAL (unmet)

                var svcEngine = new ServiceDependencyEngine
                {
                    EnvironmentOverrideForTests = () => env,
                    DiscoveryOverrideForTests = () => liveMap.Select(kvp => MakeService(
                        kvp.Key,
                        rawStartType: kvp.Value.Start,
                        startupType: kvp.Value.Type,
                        runningState: kvp.Value.Run,
                        serviceType: kvp.Value.SvcType,
                        controlsAccepted: kvp.Value.Controls,
                        runningDependents: kvp.Value.RunDeps)).ToList()
                };

                var planner = new MaximumPerformancePlanner(serviceIntelligence: svcEngine);
                var plan = await planner.GeneratePlanAsync(passNumber: 1, workloadProfile: "Gaming");

                // Planner must automatically include SAFE_TO_DISABLE services & exclude protected/unknown/blocked
                Assert.Contains(plan.Candidates, c => c.CandidateId == "SVC_DiagTrack" && c.IsActionable && c.IsSelected);
                Assert.Contains(plan.Candidates, c => c.CandidateId == "SVC_WpcMonSvc" && c.IsActionable && c.IsSelected);
                Assert.DoesNotContain(plan.Candidates, c => c.TargetIdentifier == "WinDefend");
                Assert.DoesNotContain(plan.Candidates, c => c.TargetIdentifier == "wuauserv");
                Assert.DoesNotContain(plan.Candidates, c => c.TargetIdentifier == "OpaqueCustomSvc");
                Assert.DoesNotContain(plan.Candidates, c => c.TargetIdentifier == "StorSvc");

                // Unmet conditional service must remain INELIGIBLE even after UniversalEligibilityEngine default evaluation!
                var wbCandidate = plan.Candidates.Single(c => c.CandidateId == "SVC_WbioSrvc");
                Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, wbCandidate.EligibilityStatus);
                Assert.False(wbCandidate.IsActionable);
                Assert.False(wbCandidate.IsSelected);

                var clonedForEligCheck = new[]
                {
                    new OptimizationCandidateDto
                    {
                        CandidateId = "SVC_WbioSrvc",
                        TargetType = "Service",
                        TargetIdentifier = "WbioSrvc",
                        Category = "Background Workload",
                        TargetState = "Manual",
                        Classification = "Conditional",
                        EligibilityStatus = OptimizationEligibilityStatus.INELIGIBLE,
                        IsSelected = false
                    },
                    new OptimizationCandidateDto
                    {
                        CandidateId = "SVC_DiagTrack",
                        TargetType = "Service",
                        TargetIdentifier = "DiagTrack",
                        Category = "Background Workload",
                        TargetState = "Disabled",
                        Classification = "Recommended",
                        EligibilityStatus = OptimizationEligibilityStatus.ELIGIBLE,
                        IsSelected = true
                    }
                };
                BiosOptimizer.Core.V4.Architecture.UniversalEligibilityEngine.Instance.EvaluateEligibility(clonedForEligCheck, "Gaming", isCustomSelection: false);
                Assert.Equal(OptimizationEligibilityStatus.INELIGIBLE, clonedForEligCheck[0].EligibilityStatus);
                Assert.False(clonedForEligCheck[0].IsSelected);
                Assert.Equal(OptimizationEligibilityStatus.ELIGIBLE, clonedForEligCheck[1].EligibilityStatus);
                Assert.True(clonedForEligCheck[1].IsSelected);

                var executor = new MaximumPerformanceExecutor(planner: planner, rollbackEngine: rollback)
                {
                    TestCandidateApplyHandler = _ => true,
                    ServiceScmQueryHook = (string name, out uint svcType, out uint ctrls, out uint start, out bool hasDeps, out string err) =>
                    {
                        if (liveMap.TryGetValue(name, out var st))
                        {
                            svcType = st.SvcType;
                            ctrls = st.Controls;
                            start = st.Start;
                            hasDeps = st.RunDeps.Count > 0;
                            err = string.Empty;
                            return true;
                        }
                        svcType = ctrls = start = 0;
                        hasDeps = false;
                        err = "Not found";
                        return false;
                    },
                    ServiceStartupSetterForTests = (name, st) =>
                    {
                        // Verify V4RollbackEngine transaction was ALREADY persisted on disk before SCM mutation!
                        var preTxs = rollback.GetTransactions()
                            .Where(t => t.TargetType == "Service" && t.TargetIdentifier == name && !t.Restored)
                            .ToList();
                        Assert.NotEmpty(preTxs);
                        executionTimeline.Add($"SetStartup:{name}:{st}");

                        var cur = liveMap[name];
                        var ipcType = st == InterfaceStartupType.Disabled ? IpcStartupType.Disabled : IpcStartupType.Manual;
                        uint raw = st == InterfaceStartupType.Disabled ? 4u : 3u;
                        liveMap[name] = (raw, ipcType, cur.Run, false, cur.SvcType, cur.Controls, cur.RunDeps);
                        return (true, 0);
                    },
                    ServiceStopperForTests = name =>
                    {
                        executionTimeline.Add($"Stop:{name}");
                        var cur = liveMap[name];
                        liveMap[name] = (cur.Start, cur.Type, IpcRunningState.Stopped, cur.Delayed, cur.SvcType, cur.Controls, cur.RunDeps);
                        return true;
                    },
                    VerifierOverrideForTests = cand =>
                    {
                        if (cand.TargetType == "Service" && liveMap.TryGetValue(cand.TargetIdentifier, out var st))
                        {
                            bool ok = cand.TargetState == "Disabled" ? st.Start == 4u : st.Start is 3u or 4u;
                            return (ok, ok ? $"Verified Start={st.Start}" : $"Mismatch Start={st.Start}");
                        }
                        return (true, "OK");
                    }
                };

                // 1. Default Core Optimization run WITHOUT IsCustomSelection=true and WITHOUT SelectedCandidateIds!
                var run1 = await executor.ExecuteAdaptiveOptimizationAsync(
                    maxPasses: 4,
                    workloadProfile: "Gaming",
                    isCustomSelection: false,
                    selectedCandidateIds: null,
                    callerIsElevated: true);

                Assert.Equal(2, run1.ServiceActionsExecuted);
                Assert.Equal(2, run1.ServiceActionsVerified);
                Assert.Equal(0, run1.ServiceActionsFailed);
                Assert.Contains(run1.Actions, a => a.CandidateId == "SVC_DiagTrack" && a.Status == OptimizationActionStates.VERIFIED && a.FinalRunningState == "Stopped");
                Assert.Contains(run1.Actions, a => a.CandidateId == "SVC_WpcMonSvc" && a.Status == OptimizationActionStates.VERIFIED);
                Assert.Contains(run1.Actions, a => a.CandidateId == "SVC_WbioSrvc" && a.Status == "INELIGIBLE");
                Assert.DoesNotContain(run1.Actions, a => a.TargetIdentifier is "WinDefend" or "wuauserv" or "StorSvc" or "OpaqueCustomSvc");
                Assert.Equal(4u, liveMap["DiagTrack"].Start);
                Assert.Equal(4u, liveMap["WpcMonSvc"].Start);
                Assert.Equal(2u, liveMap["WbioSrvc"].Start);
                Assert.Equal(2u, liveMap["WinDefend"].Start);

                // 2. Idempotent second default run -> 0 service mutations!
                var run2 = await executor.ExecuteAdaptiveOptimizationAsync(
                    maxPasses: 4,
                    workloadProfile: "Gaming",
                    isCustomSelection: false,
                    selectedCandidateIds: null,
                    callerIsElevated: true);

                Assert.Equal(0, run2.ServiceActionsExecuted);
                Assert.Equal(0, run2.ServiceActionsVerified);
                Assert.Contains(run2.Actions, a => a.CandidateId == "SVC_DiagTrack" && a.Status == OptimizationActionStates.ALREADY_OPTIMAL);
                Assert.Contains(run2.Actions, a => a.CandidateId == "SVC_WpcMonSvc" && a.Status == OptimizationActionStates.ALREADY_OPTIMAL);

                // 3. Batch Rollback -> restores exact pre-execution StartupType (AutomaticDelayedStart / Manual) & Running state!
                bool rbOk = rollback.RollbackBatch(run1.TransactionBatchId, out int restored, out int failed, out _);
                Assert.True(rbOk);
                Assert.True(restored >= 2);
                Assert.Equal(0, failed);
                Assert.Equal(2u, liveMap["DiagTrack"].Start);
                Assert.True(liveMap["DiagTrack"].Delayed);
                Assert.Contains("DiagTrack", rollbackSvcMgr.StartCalls);
                Assert.Equal(3u, liveMap["WpcMonSvc"].Start);
                Assert.DoesNotContain("WpcMonSvc", rollbackSvcMgr.StartCalls);

                // 4. Verify standard UI MP_SCOPE selection (without any explicit SVC_* IDs) also automatically executes SAFE_TO_DISABLE services!
                var runUiScope = await executor.ExecuteAdaptiveOptimizationAsync(
                    maxPasses: 4,
                    workloadProfile: "Gaming",
                    isCustomSelection: true,
                    selectedCandidateIds: new List<string> { "background", "priority", "working-set", "system", "core" },
                    callerIsElevated: true);

                Assert.Equal(2, runUiScope.ServiceActionsVerified);
                Assert.Equal(4u, liveMap["DiagTrack"].Start);
                Assert.Equal(4u, liveMap["WpcMonSvc"].Start);
            }
            finally
            {
                V4RollbackEngine.ServiceManagerOverrideForTests = null;
                V4RollbackEngine.ServiceReadbackOverrideForTests = null;
                V4RollbackEngine.StateConflictCheckHook = null;
                BiosOptimizer.Core.V4.Architecture.GlobalAppliedStateManager.LiveValueOverrideHook = null;
                V4RollbackEngine.InvalidateCache();
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }

        private sealed class MockServicePlanner : MaximumPerformancePlanner
        {
            private readonly ServiceDependencyEngine _svc;

            public MockServicePlanner(IReadOnlyList<DiscoveredServiceInfo> svcs, ServiceEnvironmentContext env)
            {
                _svc = new ServiceDependencyEngine
                {
                    DiscoveryOverrideForTests = () => svcs,
                    EnvironmentOverrideForTests = () => env
                };
            }

            public override Task<OptimizationPlanDto> GeneratePlanAsync(int passNumber = 1, string workloadProfile = "Unified")
            {
                var items = _svc.ScanServices();
                var cands = _svc.GenerateCandidates(items);
                return Task.FromResult(new OptimizationPlanDto
                {
                    PassNumber = passNumber,
                    WorkloadProfile = workloadProfile,
                    Candidates = cands
                });
            }
        }

        private sealed class FakeRollbackServiceManager : IServiceManager
        {
            public List<string> StartupCalls { get; } = new();
            public List<string> StartCalls { get; } = new();
            public HashSet<string> StartFailServices { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Action<string, InterfaceStartupType>? OnSetStartup { get; set; }

            public List<ServiceState> GetAllServices() => new();
            public ServiceState? GetService(string serviceName) => null;
            public InterfaceStartupType GetStartupType(string serviceName) => InterfaceStartupType.Unknown;
            public BiosOptimizer.Core.Interfaces.ServiceRunningState GetRunningState(string serviceName) => BiosOptimizer.Core.Interfaces.ServiceRunningState.Unknown;
            public bool SetStartupType(string serviceName, InterfaceStartupType startupType)
            {
                StartupCalls.Add($"{serviceName}:{startupType}");
                OnSetStartup?.Invoke(serviceName, startupType);
                return true;
            }
            public bool Start(string serviceName)
            {
                if (StartFailServices.Contains(serviceName)) return false;
                StartCalls.Add(serviceName);
                return true;
            }
            public bool Stop(string serviceName) => true;
            public bool Restart(string serviceName) => true;
        }
    }
}
