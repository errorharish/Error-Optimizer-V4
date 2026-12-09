#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Debloat;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Debloat;
using BiosOptimizer.Detection;
using BiosOptimizer.IPC.Contracts;
using BiosOptimizer.Safety;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    internal sealed class SimulatedDeviceAdapter : IEligibilityDeviceAdapter
    {
        public DeviceOsContextSnapshot Context { get; set; } = new()
        {
            OsName = "Microsoft Windows 11 Home",
            EditionId = "Core",
            BuildNumber = 22631,
            IsElevated = true,
            IsRunningAsSystem = false,
            IsOnAcPower = true,
            IsModernStandby = false
        };

        public HashSet<string> PresentServices { get; } = new(StringComparer.OrdinalIgnoreCase) { "winmgmt", "Dnscache" };
        public HashSet<string> PresentEnumPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> PresentRegistrySubKeyParents { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Func<string, string, string?, RegistryValueKind?, bool, RegistryWriteProbeResult>? RegistryProbeOverride { get; set; }
        public Func<string, ServiceProbeResult>? ServiceProbeOverride { get; set; }
        public string? ActiveUserSidValue { get; set; } = "S-1-5-21-1000-1000-1000-1001";
        public string ActiveUserUnavailableReason { get; set; } = "No interactive console user logged in.";

        public DeviceOsContextSnapshot CaptureDeviceContext() => Context;
        public bool IsElevated() => Context.IsElevated;
        public bool IsRunningAsSystem() => Context.IsRunningAsSystem;
        public string? ResolveActiveUserSid(out string unavailableReason)
        {
            unavailableReason = ActiveUserSidValue == null ? ActiveUserUnavailableReason : string.Empty;
            return ActiveUserSidValue;
        }
        public bool IsOnAcPower() => Context.IsOnAcPower;
        public bool IsModernStandby() => Context.IsModernStandby;
        public bool HasPendingServicingReboot() => Context.HasPendingServicingReboot;

        public RegistryWriteProbeResult ProbeRegistryWrite(
            string hive,
            string subKey,
            string? valueName,
            RegistryValueKind? expectedKind = null,
            bool allowCreateSubKey = true)
        {
            if (RegistryProbeOverride != null)
                return RegistryProbeOverride(hive, subKey, valueName, expectedKind, allowCreateSubKey);

            bool requiresActive = Context.IsRunningAsSystem && hive.Equals("HKCU", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(ActiveUserSidValue);
            bool reqAdmin = !hive.Equals("HKCU", StringComparison.OrdinalIgnoreCase) && !Context.IsElevated;
            return new RegistryWriteProbeResult
            {
                Exists = true,
                KeyExists = true,
                ParentExists = true,
                CanWrite = !requiresActive && !reqAdmin,
                RequiresAdmin = reqAdmin,
                RequiresActiveUserSession = requiresActive,
                ResolvedPath = $"{hive}\\{subKey}",
                Reason = reqAdmin
                    ? $"Administrator privileges required to modify '{hive}\\{subKey}'."
                    : (requiresActive ? ActiveUserUnavailableReason : "Simulated writable key.")
            };
        }

        public ServiceProbeResult ProbeServiceAccess(string serviceName)
        {
            if (ServiceProbeOverride != null) return ServiceProbeOverride(serviceName);
            bool exists = PresentServices.Contains(serviceName);
            bool reqAdmin = exists && !Context.IsElevated;
            return new ServiceProbeResult
            {
                Exists = exists,
                StartType = exists ? 3 : null,
                CanWriteConfig = exists && !reqAdmin,
                RequiresAdmin = reqAdmin,
                Reason = !exists
                    ? $"Service '{serviceName}' not found."
                    : (reqAdmin ? $"Administrator privileges required for service '{serviceName}'." : "Writable.")
            };
        }

        public bool ServiceKeyExists(string serviceKeyName) => PresentServices.Contains(serviceKeyName);
        public bool HasEnumSubKeys(string relativeSubKeyPath) => PresentEnumPaths.Contains(relativeSubKeyPath);
        public bool HasRegistrySubKeys(string hive, string subKey, string? namePrefix = null) =>
            PresentRegistrySubKeyParents.Contains($"{hive}\\{subKey}") || PresentEnumPaths.Contains(subKey);
        public bool FileExists(string path) => false;
        public bool DirectoryExists(string path) => false;
    }

    internal sealed class SimulatedPackageManager : IPackageManager
    {
        public List<InstalledPackage> Packages { get; } = new();
        public Func<string, bool, PackageRemovalResult>? OnRemove { get; set; }

        public List<InstalledPackage> GetInstalledPackages() => Packages;
        public InstalledPackage? GetPackage(string name) => GetPackage(name, true);
        public InstalledPackage? GetPackage(string name, bool activeUserOnly) =>
            Packages.FirstOrDefault(p =>
                p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                p.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));

        public PackageStateEvaluation EvaluatePackageState(string name) => new() { PackageName = name };
        public bool RemovePackage(string fullName, bool allUsers) => RemovePackageDetailed(fullName, allUsers).VerifiedRemoved;
        public PackageRemovalResult RemovePackageDetailed(string fullName, bool allUsers) =>
            OnRemove != null
                ? OnRemove(fullName, allUsers)
                : new PackageRemovalResult(false, false, "Simulated removal failed (0x80073CFA).", "0x80073CFA", "Simulated");
        public bool RestorePackage(string familyName) => false;
    }

    [CollectionDefinition("DeviceProbeTests", DisableParallelization = true)]
    public class DeviceProbeCollectionDefinition { }

    [Collection("DeviceProbeTests")]
    public sealed class UniversalCrossDeviceEligibilityTests
    {
        [Fact]
        public void Debloater_RejectsNonRemovableFrameworkResourceSystemAppsAndDependents()
        {
            var simPkgMgr = new SimulatedPackageManager();
            simPkgMgr.Packages.AddRange(new[]
            {
                new InstalledPackage { Name = "Microsoft.DesktopAppInstaller", FullName = "Microsoft.DesktopAppInstaller_1.22_x64", IsNonRemovable = true, IsInstalledForActiveUser = true },
                new InstalledPackage { Name = "Microsoft.VCLibs.140.00", FullName = "Microsoft.VCLibs_14_x64", IsFramework = true, IsInstalledForActiveUser = true },
                new InstalledPackage { Name = "Contoso.Resource", FullName = "Contoso.Resource_1.0_neutral", IsResource = true, IsInstalledForActiveUser = true },
                new InstalledPackage { Name = "Windows.InboxTool", FullName = "Windows.InboxTool_1.0_x64", InstallLocation = @"C:\Windows\SystemApps\InboxTool", IsInstalledForActiveUser = true },
                new InstalledPackage { Name = "Contoso.CoreDep", FullName = "Contoso.CoreDep_1.0_x64", DependentPackages = new List<string> { "Contoso.MainApp" }, IsInstalledForActiveUser = true },
                new InstalledPackage { Name = "Contoso.ProvisionedApp", FullName = "Contoso.ProvisionedApp_1.0_x64", Provisioned = true, IsInstalledForActiveUser = true },
                new InstalledPackage { Name = "Contoso.CleanRemovable", FullName = "Contoso.CleanRemovable_1.0_x64", IsInstalledForActiveUser = true }
            });

            var simAdapter = new SimulatedDeviceAdapter();
            simAdapter.Context.IsElevated = false; // Standard user fixture
            UniversalDeviceEligibilityProbe.SetAdapter(simAdapter);
            try
            {
                var handler = new RemoveAppxPackageHandler(simPkgMgr, new ProtectedTargetsPolicy(), new VerificationEngine());
                var env = new EnvironmentContext();

                Assert.Equal(TargetState.Protected, handler.CheckAvailability(new OptimizationEntry { Target = "Microsoft.DesktopAppInstaller" }, env));
                Assert.Equal(TargetState.Protected, handler.CheckAvailability(new OptimizationEntry { Target = "Microsoft.VCLibs.140.00" }, env));
                Assert.Equal(TargetState.Protected, handler.CheckAvailability(new OptimizationEntry { Target = "Contoso.Resource" }, env));
                Assert.Equal(TargetState.Protected, handler.CheckAvailability(new OptimizationEntry { Target = "Windows.InboxTool" }, env));
                Assert.Equal(TargetState.Protected, handler.CheckAvailability(new OptimizationEntry { Target = "Contoso.CoreDep" }, env));
                Assert.Equal(TargetState.RequiresAdmin, handler.CheckAvailability(new OptimizationEntry { Target = "Contoso.ProvisionedApp" }, env));
                Assert.Equal(TargetState.Ready, handler.CheckAvailability(new OptimizationEntry { Target = "Contoso.CleanRemovable" }, env));
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }
        }


        [Fact]
        public void Debloater_PreservesFailureReason_WhenRemovePackageDetailedFails()
        {
            var simPkgMgr = new SimulatedPackageManager();
            simPkgMgr.Packages.Add(new InstalledPackage
            {
                Name = "Contoso.FailingRemoval",
                FullName = "Contoso.FailingRemoval_1.0_x64",
                IsInstalledForActiveUser = true
            });
            simPkgMgr.OnRemove = (_, _) =>
                new PackageRemovalResult(false, false, "Deployment failed with HRESULT 0x80073D02: resources in use.", "0x80073D02", "WinRT");

            var handler = new RemoveAppxPackageHandler(simPkgMgr, new ProtectedTargetsPolicy(), new VerificationEngine());
            var exec = handler.Apply(new OptimizationEntry
            {
                Id = "debloat.appx.failing",
                DisplayName = "Contoso Failing",
                Target = "Contoso.FailingRemoval"
            });

            Assert.Equal(ResultStatus.Failed, exec.Status);
            Assert.Contains("0x80073D02", exec.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task InputOptimizer_StandardUserAndMissingDevices_NeverReturnFalseEligible()
        {
            // Simulated Windows PC: Standard User (not elevated), PS/2-only (no mouhid/kbdhid/USB/joystick)
            var simAdapter = new SimulatedDeviceAdapter();
            simAdapter.Context.IsElevated = false;
            simAdapter.Context.IsRunningAsSystem = false;
            simAdapter.PresentServices.Clear();
            simAdapter.PresentEnumPaths.Clear();

            UniversalDeviceEligibilityProbe.SetAdapter(simAdapter);
            try
            {
                var plan = await new InputOptimizerEngine(BackupManager.Instance).PlanInputOptimizationAsync();
                var all = plan.Actions.Concat(plan.ExcludedActions).ToList();

                // No HKLM driver/service setting may be marked ELIGIBLE when standard user or missing hardware
                var mouhid = all.FirstOrDefault(a => a.Id == "queue.mouhid_size");
                Assert.NotNull(mouhid);
                Assert.False(mouhid!.Applicable);
                Assert.Equal("NOT_AVAILABLE", mouhid.Status);

                var usbPerDev = all.FirstOrDefault(a => a.Id == "input.usb.selective_suspend_per_device");
                Assert.NotNull(usbPerDev);
                Assert.False(usbPerDev!.Applicable);
                Assert.Equal("NOT_AVAILABLE", usbPerDev.Status);

                var controller = all.FirstOrDefault(a => a.Id == "input.gaming.controller_deadzone_linearity");
                Assert.NotNull(controller);
                Assert.False(controller!.Applicable);
                Assert.Equal("NOT_AVAILABLE", controller.Status);

                // Applying explicitly when standard user or missing hardware must reject and return success=false
                var (ok, msg) = await new InputOptimizerEngine(BackupManager.Instance)
                    .ApplyInputOptimizationAsync("{\"selectedIds\":[\"queue.mouhid_size\"]}");
                Assert.False(ok);
                Assert.Contains("NO ELIGIBLE", msg, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }
        }


        [Fact]
        public void InputOptimizer_Session0WithoutInteractiveUser_RejectsHkcuTargets()
        {
            var simAdapter = new SimulatedDeviceAdapter();
            simAdapter.Context.IsElevated = true;
            simAdapter.Context.IsRunningAsSystem = true;
            simAdapter.ActiveUserSidValue = null; // No interactive user logged on in Session 0

            UniversalDeviceEligibilityProbe.SetAdapter(simAdapter);
            try
            {
                var detector = new MouseSpeedDetector();
                var (state, reason) = detector.DetectApplicability();
                Assert.Equal(InputOptimizationState.Ineligible, state);
                Assert.Contains("interactive", reason, StringComparison.OrdinalIgnoreCase);

                var mouseHandler = new MouseOptimizationHandler();
                Assert.Equal(TargetState.NotAvailable, mouseHandler.CheckAvailability(new OptimizationEntry { Value = "10" }, new EnvironmentContext()));

                var kbdHandler = new KeyboardOptimizationHandler();
                Assert.Equal(TargetState.NotAvailable, kbdHandler.CheckAvailability(new OptimizationEntry(), new EnvironmentContext()));

                var godMode = new BiosOptimizer.Core.Implementations.Tools.GodModeHandler();
                Assert.Equal(TargetState.NotAvailable, godMode.CheckAvailability(new OptimizationEntry(), new EnvironmentContext()));
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }
        }


        [Fact]
        public void ActionHandlers_EnforceAclAndElevationPrerequisitesBeforeEligible()
        {
            var simAdapter = new SimulatedDeviceAdapter();
            simAdapter.Context.IsElevated = false;
            simAdapter.PresentServices.Add("Spooler");
            simAdapter.PresentServices.Add("winmgmt");

            UniversalDeviceEligibilityProbe.SetAdapter(simAdapter);
            try
            {
                var env = new EnvironmentContext { PhysicalCoreCount = 8 };
                env.HardwareProfile.GPU = "NVIDIA GeForce RTX 4070";
                env.HardwareProfile.HagsSupported = true;
                env.HardwareProfile.IsSSD = true;

                // Standard user cannot run HKLM / Service / Pagefile / CpuParking actions
                Assert.Equal(TargetState.RequiresAdmin, new ForegroundPriorityHandler().CheckAvailability(new OptimizationEntry(), env));
                Assert.Equal(TargetState.RequiresAdmin, new NetworkThrottlingHandler().CheckAvailability(new OptimizationEntry(), env));
                Assert.Equal(TargetState.RequiresAdmin, new GpuPerformanceHandler().CheckAvailability(new OptimizationEntry(), env));
                Assert.Equal(TargetState.RequiresAdmin, new HagsConfigurationHandler().CheckAvailability(new OptimizationEntry(), env));
                Assert.Equal(TargetState.RequiresAdmin, new PagefileOptimizationHandler().CheckAvailability(new OptimizationEntry(), env));
                Assert.Equal(TargetState.RequiresAdmin, new CpuParkingHandler().CheckAvailability(new OptimizationEntry(), env));

                // Now simulate Elevated Admin, but Service ACL / TrustedInstaller lock
                simAdapter.Context.IsElevated = true;
                simAdapter.ServiceProbeOverride = svc => new ServiceProbeResult
                {
                    Exists = true,
                    CanWriteConfig = false,
                    PermissionDeniedByAcl = true,
                    Reason = $"Service '{svc}' is protected by TrustedInstaller ACL."
                };

                var svcHandler = new SetServiceStartupHandler(
                    new BiosOptimizer.CLI.Adapters.WindowsServiceManager(),
                    new BiosOptimizer.Safety.ProtectedTargetsPolicy(),
                    new VerificationEngine());
                Assert.Equal(TargetState.Protected, svcHandler.CheckAvailability(new OptimizationEntry { Target = "Spooler" }, env));

                // Protected/Critical Windows Services blocked
                Assert.Equal(TargetState.Protected, svcHandler.CheckAvailability(new OptimizationEntry { Target = "WinDefend" }, env));
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }
        }


        [Fact]
        public void CurrentHost_RealHardwareSanity_NoUncaughtExceptionsAndValid8StateContract()
        {
            UniversalDeviceEligibilityProbe.ResetAdapter();
            string profilesDir = ResolveProfilesDir();
            var profileRepo = new ProfileRepository(profilesDir);
            var envDetector = new EnvironmentDetector(new List<IWorkloadDetector>());
            var actionRegistry = new ActionRegistry();
            actionRegistry.RegisterHandler(new SetRegistryValueHandler(new BiosOptimizer.CLI.Adapters.WindowsRegistryManager()));
            actionRegistry.RegisterHandler(new SetServiceStartupHandler(
                new BiosOptimizer.CLI.Adapters.WindowsServiceManager(),
                new BiosOptimizer.Safety.ProtectedTargetsPolicy(),
                new VerificationEngine()));
            actionRegistry.RegisterHandler(new RemoveAppxPackageHandler(
                new BiosOptimizer.CLI.Adapters.WindowsPackageManager(),
                new BiosOptimizer.Safety.ProtectedTargetsPolicy(),
                new VerificationEngine()));

            var uEngine = new BiosOptimizer.Core.Implementations.UniversalEligibilityEngine(
                profileRepo,
                envDetector,
                actionRegistry,
                BackupManager.Instance,
                new BiosOptimizer.CLI.Adapters.WindowsPackageManager(),
                new ProcessSnapshot());

            var regPlan = uEngine.EvaluateRegistryIntelligence();
            Assert.NotNull(regPlan);
            Assert.Equal(regPlan.TotalCatalogCount, regPlan.EligibleCount + regPlan.AlreadyOptimizedCount + regPlan.IneligibleCount + regPlan.DeferredCount);

            var debloatPlan = uEngine.EvaluateTierProfile("Debloat");
            Assert.NotNull(debloatPlan);
            Assert.DoesNotContain(debloatPlan.Items, i => i.Target.Contains("Spotify", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task LiveRevalidation_PrerequisiteLostBetweenPlanAndExecute_RejectsCleanlyWithoutApplying()
        {
            var simAdapter = new SimulatedDeviceAdapter();
            simAdapter.Context.IsElevated = true;
            bool lockRegistryAcls = false;
            simAdapter.RegistryProbeOverride = (hive, subKey, valName, kind, allowCreate) =>
            {
                if (lockRegistryAcls)
                {
                    return new RegistryWriteProbeResult
                    {
                        Exists = true,
                        KeyExists = true,
                        CanWrite = false,
                        PermissionDeniedByAcl = true,
                        NativeErrorCode = -2147024891,
                        Reason = "Access denied: TrustedInstaller ACL locked before execution."
                    };
                }
                return new RegistryWriteProbeResult
                {
                    Exists = true,
                    KeyExists = true,
                    CanWrite = true,
                    CurrentValue = 0,
                    ResolvedPath = $"{hive}\\{subKey}"
                };
            };

            UniversalDeviceEligibilityProbe.SetAdapter(simAdapter);
            try
            {
                string tempProfiles = Path.Combine(Path.GetTempPath(), $"eo_reval_profiles_{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempProfiles);
                try
                {
                    string json = """
                    {
                      "id": "Normal",
                      "displayName": "Test Normal",
                      "description": "Pre-exec revalidation test",
                      "entries": [
                        {
                          "id": "test.reg.reval",
                          "displayName": "Test Registry Revalidation",
                          "category": "Registry",
                          "description": "Checks live prerequisite loss",
                          "action": "SetRegistryValue",
                          "target": "HKLM\\SOFTWARE\\ErrorOptimizer\\Test\\DummyValue",
                          "value": "1",
                          "valueType": "DWord",
                          "os": ["win10", "win11"],
                          "risk": "Low"
                        }
                      ]
                    }
                    """;
                    await File.WriteAllTextAsync(Path.Combine(tempProfiles, "Normal.json"), json);

                    var profileRepo = new ProfileRepository(tempProfiles);
                    var envDetector = new EnvironmentDetector(new List<IWorkloadDetector>());
                    var actionRegistry = new ActionRegistry();
                    actionRegistry.RegisterHandler(new SetRegistryValueHandler(new BiosOptimizer.CLI.Adapters.WindowsRegistryManager()));
                    var uEngine = new BiosOptimizer.Core.Implementations.UniversalEligibilityEngine(
                        profileRepo,
                        envDetector,
                        actionRegistry,
                        BackupManager.Instance,
                        new BiosOptimizer.CLI.Adapters.WindowsPackageManager(),
                        new ProcessSnapshot());

                    var initialPlan = uEngine.EvaluateTierProfile("Normal");
                    var initialItem = Assert.Single(initialPlan.Items);
                    Assert.Equal(EligibilityState.ELIGIBLE, initialItem.EligibilityState);

                    // Prerequisite flips before user clicks Run
                    lockRegistryAcls = true;

                    var execResult = await uEngine.ExecutePlanAsync("Normal", new HashSet<string> { "test.reg.reval" });
                    Assert.False(execResult.Success);
                    Assert.Contains("test.reg.reval", execResult.RejectedIds);
                    Assert.True(execResult.RejectionReasons.ContainsKey("test.reg.reval"));
                    Assert.Empty(execResult.Operations);
                }
                finally
                {
                    try { Directory.Delete(tempProfiles, true); } catch { }
                }
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }
        }


        [Fact]
        public async Task InstalledApplicationsService_DeduplicatesPerUser32And64RegistryViews()
        {
            var host = new SimulatedAppHostAdapter();
            host.Records.Add(new RegistryUninstallRecord(
                SubKeyName: "{A1B2C3D4-0001-0001-0001-000000000001}",
                HiveScope: "User:Registry64",
                InstallSourceType: "Win32 Registry (User)",
                DisplayName: "Contoso App",
                Publisher: "Contoso",
                DisplayVersion: "1.2.3",
                InstallDate: "20261201",
                InstallLocation: @"C:\Users\Test\AppData\Local\Contoso",
                UninstallString: "\"C:\\Users\\Test\\AppData\\Local\\Contoso\\uninstall.exe\" --silent",
                QuietUninstallString: "",
                SystemComponent: false,
                WindowsInstaller: false,
                ReleaseType: "",
                ParentKeyName: ""));
            host.Records.Add(new RegistryUninstallRecord(
                SubKeyName: "{A1B2C3D4-0001-0001-0001-000000000001}",
                HiveScope: "User:Registry32",
                InstallSourceType: "Win32 Registry (User)",
                DisplayName: "Contoso App",
                Publisher: "Contoso",
                DisplayVersion: "1.2.3",
                InstallDate: "20261201",
                InstallLocation: @"C:\Users\Test\AppData\Local\Contoso",
                UninstallString: "\"C:\\Users\\Test\\AppData\\Local\\Contoso\\uninstall.exe\" --silent",
                QuietUninstallString: "",
                SystemComponent: false,
                WindowsInstaller: false,
                ReleaseType: "",
                ParentKeyName: ""));

            var svc = new InstalledApplicationsService(new SimulatedPackageManager(), host, BackupManager.Instance);
            var scan = await svc.ScanInstalledApplicationsAsync();
            var contosoRows = scan.Apps.Where(a => a.Name == "Contoso App").ToList();
            Assert.Single(contosoRows);
            Assert.Equal("UNINSTALLABLE", contosoRows[0].EligibilityState);
            Assert.Equal("UNINSTALLABLE", contosoRows[0].Classification);
            Assert.True(contosoRows[0].CanUninstall);
            Assert.Equal(scan.TotalCount, scan.EligibleCount + scan.ProtectedCount + scan.UnsupportedCount);
        }

        [Fact]
        public async Task OneClickEngine_Session0NoInteractiveUser_MarksVisualTweaksNotApplicableInsteadOfOptimal()
        {
            var simAdapter = new SimulatedDeviceAdapter();
            simAdapter.Context.IsRunningAsSystem = true;
            simAdapter.ActiveUserSidValue = null;

            UniversalDeviceEligibilityProbe.SetAdapter(simAdapter);
            try
            {
                // When running as Session 0 LocalSystem with no loaded interactive SID,
                // VisualTweaks must not fabricate AlreadyCompleted from HKU\.DEFAULT.
                var engine = new OneClickOptimizationEngine();
                var plan = await engine.DiscoverPlanAsync();
                var visual = plan.Actions.FirstOrDefault(a => a.Id == "visual-tweaks");
                Assert.NotNull(visual);
                Assert.Equal(OneClickActionStatus.NotApplicable, visual!.Status);
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }
        }

        [Fact]
        public async Task InputOptimizer_Win10AndCrossEngineOwnership_NeverMarkConflictingItemsPending()
        {
            // Simulated Windows 10 22H2 (Build 19045) elevated desktop with HID mouse/keyboard
            var simAdapter = new SimulatedDeviceAdapter();
            simAdapter.Context.OsName = "Microsoft Windows 10 Pro";
            simAdapter.Context.EditionId = "Professional";
            simAdapter.Context.BuildNumber = 19045;
            simAdapter.Context.IsElevated = true;
            simAdapter.Context.IsRunningAsSystem = false;
            simAdapter.PresentServices.Add("mouclass");
            simAdapter.PresentServices.Add("kbdclass");
            simAdapter.PresentServices.Add("mouhid");
            simAdapter.PresentServices.Add("kbdhid");
            simAdapter.PresentEnumPaths.Add(@"SYSTEM\CurrentControlSet\Enum\HID");

            UniversalDeviceEligibilityProbe.SetAdapter(simAdapter);
            try
            {
                // 1. Direct HighPrecisionTimerDetector on Win10 Build 19045 MUST be Unsupported
                var timerDetector = new HighPrecisionTimerDetector();
                var (timerState, timerReason) = timerDetector.DetectApplicability();
                Assert.Equal(InputOptimizationState.Unsupported, timerState);
                Assert.Contains("22000", timerReason, StringComparison.OrdinalIgnoreCase);

                // 2. PlanInputOptimizationAsync on Win11 MUST still exclude cross-engine ("Pro") owned items
                // (GlobalTimerResolutionRequests & DwmMaxQueuedBuffers) BEFORE marking PENDING/ELIGIBLE
                simAdapter.Context.OsName = "Microsoft Windows 11 Pro";
                simAdapter.Context.BuildNumber = 22631;
                var engine = new InputOptimizerEngine(BackupManager.Instance);
                var plan = await engine.PlanInputOptimizationAsync();

                var all = plan.Actions.Concat(plan.ExcludedActions).ToList();
                var timerAct = all.FirstOrDefault(a => a.Id == "scheduling.system_responsiveness");
                var dwmAct = all.FirstOrDefault(a => a.Id == "input.dwm.input_separation_quantum");
                Assert.NotNull(timerAct);
                Assert.NotNull(dwmAct);

                Assert.DoesNotContain(plan.Actions, a => a.Id == "scheduling.system_responsiveness");
                Assert.DoesNotContain(plan.Actions, a => a.Id == "input.dwm.input_separation_quantum");

                // 3. Verify BuildApplyResponsePayload preserves exact failure reason & native diagnostics
                var failTx = new InputOptimizerTransaction
                {
                    Items = new List<InputTransactionItem>
                    {
                        new InputTransactionItem
                        {
                            OptimizationId = "queue.mouclass_size",
                            State = InputOptimizationState.Failed,
                            ApplyResult = "FAILED",
                            BeforeState = "100",
                            AfterState = "100",
                            FailureReason = "Registry write failed (0x80070005): Access Denied",
                            NativeErrorCode = "0x80070005",
                            TargetSid = "S-1-5-21-1000-1000-1000-1001",
                            ExecutionIdentity = @"DESKTOP\TestAdmin",
                            EligibilityReason = "Simulated mismatch"
                        }
                    }
                };
                var payload = InputOptimizerEngine.BuildApplyResponsePayload(
                    plan,
                    (false, "1 failed"),
                    failTx,
                    plan,
                    new[] { "mouse-queue" });

                Assert.False(payload.Success);
                var op = Assert.Single(payload.Operations);
                Assert.Equal("failed", op.status);
                Assert.Contains("0x80070005", op.reason);
                Assert.Equal("0x80070005", op.nativeErrorCode);
                Assert.Equal("S-1-5-21-1000-1000-1000-1001", op.targetSid);
                Assert.Contains("mouclass", op.targetPath, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }
        }

        [Fact]
        public async Task InputOptimizer_StandardUserCaller_DowngradesHklmToRequiresAdmin_WhileAllowingHkcu()
        {
            // Simulate Service running as LocalSystem while client user is NOT elevated
            var simAdapter = new SimulatedDeviceAdapter();
            simAdapter.Context.IsElevated = true;
            simAdapter.Context.IsRunningAsSystem = true;
            simAdapter.ActiveUserSidValue = "S-1-5-21-2000-2000-2000-1001";
            simAdapter.PresentServices.Add("mouclass");

            UniversalDeviceEligibilityProbe.SetAdapter(simAdapter);
            try
            {
                var engine = new InputOptimizerEngine(BackupManager.Instance);
                var stdUserPlan = await engine.PlanInputOptimizationAsync(callerIsElevated: false);

                // Even though Session 0 Service (IsRunningAsSystem=true, IsElevated=true) can technically write HKLM,
                // a Standard User IPC caller (callerIsElevated=false) must NEVER see HKLM or machine powercfg items marked PENDING/ELIGIBLE.
                Assert.DoesNotContain(stdUserPlan.Actions, a =>
                    a.TechnicalLocation.Contains("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase) ||
                    a.Id.Equals("usb.selective_suspend", StringComparison.OrdinalIgnoreCase));

                // If mouclass was not already optimal on this host, it must be downgraded to REQUIRES_ADMIN; otherwise ALREADY_OPTIMAL
                var mouclass = stdUserPlan.ExcludedActions.FirstOrDefault(a => a.Id == "queue.mouclass_size");
                Assert.NotNull(mouclass);
                Assert.False(mouclass!.Status == "PENDING");
                Assert.True(mouclass.Status is "REQUIRES_ADMIN" or "OPTIMIZED" or "PENDING_REBOOT" or "INELIGIBLE",
                    $"Unexpected status for mouclass under Standard User caller: {mouclass.Status}");

                // Compare elevated vs standard-user caller: any HKLM item eligible for admin MUST become REQUIRES_ADMIN for standard user
                var adminPlan = await engine.PlanInputOptimizationAsync(callerIsElevated: true);
                var adminHklmActionable = adminPlan.Actions
                    .Where(a => a.TechnicalLocation.Contains("HKEY_LOCAL_MACHINE", StringComparison.OrdinalIgnoreCase) ||
                                a.Id.Equals("usb.selective_suspend", StringComparison.OrdinalIgnoreCase))
                    .Select(a => a.Id)
                    .ToList();
                foreach (var hklmId in adminHklmActionable)
                {
                    var downgraded = stdUserPlan.ExcludedActions.FirstOrDefault(a => a.Id == hklmId);
                    Assert.NotNull(downgraded);
                    Assert.Equal("REQUIRES_ADMIN", downgraded!.Status);
                    Assert.False(downgraded.Applicable);
                }
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }
        }

        [Fact]
        public void InputOptimizer_TypeMismatch_IsRejectedAsIneligibleInsteadOfEligible()
        {
            var simAdapter = new SimulatedDeviceAdapter();
            simAdapter.PresentServices.Add("mouclass");
            simAdapter.RegistryProbeOverride = (hive, subKey, valName, expectedKind, allowCreate) => new RegistryWriteProbeResult
            {
                Exists = true,
                KeyExists = true,
                ParentExists = true,
                ValueExists = true,
                CurrentValueKind = RegistryValueKind.String,
                TypeMatches = false,
                CanWrite = true,
                ResolvedPath = $"{hive}\\{subKey}",
                Reason = "Type conflict"
            };

            UniversalDeviceEligibilityProbe.SetAdapter(simAdapter);
            try
            {
                var detector = new MouclassQueueSizeDetector();
                var (state, reason) = detector.DetectApplicability();

                Assert.Equal(InputOptimizationState.Ineligible, state);
                Assert.Contains("type mismatch", reason, StringComparison.OrdinalIgnoreCase);
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }
        }

        [Fact]
        public void Debloater_RemoveAppxPackageHandler_RespectsPerUserVsProvisionedScopeAndSession0Sid()
        {
            var simPkgMgr = new SimulatedPackageManager();
            simPkgMgr.Packages.Add(new InstalledPackage
            {
                Name = "Contoso.PerUserApp",
                FullName = "Contoso.PerUserApp_1.0_x64__12345",
                Provisioned = false,
                IsInstalledForActiveUser = true
            });
            simPkgMgr.Packages.Add(new InstalledPackage
            {
                Name = "Contoso.ProvisionedApp",
                FullName = "Contoso.ProvisionedApp_2.0_x64__12345",
                Provisioned = true,
                IsInstalledForActiveUser = true
            });

            bool? capturedAllUsers = null;
            simPkgMgr.OnRemove = (_, allUsers) =>
            {
                capturedAllUsers = allUsers;
                return new PackageRemovalResult(true, true, string.Empty, null, "Simulated", "S-1-5-21-1001", "SYSTEM");
            };

            var simAdapter = new SimulatedDeviceAdapter();
            simAdapter.Context.IsElevated = true;
            simAdapter.Context.IsRunningAsSystem = true;
            simAdapter.ActiveUserSidValue = "S-1-5-21-1001";
            UniversalDeviceEligibilityProbe.SetAdapter(simAdapter);

            try
            {
                var handler = new RemoveAppxPackageHandler(simPkgMgr, new ProtectedTargetsPolicy(), new VerificationEngine());

                // 1. Per-user app under elevated SYSTEM service must NOT pass allUsers:true
                var perUserRes = handler.Apply(new OptimizationEntry { Id = "debloat.peruser", DisplayName = "PerUser", Target = "Contoso.PerUserApp" });
                Assert.Equal(ResultStatus.Success, perUserRes.Status);
                Assert.False(capturedAllUsers);

                // 2. Provisioned app under elevated SYSTEM service MUST pass allUsers:true
                var provRes = handler.Apply(new OptimizationEntry { Id = "debloat.prov", DisplayName = "Provisioned", Target = "Contoso.ProvisionedApp" });
                Assert.Equal(ResultStatus.Success, provRes.Status);
                Assert.True(capturedAllUsers);

                // 3. Session 0 with NO active interactive user SID must fail closed / be NotAvailable
                simAdapter.ActiveUserSidValue = null;
                Assert.Equal(TargetState.NotAvailable, handler.CheckAvailability(new OptimizationEntry { Target = "Contoso.PerUserApp" }, new EnvironmentContext()));
            }
            finally
            {
                UniversalDeviceEligibilityProbe.ResetAdapter();
            }
        }

        [Fact]
        public async Task Debloater_UnifiedService_SurfacesRejectedIdsWithDiagnostics()
        {
            var fakeEngine = new RejectingUniversalEngine();
            var host = new SimulatedAppHostAdapter();
            var appsSvc = new InstalledApplicationsService(new SimulatedPackageManager(), host);
            var unified = new UnifiedDebloatService(fakeEngine, appsSvc);

            var exec = await unified.ExecuteUnifiedAsync(new UnifiedDebloatExecuteRequest
            {
                SelectedItemIds = new List<string> { "debloat.test.reval" }
            });

            var op = Assert.Single(exec.Operations);
            Assert.Equal("debloat.test.reval", op.Id);
            Assert.Contains("ACL access denied", op.Message);
            Assert.Equal(@"HKLM\SOFTWARE\Policies\Test\Val", op.TargetPath);
        }

        private sealed class RejectingUniversalEngine : IUniversalEligibilityEngine
        {
            public UniversalOptimizationPlanDto EvaluateTierProfile(string tierId) =>
                new()
                {
                    ModuleId = tierId,
                    Items = new List<UniversalOptimizationItemDto>
                    {
                        new()
                        {
                            Id = "debloat.test.reval",
                            Name = "Test Reval Policy",
                            Category = "Privacy",
                            Action = "SetRegistryValue",
                            Target = @"HKLM\SOFTWARE\Policies\Test\Val",
                            EligibilityState = EligibilityState.ELIGIBLE
                        }
                    }
                };

            public UniversalOptimizationPlanDto EvaluateOneClick() => new();
            public UniversalOptimizationPlanDto EvaluateRegistryIntelligence() => new();
            public UniversalOptimizationPlanDto EvaluateInputOptimizer() => new();
            public UniversalOptimizationPlanDto EvaluateDebloater(CancellationToken ct = default) => EvaluateTierProfile("Debloat");
            public Task<UniversalExecutionResultDto> ExecutePlanAsync(string moduleOrTierId, HashSet<string>? allowedItemIds, bool dryRun = false, CancellationToken ct = default)
            {
                var res = new UniversalExecutionResultDto { ModuleId = moduleOrTierId, Success = false };
                res.RejectedIds.Add("debloat.test.reval");
                res.RejectionReasons["debloat.test.reval"] = "ACL access denied during live pre-execution revalidation (0x80070005).";
                return Task.FromResult(res);
            }
        }

        private sealed class SimulatedAppHostAdapter : IInstalledAppHostAdapter
        {
            public List<RegistryUninstallRecord> Records { get; } = new();
            public BiosOptimizer.IPC.Contracts.WindowsOsInfoDto DetectWindowsVersion() => new() { OsName = "Windows 11", Version = "10.0.22631", BuildNumber = 22631, IsWindows11 = true, IsSupportedOs = true };
            public IReadOnlyList<RegistryUninstallRecord> ReadRegistryUninstallEntries() => Records;
            public IReadOnlyList<RunningProcessSample> GetRunningProcesses() => Array.Empty<RunningProcessSample>();
            public Task<UninstallExecResult> ExecuteProcessAsync(string filePath, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken ct) =>
                Task.FromResult(new UninstallExecResult(false, -1, "", "Not executed in test", false));
            public bool FileExists(string path) => path.EndsWith("uninstall.exe", StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void RegistryIntelligence_SerializationPreservesDistinctEligibilityExecutionAndFinalStates()
        {
            var eligibleItem = new UniversalOptimizationItemDto
            {
                Id = "tweak.test.eligible",
                Name = "Eligible Registry Tweak",
                EligibilityState = EligibilityState.ELIGIBLE,
                Reason = "Applicable to current system registry and ready to optimize"
            };
            var optimalItem = new UniversalOptimizationItemDto
            {
                Id = "tweak.test.optimal",
                Name = "Already Optimal Tweak",
                EligibilityState = EligibilityState.ALREADY_OPTIMIZED,
                Reason = "Already configured to optimal target value"
            };
            var ineligibleItem = new UniversalOptimizationItemDto
            {
                Id = "tweak.test.ineligible",
                Name = "Missing Key Tweak",
                EligibilityState = EligibilityState.INELIGIBLE,
                Reason = "Value does not exist on this subsystem."
            };
            var verifiedItem = new UniversalOptimizationItemDto
            {
                Id = "tweak.test.verified",
                Name = "Verified Tweak",
                EligibilityState = EligibilityState.ELIGIBLE,
                ExecutionState = ExecutionState.VERIFIED,
                FinalResult = FinalResultState.APPLIED_AND_VERIFIED,
                IsApplied = true,
                Reason = "Readback verified"
            };

            string jsonEligible = System.Text.Json.JsonSerializer.Serialize(eligibleItem);
            using var docEligible = System.Text.Json.JsonDocument.Parse(jsonEligible);
            var rootElig = docEligible.RootElement;
            Assert.Equal("ELIGIBLE", rootElig.GetProperty("eligibilityState").GetString());
            Assert.Equal("NOT_STARTED", rootElig.GetProperty("executionState").GetString());
            Assert.Equal("NOT_EXECUTED", rootElig.GetProperty("finalResult").GetString());
            Assert.Equal("ELIGIBLE", rootElig.GetProperty("canonicalStatus").GetString());
            Assert.True(rootElig.GetProperty("isActionable").GetBoolean());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, rootElig.GetProperty("skippedReason").ValueKind);

            Assert.Equal("ALREADY_OPTIMIZED", optimalItem.CanonicalStatus);
            Assert.Equal("INELIGIBLE", ineligibleItem.CanonicalStatus);
            Assert.Equal("VERIFIED", verifiedItem.CanonicalStatus);
            Assert.True(verifiedItem.Verified);

            // Live Registry Intelligence plan invariant check
            UniversalDeviceEligibilityProbe.ResetAdapter();
            var profileRepo = new ProfileRepository(ResolveProfilesDir());
            var envDetector = new EnvironmentDetector(new List<IWorkloadDetector>());
            var actionRegistry = new ActionRegistry();
            actionRegistry.RegisterHandler(new SetRegistryValueHandler(new BiosOptimizer.CLI.Adapters.WindowsRegistryManager()));
            var engine = new BiosOptimizer.Core.Implementations.UniversalEligibilityEngine(
                profileRepo,
                envDetector,
                actionRegistry,
                BackupManager.Instance,
                new BiosOptimizer.CLI.Adapters.WindowsPackageManager(),
                new ProcessSnapshot());
            var livePlan = engine.EvaluateRegistryIntelligence();
            Assert.Equal(livePlan.TotalCatalogCount, livePlan.EligibleCount + livePlan.AlreadyOptimizedCount + livePlan.IneligibleCount + livePlan.DeferredCount);
            foreach (var item in livePlan.Items)
            {
                Assert.Equal(EligibilityState.ELIGIBLE, item.EligibilityState);
                Assert.Equal(ExecutionState.NOT_STARTED, item.ExecutionState);
                Assert.Equal(FinalResultState.NOT_EXECUTED, item.FinalResult);
                Assert.Equal("ELIGIBLE", item.CanonicalStatus);
                Assert.True(item.IsActionable);
                Assert.Null(item.SkippedReason);
            }
            foreach (var excluded in livePlan.ExcludedItems)
            {
                Assert.NotEqual("ELIGIBLE", excluded.CanonicalStatus);
                Assert.False(string.IsNullOrWhiteSpace(excluded.Reason));
            }
        }

        private static string ResolveProfilesDir()
        {
            string? cur = AppContext.BaseDirectory;
            for (int i = 0; i < 8 && !string.IsNullOrWhiteSpace(cur); i++)
            {
                string candidate = Path.Combine(cur, "profiles");
                if (Directory.Exists(candidate) && File.Exists(Path.Combine(candidate, "Debloat.json")))
                    return candidate;
                cur = Directory.GetParent(cur)?.FullName;
            }
            return @"D:\SOFTWARE PROJECTS\ERROR OPTIMIZER\profiles";
        }
    }
}
