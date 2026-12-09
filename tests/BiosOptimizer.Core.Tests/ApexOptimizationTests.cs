#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Apex;
using BiosOptimizer.Core.V4.Rollback;
using Xunit;

namespace BiosOptimizer.Core.Tests
{
    public class ApexOptimizationTests
    {
        private sealed class FakeProfileRepository : IProfileRepository
        {
            private readonly Dictionary<string, ProfileDef> _profiles;

            public FakeProfileRepository(Dictionary<string, ProfileDef> profiles)
            {
                _profiles = new Dictionary<string, ProfileDef>(profiles, StringComparer.OrdinalIgnoreCase);
            }

            public ProfileDef? LoadProfile(string tierId) => _profiles.TryGetValue(tierId, out var p) ? p : null;
            public ProfileDef? LoadResolvedProfile(string tierId) => LoadProfile(tierId);
            public bool ValidateProfile(ProfileDef profile) => profile != null;
        }

        private sealed class FakeActionRegistry : IActionRegistry
        {
            private readonly Dictionary<string, IActionHandler> _handlers = new(StringComparer.OrdinalIgnoreCase);
            public void RegisterHandler(IActionHandler handler) => _handlers[handler.ActionName] = handler;
            public IActionHandler? GetHandler(string actionName) => _handlers.TryGetValue(actionName, out var h) ? h : null;
        }

        private sealed class FakeActionHandler : IActionHandler
        {
            public string ActionName { get; }
            private readonly Dictionary<string, string> _liveState = new(StringComparer.OrdinalIgnoreCase);
            private readonly Func<OptimizationEntry, OptimizationResult>? _applyOverride;
            private readonly Func<OptimizationEntry, EnvironmentContext, TargetState>? _availOverride;
            public List<string> AppliedTargets { get; } = new();

            public FakeActionHandler(
                string actionName,
                IEnumerable<(string target, string current)>? initialStates = null,
                Func<OptimizationEntry, OptimizationResult>? applyOverride = null,
                Func<OptimizationEntry, EnvironmentContext, TargetState>? availOverride = null)
            {
                ActionName = actionName;
                _applyOverride = applyOverride;
                _availOverride = availOverride;
                if (initialStates != null)
                {
                    foreach (var (t, c) in initialStates) _liveState[t] = c;
                }
            }

            public void SetLiveState(string target, string value) => _liveState[target] = value;

            public TargetState CheckAvailability(OptimizationEntry entry, EnvironmentContext context)
            {
                if (_availOverride != null) return _availOverride(entry, context);
                return TargetState.Ready;
            }

            public string GetCurrentValueDisplay(OptimizationEntry entry) =>
                _liveState.TryGetValue(entry.Target, out var v) ? v : "0";

            public OptimizationResult Apply(OptimizationEntry entry)
            {
                AppliedTargets.Add(entry.Target);
                if (_applyOverride != null) return _applyOverride(entry);

                _liveState[entry.Target] = entry.Value?.ToString() ?? string.Empty;
                return new OptimizationResult
                {
                    Status = ResultStatus.Success,
                    ItemId = entry.Id,
                    ActionName = entry.Action,
                    DisplayName = entry.DisplayName,
                    Message = "Applied cleanly"
                };
            }
        }

        private static ApexHardwareProfileDto BuildBaselineHardware(bool isAdmin = true, bool win11 = true, bool x3d = false, bool nvme = true, bool hags = true) => new()
        {
            CpuName = x3d ? "AMD Ryzen 7 7800X3D" : "Intel Core i7-13700K",
            PhysicalCores = 8,
            LogicalProcessors = 16,
            IsHybridCpu = !x3d,
            IsAmdX3D = x3d,
            GpuName = "NVIDIA GeForce RTX 4070",
            VramGb = 12,
            IsDiscreteGpu = true,
            SupportsHags = hags,
            TotalRamGb = 32,
            AvailableRamGb = 20,
            HasNvmeStorage = nvme,
            IsOnAcPower = true,
            OsName = win11 ? "Windows 11 Pro" : "Windows 10 Pro",
            IsWindows11 = win11,
            IsAdministrator = isAdmin
        };

        private static OptimizationEntry MakeEntry(
            string id,
            string action,
            string target,
            object value,
            string name = "",
            string category = "CPU Scheduling",
            List<string>? os = null,
            List<ConditionDef>? conditions = null,
            string risk = "Safe") => new()
        {
            Id = id,
            DisplayName = string.IsNullOrEmpty(name) ? id : name,
            Description = $"Desc for {id}",
            Category = category,
            Action = action,
            Target = target,
            Value = value,
            ValueType = value is int or long ? "DWORD" : "String",
            Os = os ?? new List<string> { "win10", "win11" },
            Conditions = conditions ?? new List<ConditionDef>(),
            Risk = risk
        };

        // Case 1 & Case 2: Merging Normal, Pro, Ultimate, and Max Performance catalogs deduplicates overlapping operations
        // cleanly, includes unique operations from each profile, and keeps distinct actions with similar names separate.
        [Fact]
        public void CatalogMerge_UnifiesAllFourProfiles_DeduplicatesCanonicalKeys_PreservesDistinctActions()
        {
            var repo = new FakeProfileRepository(new Dictionary<string, ProfileDef>
            {
                ["Normal"] = new ProfileDef
                {
                    Id = "normal",
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("norm_only", "SetRegistryValue", @"HKLM\SOFTWARE\ApexTest\NormOnly", 1, "Norm Only"),
                        MakeEntry("shared_norm", "SetRegistryValue", @"HKLM\SOFTWARE\ApexTest\SharedKey", 1, "Shared Setting"),
                        MakeEntry("svc_timer", "SetServiceStartup", "TestSvc", "Disabled", "Shared Display Name")
                    }
                },
                ["Pro"] = new ProfileDef
                {
                    Id = "pro",
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("pro_only", "SetRegistryValue", @"HKLM\SOFTWARE\ApexTest\ProOnly", 2, "Pro Only"),
                        // Canonical duplicate via HKEY_LOCAL_MACHINE vs HKLM normalization
                        MakeEntry("shared_pro", "SetRegistryValue", @"HKEY_LOCAL_MACHINE\SOFTWARE\ApexTest\SharedKey", 2, "Shared Setting Pro"),
                        // Different action type on same target/similar display name MUST NOT collapse
                        MakeEntry("reg_timer", "SetRegistryValue", @"HKCU\Software\ApexTest\SharedDisplay", 1, "Shared Display Name")
                    }
                },
                ["Ultimate"] = new ProfileDef
                {
                    Id = "ultimate",
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("ult_only", "SetProcessPriority", "dwm.exe", "High", "DWM Priority")
                    }
                },
                ["MaximumPerformance"] = new ProfileDef
                {
                    Id = "maxperf",
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("max_only", "SetPowerPlan", "HighPerformance", "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", "Max Power Plan"),
                        MakeEntry("shared_max", "SetRegistryValue", @"HKLM\SOFTWARE\ApexTest\SharedKey", 4, "Shared Setting Max")
                    }
                }
            });

            var build = new ApexCatalogBuilder().BuildCatalog(repo);

            Assert.Equal(9, build.RawEntryCount);
            Assert.Equal(2, build.DeduplicatedCount); // shared_norm + shared_pro collapsed into shared_max
            Assert.Equal(7, build.Candidates.Count);

            var shared = Assert.Single(build.Candidates, c => c.Target.EndsWith("SharedKey", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("shared_max", shared.CandidateId); // MaximumPerformance takes precedence
            Assert.Equal("4", shared.TargetValue?.ToString());
            Assert.Contains("Normal", shared.MergedFromProfiles);
            Assert.Contains("Pro", shared.MergedFromProfiles);
            Assert.Contains("MaximumPerformance", shared.MergedFromProfiles);

            Assert.Contains(build.Candidates, c => c.CandidateId == "norm_only");
            Assert.Contains(build.Candidates, c => c.CandidateId == "pro_only");
            Assert.Contains(build.Candidates, c => c.CandidateId == "ult_only");
            Assert.Contains(build.Candidates, c => c.CandidateId == "max_only");
            Assert.Contains(build.Candidates, c => c.CandidateId == "svc_timer");
            Assert.Contains(build.Candidates, c => c.CandidateId == "reg_timer");
        }

        // Case 3: Already-optimized settings are skipped cleanly.
        [Fact]
        public async Task EvaluateAndExecute_SkipsAlreadyOptimizedItemsCleanly()
        {
            var repo = new FakeProfileRepository(new Dictionary<string, ProfileDef>
            {
                ["Normal"] = new ProfileDef
                {
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("already_ok", "SetRegistryValue", @"HKCU\Software\ApexTest\AlreadyOpt", 1, "Already Optimized Tweak")
                    }
                }
            });

            var handler = new FakeActionHandler("SetRegistryValue", new[] { (@"HKCU\Software\ApexTest\AlreadyOpt", "1") });
            var registry = new FakeActionRegistry();
            registry.RegisterHandler(handler);

            var plan = await new ApexEligibilityEvaluator().GeneratePlanAsync(
                new ApexExecutionOptions(), repo, registry, BuildBaselineHardware());

            var cand = Assert.Single(plan.Candidates);
            Assert.Equal(ApexEligibilityStates.AlreadyOptimized, cand.EligibilityStatus);
            Assert.False(cand.IsEligible);

            var exec = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                new ApexExecutionOptions(), CancellationToken.None, null, null, repo, registry, BuildBaselineHardware());

            Assert.Empty(handler.AppliedTargets);
            Assert.Equal(1, exec.ActionsAlreadyOptimal);
            Assert.Equal(0, exec.ActionsExecuted);
            Assert.Equal("ALREADY_OPTIMAL", exec.Status);
        }

        // Case 4: Unsupported hardware/OS settings are tagged UNSUPPORTED and never executed.
        [Fact]
        public async Task Evaluate_TagsUnsupportedHardwareAndOsCorrectly_AndNeverExecutes()
        {
            var repo = new FakeProfileRepository(new Dictionary<string, ProfileDef>
            {
                ["Normal"] = new ProfileDef
                {
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("win11_only", "SetRegistryValue", @"HKCU\Software\ApexTest\Win11", 1, os: new List<string> { "win11" }),
                        MakeEntry("x3d_only", "SetRegistryValue", @"HKCU\Software\ApexTest\X3D", 1, "AMD 3D V-Cache Preference"),
                        MakeEntry("hags_only", "SetHags", "HardwareAcceleratedGpuScheduling", 2)
                    }
                }
            });

            var regHandler = new FakeActionHandler("SetRegistryValue");
            var hagsHandler = new FakeActionHandler("SetHags");
            var registry = new FakeActionRegistry();
            registry.RegisterHandler(regHandler);
            registry.RegisterHandler(hagsHandler);

            // Non-Win11, non-X3D, non-HAGS machine
            var hw = BuildBaselineHardware(isAdmin: true, win11: false, x3d: false, nvme: true, hags: false);
            var plan = await new ApexEligibilityEvaluator().GeneratePlanAsync(new ApexExecutionOptions(), repo, registry, hw);

            Assert.Equal(3, plan.UnsupportedCount);
            Assert.All(plan.Candidates, c => Assert.Equal(ApexEligibilityStates.Unsupported, c.EligibilityStatus));

            var exec = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                new ApexExecutionOptions(), CancellationToken.None, null, null, repo, registry, hw);
            Assert.Empty(regHandler.AppliedTargets);
            Assert.Empty(hagsHandler.AppliedTargets);
            Assert.Equal(0, exec.ActionsExecuted);
        }

        // Case 5: Safety-protected items are blocked at both plan and execution stages.
        [Fact]
        public async Task SafetyValidator_BlocksProtectedSecurityServicesPeripheralsAndHardProtectedRegistry()
        {
            var repo = new FakeProfileRepository(new Dictionary<string, ProfileDef>
            {
                ["Normal"] = new ProfileDef
                {
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("kill_defender", "SetServiceStartup", "WinDefend", "Disabled", "Disable Defender"),
                        MakeEntry("kill_audio", "SetServiceStartup", "Audiosrv", "Disabled", "Disable Audio Service"),
                        MakeEntry("disable_secboot", "SetRegistryValue", @"HKLM\SYSTEM\CurrentControlSet\Control\SecureBoot\State\UEFISecureBootEnabled", 0, "Disable SecureBoot"),
                        MakeEntry("kill_logitech", "SetServiceStartup", "LGHUBUpdaterService", "Disabled", "Kill Peripheral"),
                        MakeEntry("disable_bitlocker", "SetServiceStartup", "BDESVC", "Disabled", "Disable BitLocker"),
                        MakeEntry("kill_defender_task", "DisableScheduledTask", @"\Microsoft\Windows\Windows Defender\Windows Defender Scheduled Scan", "Disabled", "Disable Defender Scan Task")
                    }
                }
            });

            Assert.False(ApexSafetyValidator.Instance.ValidateCandidate(
                new ApexCandidateDto { CandidateId = "empty_target", ActionType = "SetRegistryValue", Target = "" }, out _));

            var svcHandler = new FakeActionHandler("SetServiceStartup");
            var regHandler = new FakeActionHandler("SetRegistryValue");
            var taskHandler = new FakeActionHandler("DisableScheduledTask");
            var registry = new FakeActionRegistry();
            registry.RegisterHandler(svcHandler);
            registry.RegisterHandler(regHandler);
            registry.RegisterHandler(taskHandler);

            var plan = await new ApexEligibilityEvaluator().GeneratePlanAsync(
                new ApexExecutionOptions(), repo, registry, BuildBaselineHardware());

            Assert.Equal(6, plan.BlockedBySafetyCount);
            Assert.All(plan.Candidates, c =>
            {
                Assert.True(c.IsProtected);
                Assert.Equal(ApexEligibilityStates.BlockedBySafety, c.EligibilityStatus);
            });

            // Even if caller explicitly passes their IDs via Custom selection, Executor MUST block them.
            var exec = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                new ApexExecutionOptions
                {
                    IsCustomSelection = true,
                    SelectedCandidateIds = plan.Candidates.Select(c => c.CandidateId).ToList()
                },
                CancellationToken.None, null, null, repo, registry, BuildBaselineHardware());

            Assert.Empty(svcHandler.AppliedTargets);
            Assert.Empty(regHandler.AppliedTargets);
            Assert.Equal(6, exec.ActionsProtected);
        }

        // Case 6: Selected eligible items invoke the executor cleanly and confirm VERIFIED on matching readback.
        [Fact]
        public async Task Execute_RespectsCustomSelection_InvokesExecutorAndVerifiesReadback()
        {
            var repo = new FakeProfileRepository(new Dictionary<string, ProfileDef>
            {
                ["Normal"] = new ProfileDef
                {
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("pick_me", "SetRegistryValue", @"HKCU\Software\ApexTest\PickMe", 1),
                        MakeEntry("skip_me", "SetRegistryValue", @"HKCU\Software\ApexTest\SkipMe", 1)
                    }
                }
            });

            var handler = new FakeActionHandler("SetRegistryValue", new[]
            {
                (@"HKCU\Software\ApexTest\PickMe", "0"),
                (@"HKCU\Software\ApexTest\SkipMe", "0")
            });
            var registry = new FakeActionRegistry();
            registry.RegisterHandler(handler);

            bool BackupOk(string batchId, out string err) { err = string.Empty; return true; }

            var exec = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                new ApexExecutionOptions
                {
                    IsCustomSelection = true,
                    SelectedCandidateIds = new List<string> { "pick_me" }
                },
                CancellationToken.None, null, null, repo, registry, BuildBaselineHardware(), BackupOk);

            Assert.True(exec.Success);
            Assert.Equal("COMPLETED", exec.Status);
            Assert.Equal(new[] { @"HKCU\Software\ApexTest\PickMe" }, handler.AppliedTargets);
            Assert.Equal(1, exec.ActionsVerified);
            Assert.Equal(0, exec.ActionsUnverified);
            var op = Assert.Single(exec.Operations);
            Assert.Equal("VERIFIED", op.CanonicalStatus);
            Assert.True(op.Verified);
        }

        // Case 7: Optimization whose command succeeds without matching real state read-back MUST be UNVERIFIED (never VERIFIED/Success).
        [Fact]
        public async Task Execute_WhenApplySucceedsButReadbackMismatches_MarksUnverifiedNotSuccess()
        {
            var repo = new FakeProfileRepository(new Dictionary<string, ProfileDef>
            {
                ["Pro"] = new ProfileDef
                {
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("silent_noop", "SetRegistryValue", @"HKCU\Software\ApexTest\SilentNoOp", 1, "Silent NoOp")
                    }
                }
            });

            // Handler claims ResultStatus.Success WITHOUT changing live state ("0" != "1")
            var handler = new FakeActionHandler(
                "SetRegistryValue",
                new[] { (@"HKCU\Software\ApexTest\SilentNoOp", "0") },
                applyOverride: e => new OptimizationResult { Status = ResultStatus.Success, ItemId = e.Id, Message = "No exception thrown" });
            var registry = new FakeActionRegistry();
            registry.RegisterHandler(handler);

            bool BackupOk(string batchId, out string err) { err = string.Empty; return true; }

            var exec = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                new ApexExecutionOptions(), CancellationToken.None, null, null, repo, registry, BuildBaselineHardware(), BackupOk);

            Assert.Equal(1, exec.ActionsUnverified);
            Assert.Equal(0, exec.ActionsVerified);
            Assert.False(exec.Success);
            var op = Assert.Single(exec.Operations);
            Assert.Equal("UNVERIFIED", op.CanonicalStatus);
            Assert.Equal("unverified", op.Status);
            Assert.False(op.Verified);
            Assert.False(op.Succeeded);
        }

        // Case 8: Partial failure reports accurate outcome counts without corrupting remaining operations.
        [Fact]
        public async Task Execute_PartialFailure_ReportsAccurateMixedCountsWithoutAbortingRemaining()
        {
            var repo = new FakeProfileRepository(new Dictionary<string, ProfileDef>
            {
                ["Ultimate"] = new ProfileDef
                {
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("good_one", "SetRegistryValue", @"HKCU\Software\ApexTest\Good1", 1),
                        MakeEntry("bad_one", "SetRegistryValue", @"HKCU\Software\ApexTest\Bad1", 1),
                        MakeEntry("good_two", "SetRegistryValue", @"HKCU\Software\ApexTest\Good2", 1)
                    }
                }
            });

            FakeActionHandler? handler = null;
            handler = new FakeActionHandler(
                "SetRegistryValue",
                new[]
                {
                    (@"HKCU\Software\ApexTest\Good1", "0"),
                    (@"HKCU\Software\ApexTest\Bad1", "0"),
                    (@"HKCU\Software\ApexTest\Good2", "0")
                },
                applyOverride: e =>
                {
                    if (e.Id == "bad_one")
                        return new OptimizationResult { Status = ResultStatus.Failed, ItemId = e.Id, Message = "Simulated access denied" };
                    handler!.SetLiveState(e.Target, e.Value?.ToString() ?? "1");
                    return new OptimizationResult { Status = ResultStatus.Success, ItemId = e.Id, Message = "OK" };
                });

            var registry = new FakeActionRegistry();
            registry.RegisterHandler(handler);
            bool BackupOk(string batchId, out string err) { err = string.Empty; return true; }

            var exec = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                new ApexExecutionOptions(), CancellationToken.None, null, null, repo, registry, BuildBaselineHardware(), BackupOk);

            Assert.Equal("PARTIALLY_COMPLETED", exec.Status);
            Assert.False(exec.Success);
            Assert.Equal(3, exec.ActionsPlanned);
            Assert.Equal(2, exec.ActionsVerified);
            Assert.Equal(1, exec.ActionsFailed);
            Assert.Equal(3, handler.AppliedTargets.Count); // good_two STILL executed after bad_one failed!
        }

        // Case 9: Backup failure aborts safely before applying changes.
        [Fact]
        public async Task Execute_WhenBackupFails_AbortsWithBackupFailedAndRunsZeroOperations()
        {
            var repo = new FakeProfileRepository(new Dictionary<string, ProfileDef>
            {
                ["MaximumPerformance"] = new ProfileDef
                {
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("never_run", "SetRegistryValue", @"HKCU\Software\ApexTest\NeverRun", 1)
                    }
                }
            });

            var handler = new FakeActionHandler("SetRegistryValue", new[] { (@"HKCU\Software\ApexTest\NeverRun", "0") });
            var registry = new FakeActionRegistry();
            registry.RegisterHandler(handler);

            bool BackupFails(string batchId, out string err)
            {
                err = "Simulated disk full on backup destination";
                return false;
            }

            var exec = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                new ApexExecutionOptions { FailIfBackupUnavailable = true },
                CancellationToken.None, null, null, repo, registry, BuildBaselineHardware(), BackupFails);

            Assert.False(exec.Success);
            Assert.Equal("BACKUP_FAILED", exec.Status);
            Assert.Contains("disk full", exec.ErrorMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(handler.AppliedTargets);
            Assert.Equal(0, exec.ActionsExecuted);
        }

        // Case 10: Rollback restores a recorded APEX batch transaction cleanly via V4RollbackEngine + RollbackOptimization.
        [Fact]
        public void RollbackOptimization_RestoresRecordedV4PowerPlanOrTransactionBatch()
        {
            string batchId = $"APEX_TEST_{Guid.NewGuid():N}";
            string tempHivePath = $@"HKCU\Software\ErrorOptimizer_ApexTest_{Guid.NewGuid():N}\TestValue";
            string subKey = tempHivePath[(tempHivePath.IndexOf('\\') + 1)..tempHivePath.LastIndexOf('\\')];
            string valueName = tempHivePath[(tempHivePath.LastIndexOf('\\') + 1)..];

            try
            {
                using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(subKey, true))
                {
                    key!.SetValue(valueName, 42, Microsoft.Win32.RegistryValueKind.DWord);
                }

                // Record original state (10) -> new state (42) under this APEX batch
                var rbEngine = new V4RollbackEngine();
                rbEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = tempHivePath,
                    PreviousState = "10",
                    NewState = "42",
                    Reason = "Unit test APEX rollback"
                });

                bool ok = ApexOptimizationExecutor.Instance.RollbackOptimization(batchId, out string summary);
                Assert.True(ok, summary);

                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey, false))
                {
                    Assert.Equal(10, Convert.ToInt32(key!.GetValue(valueName)));
                }
            }
            finally
            {
                try { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(subKey, false); } catch { }
            }
        }

        // Real Host Read-Only Check (Zero Windows Mutation): verifies real Normal/Pro/Ultimate/MaximumPerformance JSONs
        // on disk merge without errors, deduplicate overlaps, and keep safety blocks intact on the current host.
        [Fact]
        public async Task RealProfilesAndSafety_PlanAsync_NonDestructiveHostAudit()
        {
            // Use the shipped profiles directory explicitly. The process-wide ApexRuntimeServices repository is
            // reconfigured by any test that boots InProcessBackend (resolving a different profiles dir from the
            // testhost exe), and an empty profile falls back to the persisted global setting; pin both.
            // ResolveProfilesDirectory() accepts any folder holding Normal.json, so a temp "profiles" folder
            // created by a parallel test can win; require the complete shipped set instead.
            string shippedDir = null;
            for (var d = new System.IO.DirectoryInfo(AppContext.BaseDirectory); d != null && shippedDir == null; d = d.Parent)
            {
                string candidate = System.IO.Path.Combine(d.FullName, "profiles");
                if (new[] { "Normal", "Pro", "Ultimate", "MaximumPerformance" }
                    .All(n => System.IO.File.Exists(System.IO.Path.Combine(candidate, n + ".json"))))
                    shippedDir = candidate;
            }
            Assert.NotNull(shippedDir);
            var repo = new ProfileRepository(shippedDir);
            Assert.NotNull(repo.LoadProfile("Normal"));
            Assert.NotNull(repo.LoadProfile("Pro"));
            Assert.NotNull(repo.LoadProfile("Ultimate"));
            Assert.NotNull(repo.LoadProfile("MaximumPerformance"));

            var plan = await new ApexEligibilityEvaluator().GeneratePlanAsync(
                new ApexExecutionOptions { Profile = "MaximumPerformance" }, repo);

            Assert.True(plan.TotalCandidates > 50,
                $"Expected unified merged catalog > 50, got {plan.TotalCandidates} " +
                $"(profilesDir={ApexRuntimeServices.ResolveProfilesDirectory()}, " +
                $"counts={string.Join(",", plan.MergedProfileCounts.Select(kv => kv.Key + "=" + kv.Value))}, selected={plan.SelectedProfile})");
            Assert.True(plan.DeduplicatedCount > 0, "Expected duplicates collapsed across the 4 profiles");
            Assert.Equal(4, plan.MergedProfileCounts.Count);
            Assert.DoesNotContain(plan.Candidates, c =>
                c.IsEligible && (
                    c.Target.Equals("WinDefend", StringComparison.OrdinalIgnoreCase) ||
                    c.Target.Equals("Audiosrv", StringComparison.OrdinalIgnoreCase)));
        }

        [Fact]
        public void AppOwnedAiMaxPerformancePlan_SatisfiesStockUltimateAndHighTargets_ButNotBalanced()
        {
            const string aiCurrent = "Error Optimizer AI - Max Performance (a1b00001-e0e0-4000-8000-000000000001)";
            const string ultimate = "e9a42b02-d5df-448d-aa00-03f14749eb61";
            const string high = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";

            ApexCandidateDto Plan(string target) => new()
            {
                ActionType = "SetPowerPlan", Target = target, TargetValue = target, TargetValueDisplay = target
            };

            Assert.True(ApexRuntimeServices.IsCurrentValueOptimal(Plan(ultimate), aiCurrent));
            Assert.True(ApexRuntimeServices.IsCurrentValueOptimal(Plan(high), aiCurrent));

            // Never loosened: a Balanced / Power Saver plan is still not "optimal", and an unrelated current plan
            // does not get the app-owned equivalence.
            Assert.False(ApexRuntimeServices.IsCurrentValueOptimal(Plan(ultimate), "Balanced (381b4222-f694-41f0-9685-ff5bb260df2e)"));
            Assert.False(ApexRuntimeServices.IsCurrentValueOptimal(Plan(ultimate), "Power saver (a1841308-3541-4fab-bc81-f71556f20b4a)"));
            // A Balanced target is not satisfied by the performance plan equivalence (equivalence is Ultimate/High only).
            Assert.False(BiosOptimizer.Core.ActionHandlers.PowerPlanOptimizationHandler.AppOwnedPlanSatisfiesTarget(
                "a1b00001-e0e0-4000-8000-000000000001", "381b4222-f694-41f0-9685-ff5bb260df2e"));
            Assert.False(BiosOptimizer.Core.ActionHandlers.PowerPlanOptimizationHandler.AppOwnedPlanSatisfiesTarget(
                "e9a42b02-d5df-448d-aa00-03f14749eb61", high));
            Assert.False(BiosOptimizer.Core.ActionHandlers.PowerPlanOptimizationHandler.AppOwnedPlanSatisfiesTarget(null, ultimate));
        }

        [Fact]
        public void IsCurrentValueOptimal_MatchesPowerPlanNamesAndStartupDisabledStates()
        {
            var powerCand = new ApexCandidateDto
            {
                ActionType = "SetPowerPlan",
                Target = "e9a42b02-d5df-448d-aa00-03f14749eb61",
                TargetValue = "e9a42b02-d5df-448d-aa00-03f14749eb61",
                TargetValueDisplay = "e9a42b02-d5df-448d-aa00-03f14749eb61"
            };
            Assert.True(ApexRuntimeServices.IsCurrentValueOptimal(powerCand, "Ultimate Performance (12345678-1234-1234-1234-1234567890ab)"));
            Assert.False(ApexRuntimeServices.IsCurrentValueOptimal(powerCand, "Balanced (381b4222-f694-41f0-9685-ff5bb260df2e)"));

            var startupCand = new ApexCandidateDto
            {
                ActionType = "DisableStartupEntry",
                Target = "TestUpdater",
                TargetValue = "Disabled",
                TargetValueDisplay = "Disabled"
            };
            Assert.True(ApexRuntimeServices.IsCurrentValueOptimal(startupCand, "Disabled"));
            Assert.True(ApexRuntimeServices.IsCurrentValueOptimal(startupCand, "Not Found"));
            Assert.False(ApexRuntimeServices.IsCurrentValueOptimal(startupCand, "Enabled"));
        }

        // Case 11: Mutually exclusive status summary counts have zero double-counting overlap.
        [Fact]
        public async Task Plan_SummaryCountsAreMutuallyExclusiveAndSumToTotalCandidates()
        {
            var repo = new FakeProfileRepository(new Dictionary<string, ProfileDef>
            {
                ["Normal"] = new ProfileDef
                {
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("c_elig", "SetRegistryValue", @"HKCU\Software\ApexTest\Elig1", 1),
                        MakeEntry("c_opt", "SetRegistryValue", @"HKCU\Software\ApexTest\Opt1", 1),
                        MakeEntry("c_prot", "SetServiceStartup", "WinDefend", "Disabled"),
                        MakeEntry("c_unsup", "SetRegistryValue", @"HKCU\Software\ApexTest\Win11Only", 1, os: new List<string> { "win11" }),
                        MakeEntry("c_missing", "SetRegistryValue", @"HKCU\Software\ApexTest\Missing1", 1),
                        MakeEntry("c_admin", "SetRegistryValue", @"HKLM\SOFTWARE\ApexTest\AdminOnly", 1),
                        MakeEntry("c_reboot", "SetRegistryValue", @"HKCU\Software\ApexTest\RebootBlocked", 1),
                    }
                }
            });

            var regHandler = new FakeActionHandler(
                "SetRegistryValue",
                new[]
                {
                    (@"HKCU\Software\ApexTest\Elig1", "0"),
                    (@"HKCU\Software\ApexTest\Opt1", "1"),
                    (@"HKLM\SOFTWARE\ApexTest\AdminOnly", "0"),
                },
                availOverride: (entry, _) =>
                {
                    if (entry.Target.EndsWith("Missing1")) return TargetState.NotAvailable;
                    if (entry.Target.EndsWith("AdminOnly")) return TargetState.RequiresAdmin;
                    if (entry.Target.EndsWith("RebootBlocked")) return TargetState.PendingReboot;
                    return TargetState.Ready;
                });
            var svcHandler = new FakeActionHandler("SetServiceStartup");
            var registry = new FakeActionRegistry();
            registry.RegisterHandler(regHandler);
            registry.RegisterHandler(svcHandler);

            var hw = BuildBaselineHardware(isAdmin: true, win11: false);
            var plan = await new ApexEligibilityEvaluator().GeneratePlanAsync(new ApexExecutionOptions(), repo, registry, hw);

            Assert.Equal(7, plan.TotalCandidates);
            Assert.Equal(1, plan.EligibleCount);
            Assert.Equal(1, plan.AlreadyOptimalCount);
            Assert.Equal(1, plan.BlockedBySafetyCount);
            Assert.Equal(1, plan.ProtectedCount);
            Assert.Equal(1, plan.UnsupportedCount);
            Assert.Equal(1, plan.RequiresAdminCount);
            Assert.Equal(1, plan.RequiresRestartCount);
            Assert.Equal(1, plan.IneligibleCount);
            Assert.Equal(
                plan.TotalCandidates,
                plan.EligibleCount + plan.AlreadyOptimalCount + plan.BlockedBySafetyCount +
                plan.UnsupportedCount + plan.RequiresAdminCount + plan.RequiresRestartCount + plan.IneligibleCount);
        }

        // Case 12: Fake, audit/evaluation-only, malformed PowerSettings GUID, and synthetic entries are rejected cleanly.
        [Fact]
        public async Task CatalogAndEvaluator_RejectFakeEvaluationAndSyntheticEntries()
        {
            var repo = new FakeProfileRepository(new Dictionary<string, ProfileDef>
            {
                ["MaximumPerformance"] = new ProfileDef
                {
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("eval_dbx", "EvaluateDbxRevocationList", "SecureBoot", 1),
                        MakeEntry("eval_tpm", "EvaluateFirmwareTpmVersion", "TPM", 1),
                        MakeEntry("eval_s0ix", "EvaluateModernStandbyS0ix", "Sleep", 1),
                        MakeEntry("eval_pk", "EvaluatePlatformKeyStatus", "PK", 1),
                        MakeEntry("bad_guid", "SetRegistryValue", @"HKLM\SYSTEM\CurrentControlSet\Control\Power\PowerSettings\54533251-82be-4824-96c1-47b60b740d00\4b92d84ac824-4644-86a0-40113374b679\ValueMin", 0),
                        MakeEntry("typo_key", "SetRegistryValue", @"HKLM\SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\DisablePageCombining", 1),
                        MakeEntry("real_entry", "SetRegistryValue", @"HKCU\Software\ApexTest\RealOne", 1)
                    }
                }
            });

            var catalog = new ApexCatalogBuilder().BuildCatalog(repo, "MaximumPerformance");
            var only = Assert.Single(catalog.Candidates);
            Assert.Equal("real_entry", only.CandidateId);

            // Even if ValidateTargetAuthenticity is invoked directly with a synthetic/evaluation DTO, it fail-closes
            Assert.False(ApexRuntimeServices.ValidateTargetAuthenticity(
                new ApexCandidateDto { CandidateId = "x1", ActionType = "EvaluatePlatformKeyStatus", Target = "PK" },
                BuildBaselineHardware(), false, out _));

            await Task.CompletedTask;
        }

        // Case 13: ConditionEvaluator supports ram & formFactor aliases, NVIDIA/NVMe flags, and major-build parsing with UBR.
        [Fact]
        public void ConditionEvaluator_And_BuildEnvironmentContext_HandleRealHardwareAndAliases()
        {
            var hw = BuildBaselineHardware(isAdmin: true, win11: true, x3d: false, nvme: true, hags: true);
            hw.OsBuild = "26300.10075";
            hw.TotalRamGb = 16;

            var env = ApexRuntimeServices.BuildEnvironmentContext(hw, isLiveHost: false);
            Assert.Equal("NVMe", env.StorageType);
            Assert.Contains(env.Gpus, g => g.Vendor.Equals("NVIDIA", StringComparison.OrdinalIgnoreCase));

            var eval = new BiosOptimizer.Core.Implementations.ConditionEvaluator();
            Assert.True(eval.Evaluate(new List<ConditionDef> { new() { Type = "HasNvidiaGpu", Value = true } }, env));
            Assert.True(eval.Evaluate(new List<ConditionDef> { new() { Type = "StorageIsNvme", Value = true } }, env));
            Assert.True(eval.Evaluate(new List<ConditionDef> { new() { Type = "StorageIsSsd", Value = true } }, env));
            Assert.True(eval.Evaluate(new List<ConditionDef> { new() { Type = "ram", Operator = ">=", Value = "12" } }, env));
            Assert.True(eval.Evaluate(new List<ConditionDef> { new() { Type = "MinBuild", Value = "22000" } }, env));
            Assert.True(eval.Evaluate(new List<ConditionDef> { new() { Type = "formFactor", Value = "desktop" } }, env));
            Assert.False(eval.Evaluate(new List<ConditionDef> { new() { Type = "formFactor", Value = "laptop" } }, env));
        }

        // Case 14: Pre-execution live revalidation prevents execution when target becomes Optimal or Missing after planning.
        [Fact]
        public async Task Execute_LivePreExecutionRevalidation_SkipsTargetsChangedBetweenPlanAndApply()
        {
            var repo = new FakeProfileRepository(new Dictionary<string, ProfileDef>
            {
                ["Normal"] = new ProfileDef
                {
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("flipped_opt", "SetRegistryValue", @"HKCU\Software\ApexTest\FlippedOpt", 1),
                        MakeEntry("vanished", "SetRegistryValue", @"HKCU\Software\ApexTest\Vanished", 1),
                        MakeEntry("stays_elig", "SetRegistryValue", @"HKCU\Software\ApexTest\StaysElig", 1)
                    }
                }
            });

            int probeCalls = 0;
            FakeActionHandler? handler = null;
            handler = new FakeActionHandler(
                "SetRegistryValue",
                new[]
                {
                    (@"HKCU\Software\ApexTest\FlippedOpt", "0"),
                    (@"HKCU\Software\ApexTest\Vanished", "0"),
                    (@"HKCU\Software\ApexTest\StaysElig", "0")
                },
                availOverride: (entry, _) =>
                {
                    probeCalls++;
                    // On second round (Executor pre-execution check after GeneratePlanAsync), flip target state
                    if (probeCalls > 3)
                    {
                        if (entry.Target.EndsWith("FlippedOpt")) handler!.SetLiveState(entry.Target, "1");
                        if (entry.Target.EndsWith("Vanished")) return TargetState.NotAvailable;
                    }
                    return TargetState.Ready;
                });

            var registry = new FakeActionRegistry();
            registry.RegisterHandler(handler);
            bool BackupOk(string batchId, out string err) { err = string.Empty; return true; }

            var exec = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                new ApexExecutionOptions(), CancellationToken.None, null, null, repo, registry, BuildBaselineHardware(), BackupOk);

            Assert.Equal(new[] { @"HKCU\Software\ApexTest\StaysElig" }, handler.AppliedTargets);
            Assert.Equal(1, exec.ActionsVerified);
            Assert.Equal(1, exec.ActionsAlreadyOptimal);
            Assert.Equal(1, exec.ActionsSkipped);
        }

        // Case 15: RollbackAvailable is false when no genuine BackupManager/V4RollbackEngine transaction exists (e.g. transient ops).
        [Fact]
        public async Task Execute_RollbackAvailableIsTruthful_FalseWithoutRealBackupTransactions()
        {
            var repo = new FakeProfileRepository(new Dictionary<string, ProfileDef>
            {
                ["Ultimate"] = new ProfileDef
                {
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("proc_prio", "SetProcessPriority", "TestApp", "Idle", "Lower TestApp Priority")
                    }
                }
            });

            var procHandler = new FakeActionHandler("SetProcessPriority", new[] { ("TestApp", "Normal") });
            var registry = new FakeActionRegistry();
            registry.RegisterHandler(procHandler);
            bool BackupOk(string batchId, out string err) { err = string.Empty; return true; }

            var plan = await new ApexEligibilityEvaluator().GeneratePlanAsync(new ApexExecutionOptions(), repo, registry, BuildBaselineHardware());
            var cand = Assert.Single(plan.Candidates);
            Assert.False(cand.SupportsBackup);
            Assert.Equal("Transient", cand.RollbackStrategy);

            var exec = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                new ApexExecutionOptions(), CancellationToken.None, null, null, repo, registry, BuildBaselineHardware(), BackupOk);

            Assert.True(exec.Success);
            Assert.False(exec.RollbackAvailable);
        }

        // Case 16: Real host profiles have zero duplicate IDs and zero conflicting target values after merge,
        // and Disabled services never regress back to Manual.
        [Fact]
        public void RealProfiles_ZeroDuplicateIds_AndDisabledServiceSatisfiesManualInApex()
        {
            var repo = ApexRuntimeServices.GetProfileRepository();
            var builder = new ApexCatalogBuilder();
            var catalog = builder.BuildCatalog(repo, "MaximumPerformance");

            var dupIds = catalog.Candidates.GroupBy(c => c.CandidateId, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).ToList();
            Assert.Empty(dupIds);

            var dupCanonical = catalog.Candidates.GroupBy(c => c.CanonicalKey, StringComparer.OrdinalIgnoreCase)
                .Where(g => g.Count() > 1).ToList();
            Assert.Empty(dupCanonical);

            var svcCand = new ApexCandidateDto
            {
                ActionType = "SetServiceStartup",
                Target = "SensorService",
                TargetValue = "Manual",
                TargetValueDisplay = "Manual"
            };
            Assert.True(ApexRuntimeServices.IsCurrentValueOptimal(svcCand, "Disabled"));
            Assert.False(ApexRuntimeServices.IsCurrentValueOptimal(svcCand, "Automatic"));
        }

        // Case 17: Persistent post-execution rescan excludes applied target, and external revert re-enables eligibility.
        [Fact]
        public async Task Execute_ThenRescan_ExcludesAppliedUntilExternallyReverted()
        {
            var repo = new FakeProfileRepository(new Dictionary<string, ProfileDef>
            {
                ["Normal"] = new ProfileDef
                {
                    Entries = new List<OptimizationEntry>
                    {
                        MakeEntry("persist_1", "SetRegistryValue", @"HKCU\Software\ApexTest\Persist1", 1)
                    }
                }
            });

            var handler = new FakeActionHandler("SetRegistryValue", new[] { (@"HKCU\Software\ApexTest\Persist1", "0") });
            var registry = new FakeActionRegistry();
            registry.RegisterHandler(handler);
            bool BackupOk(string batchId, out string err) { err = string.Empty; return true; }

            var exec = await ApexOptimizationExecutor.Instance.ExecuteAsync(
                new ApexExecutionOptions(), CancellationToken.None, null, null, repo, registry, BuildBaselineHardware(), BackupOk);
            Assert.True(exec.Success);
            Assert.Equal(1, exec.ActionsVerified);

            // Simulate fresh service restart with a brand new evaluator instance
            var rescanAfterApply = await new ApexEligibilityEvaluator().GeneratePlanAsync(
                new ApexExecutionOptions(), repo, registry, BuildBaselineHardware());
            Assert.Equal(0, rescanAfterApply.EligibleCount);
            Assert.Equal(1, rescanAfterApply.AlreadyOptimalCount);
            Assert.Equal(ApexEligibilityStates.AlreadyOptimized, Assert.Single(rescanAfterApply.Candidates).EligibilityStatus);

            // Simulate external modification reverting live Windows state back to 0
            handler.SetLiveState(@"HKCU\Software\ApexTest\Persist1", "0");
            var rescanAfterRevert = await new ApexEligibilityEvaluator().GeneratePlanAsync(
                new ApexExecutionOptions(), repo, registry, BuildBaselineHardware());
            Assert.Equal(1, rescanAfterRevert.EligibleCount);
            Assert.Equal(0, rescanAfterRevert.AlreadyOptimalCount);
        }
    }
}
