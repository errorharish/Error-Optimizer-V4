#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.CLI.Adapters;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Debloat;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.Core.V4.Tuning;
using BiosOptimizer.IPC.Contracts;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    public sealed class WindowsDebloatCenterTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly string _fakeUninstExe;

        public WindowsDebloatCenterTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"eo_debloat_tests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            _fakeUninstExe = Path.Combine(_tempDir, "uninstall.exe");
            File.WriteAllText(_fakeUninstExe, "stub");
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, true);
            }
            catch { }
        }

        private sealed class FakeHostAdapter : IInstalledAppHostAdapter
        {
            public WindowsOsInfoDto OsInfo { get; set; } = new()
            {
                OsName = "Windows 11",
                Version = "10.0.22631.4000",
                BuildNumber = 22631,
                DisplayVersion = "23H2",
                Edition = "Windows 11 Pro",
                Architecture = "X64",
                IsWindows11 = true,
                IsSupportedOs = true
            };

            public List<RegistryUninstallRecord> RegistryRecords { get; } = new();
            public List<RunningProcessSample> RunningProcesses { get; } = new();
            public HashSet<string> ExtraExistingFiles { get; } = new(StringComparer.OrdinalIgnoreCase);
            public List<(string FilePath, IReadOnlyList<string> Args)> ExecutedCommands { get; } = new();
            public Func<string, IReadOnlyList<string>, UninstallExecResult>? OnExecute { get; set; }

            public WindowsOsInfoDto DetectWindowsVersion() => OsInfo;
            public IReadOnlyList<RegistryUninstallRecord> ReadRegistryUninstallEntries() => RegistryRecords.ToList();
            public IReadOnlyList<RunningProcessSample> GetRunningProcesses() => RunningProcesses.ToList();
            public bool FileExists(string path) => ExtraExistingFiles.Contains(path) || File.Exists(path);

            public Task<UninstallExecResult> ExecuteProcessAsync(
                string filePath,
                IReadOnlyList<string> arguments,
                TimeSpan timeout,
                CancellationToken ct)
            {
                ExecutedCommands.Add((filePath, arguments));
                if (OnExecute != null)
                {
                    return Task.FromResult(OnExecute(filePath, arguments));
                }
                return Task.FromResult(new UninstallExecResult(true, 0, "OK", "", false));
            }
        }

        private sealed class FakePackageManager : IPackageManager
        {
            public List<InstalledPackage> Packages { get; } = new();
            public List<string> RemovedPackages { get; } = new();

            public List<InstalledPackage> GetInstalledPackages() => Packages.ToList();

            public InstalledPackage? GetPackage(string name) => GetPackage(name, true);

            public InstalledPackage? GetPackage(string name, bool activeUserOnly = true) =>
                Packages.FirstOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || p.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));

            public PackageStateEvaluation EvaluatePackageState(string name) => new() { PackageName = name };

            public bool RemovePackage(string fullName, bool allUsers = false)
            {
                RemovedPackages.Add(fullName);
                Packages.RemoveAll(p => p.FullName.Equals(fullName, StringComparison.OrdinalIgnoreCase) || p.Name.Equals(fullName, StringComparison.OrdinalIgnoreCase));
                return true;
            }

            public bool RestorePackage(string familyName) => true;
        }

        private sealed class FakeUniversalEngine : IUniversalEligibilityEngine
        {
            public UniversalOptimizationPlanDto PlanToReturn { get; set; } = new();
            public List<HashSet<string>> ExecutedBatches { get; } = new();

            public UniversalOptimizationPlanDto EvaluateTierProfile(string tierId) => PlanToReturn;
            public UniversalOptimizationPlanDto EvaluateRegistryIntelligence() => PlanToReturn;
            public UniversalOptimizationPlanDto EvaluateInputOptimizer() => PlanToReturn;
            public UniversalOptimizationPlanDto EvaluateDebloater(CancellationToken ct = default) => PlanToReturn;
            public UniversalOptimizationPlanDto EvaluateOneClick() => PlanToReturn;

            public Task<UniversalExecutionResultDto> ExecutePlanAsync(
                string moduleOrTierId,
                HashSet<string>? allowedItemIds,
                bool dryRun = false,
                CancellationToken ct = default)
            {
                var set = allowedItemIds != null
                    ? new HashSet<string>(allowedItemIds, StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                ExecutedBatches.Add(set);

                var res = new UniversalExecutionResultDto
                {
                    ModuleId = moduleOrTierId,
                    Success = true,
                    Status = "SUCCESS"
                };

                foreach (var item in PlanToReturn.Items.Concat(PlanToReturn.ExcludedItems).Where(i => set.Contains(i.Id)))
                {
                    res.Operations.Add(new UniversalOptimizationItemDto
                    {
                        Id = item.Id,
                        Name = item.Name,
                        Category = item.Category,
                        Action = item.Action,
                        Target = item.Target,
                        CurrentValue = item.CurrentValue,
                        TargetValue = item.TargetValue,
                        RequiresRestart = item.RequiresRestart,
                        ExecutionState = ExecutionState.VERIFIED,
                        FinalResult = FinalResultState.APPLIED_AND_VERIFIED,
                        Reason = "Applied and verified via fake test executor"
                    });
                }
                return Task.FromResult(res);
            }
        }

        [Fact]
        public async Task SafetyKernel_ProtectsOnlyCoreSelfServicingRuntimesSecurity_AndNotOrdinaryOrOemApps()
        {
            var host = new FakeHostAdapter();
            var pm = new FakePackageManager();

            host.RegistryRecords.AddRange(new[]
            {
                new RegistryUninstallRecord("{D41A28A1-889B-4923-9D22-EC3619572B20}_is1", "Machine:Registry64", "Win32 Registry (x64)", "ERROR OPTIMIZER V4", "Error Optimizer Team", "4.0.5", "20261207", @"C:\Program Files\Error Optimizer V4", $"\"{_fakeUninstExe}\" /VERYSILENT", "", false, false, "", ""),
                new RegistryUninstallRecord("WebView2", "Machine:Registry64", "Win32 Registry (x64)", "Microsoft Edge WebView2 Runtime", "Microsoft Corporation", "124.0", "20240501", @"C:\Program Files (x86)\Microsoft\EdgeWebView", $"\"{_fakeUninstExe}\" --uninstall", "", false, false, "", ""),
                new RegistryUninstallRecord("VCRedist", "Machine:Registry64", "Win32 Registry (x64)", "Microsoft Visual C++ 2015-2022 Redistributable (x64)", "Microsoft Corporation", "14.40", "20240601", "", $"\"{_fakeUninstExe}\" /uninstall", "", false, false, "", ""),
                new RegistryUninstallRecord("DotNet", "Machine:Registry64", "Win32 Registry (x64)", "Microsoft Windows Desktop Runtime - 8.0.10 (x64)", "Microsoft Corporation", "8.0.10", "20241001", "", $"\"{_fakeUninstExe}\" /uninstall", "", false, false, "", ""),
                new RegistryUninstallRecord("Defender", "Machine:Registry64", "Win32 Registry (x64)", "Microsoft Defender Endpoint Service", "Microsoft Corporation", "4.18", "20240801", @"C:\Program Files\Windows Defender", $"\"{_fakeUninstExe}\"", "", false, false, "", ""),
                new RegistryUninstallRecord("NvDriver", "Machine:Registry64", "Win32 Registry (x64)", "NVIDIA Graphics Driver 560.94", "NVIDIA Corporation", "560.94", "20240901", "", $"\"{_fakeUninstExe}\"", "", false, false, "", ""),
                new RegistryUninstallRecord("Vantage", "Machine:Registry64", "Win32 Registry (x64)", "Lenovo Vantage Service", "Lenovo Group Limited", "4.1", "20240101", "", $"\"{_fakeUninstExe}\"", "", false, false, "", ""),
                new RegistryUninstallRecord("UnknownPub", "Machine:Registry64", "Win32 Registry (x64)", "HandBrake 1.11.2", "", "1.11.2", "20240101", "", $"\"{_fakeUninstExe}\"", "", false, false, "", ""),
                new RegistryUninstallRecord("EligibleApp", "User:Registry64", "Win32 Registry (User)", "Contoso PDF Reader", "Contoso Software Ltd.", "2.3.1", "20250115", @"C:\Users\User\AppData\Local\Contoso\PDFReader", $"\"{_fakeUninstExe}\" /S", $"\"{_fakeUninstExe}\" /S /quiet", false, false, "", "")
            });

            pm.Packages.Add(new InstalledPackage
            {
                Name = "Microsoft.WindowsStore",
                DisplayName = "Microsoft Store",
                FullName = "Microsoft.WindowsStore_22401.1401.1.0_x64__8wekyb3d8bbwe",
                Publisher = "Microsoft Corporation",
                Version = "22401.1401.1.0",
                IsSystemComponent = false,
                IsInstalledForActiveUser = true
            });
            pm.Packages.Add(new InstalledPackage
            {
                Name = "5319275A.WhatsAppDesktop",
                DisplayName = "WhatsApp",
                FullName = "5319275A.WhatsAppDesktop_2.2647.101.0_x64__cv1g1gvanyjgm",
                Publisher = "WhatsApp Inc.",
                Version = "2.2647.101.0",
                IsInstalledForActiveUser = true
            });

            var svc = new InstalledApplicationsService(pm, host);
            var scan = await svc.ScanInstalledApplicationsAsync();

            Assert.Equal(11, scan.TotalCount);
            Assert.Equal(6, scan.ProtectedCount); // EO V4, WebView2, VCRedist, DotNet, Defender, Microsoft Store
            Assert.Equal(5, scan.EligibleCount);  // HandBrake (no publisher), NVIDIA Driver, Lenovo Vantage, Contoso PDF, WhatsApp MSIX

            var eoSelf = Assert.Single(scan.Apps, a => a.Name == "ERROR OPTIMIZER V4");
            Assert.Equal("PROTECTED", eoSelf.EligibilityState);
            Assert.Equal("SELF_PROTECTION", eoSelf.ProtectionRuleCode);
            var selfAttempt = await svc.UninstallApplicationsAsync(new UninstallAppsRequest { AppKeys = new List<string> { eoSelf.AppKey }, Confirmed = true });
            Assert.Equal("BLOCKED_BY_POLICY", Assert.Single(selfAttempt.Results).Outcome);

            var hb = Assert.Single(scan.Apps, a => a.Name == "HandBrake 1.11.2");
            Assert.Equal("UNINSTALLABLE", hb.Classification);
            Assert.True(hb.CanUninstall);

            var nv = Assert.Single(scan.Apps, a => a.Name == "NVIDIA Graphics Driver 560.94");
            Assert.True(nv.CanUninstall);
            Assert.True(nv.HasSafeguardWarning);

            var vantage = Assert.Single(scan.Apps, a => a.Name == "Lenovo Vantage Service");
            Assert.True(vantage.CanUninstall);
            Assert.True(vantage.HasSafeguardWarning);

            var whatsapp = Assert.Single(scan.Apps, a => a.Name == "WhatsApp");
            Assert.True(whatsapp.CanUninstall);
            Assert.Equal("AppxRemoval", whatsapp.UninstallMechanism);
        }

        [Fact]
        public void UninstallParser_HandlesMsiGuidAndExe_RejectsUnsafeShellMetacharactersAndUrls()
        {
            var msi = InstalledApplicationsService.ParseUninstallCommand(
                "{12345678-1234-1234-1234-1234567890AB}",
                "MsiExec.exe /I{12345678-1234-1234-1234-1234567890AB}",
                "",
                isQuietCommand: false,
                isWindowsInstaller: true,
                fileExists: _ => false);

            Assert.True(msi.IsValid);
            Assert.Equal("MsiExec", msi.Mechanism);
            Assert.Equal(new[] { "/x", "{12345678-1234-1234-1234-1234567890AB}" }, msi.Arguments); // interactive, never /qn

            var badShell = InstalledApplicationsService.ParseUninstallCommand(
                "BadApp",
                $"\"{_fakeUninstExe}\" && del /s /q C:\\temp",
                "",
                false,
                false,
                File.Exists);
            Assert.False(badShell.IsValid);

            var badUrl = InstalledApplicationsService.ParseUninstallCommand(
                "WebApp",
                "https://example.com/uninstall",
                "",
                false,
                false,
                File.Exists);
            Assert.False(badUrl.IsValid);

            var goodExe = InstalledApplicationsService.ParseUninstallCommand(
                "GoodApp",
                $"\"{_fakeUninstExe}\" /SILENT /NORESTART",
                "",
                true,
                false,
                File.Exists);
            Assert.True(goodExe.IsValid);
            Assert.Equal("ExeUninstaller", goodExe.Mechanism);
            Assert.Equal(new[] { "/SILENT", "/NORESTART" }, goodExe.Arguments);
        }

        [Fact]
        public async Task Uninstall_RunsRegisteredMsiAndExe_EvenWhenAppRunning_AndVerifiesRemovalByRescan()
        {
            var host = new FakeHostAdapter();
            var pm = new FakePackageManager();

            string msiGuid = "{AABBCCDD-1122-3344-5566-778899AABBCC}";
            string msiAppDir = Path.Combine(_tempDir, "AcmeMsiApp");
            string exeAppDir = Path.Combine(_tempDir, "AcmeExeApp");

            host.RegistryRecords.Add(new RegistryUninstallRecord(
                msiGuid, "Machine:Registry64", "MSI",
                "Acme MSI Utility", "Acme Corp.", "1.2.0", "20250201",
                msiAppDir, $"MsiExec.exe /I{msiGuid}", "", false, true, "", ""));

            host.RegistryRecords.Add(new RegistryUninstallRecord(
                "AcmeExe", "User:Registry64", "Win32 Registry (User)",
                "Acme Desktop Tool", "Acme Corp.", "4.0.1", "20250205",
                exeAppDir, $"\"{_fakeUninstExe}\" /S", $"\"{_fakeUninstExe}\" /S", false, false, "", ""));

            // Mark Acme MSI Utility as currently running
            host.RunningProcesses.Add(new RunningProcessSample(7777, "AcmeWorker", Path.Combine(msiAppDir, "AcmeWorker.exe")));

            // Only remove AcmeExe from registry when its uninstaller runs
            host.OnExecute = (file, args) =>
            {
                if (file.Equals(_fakeUninstExe, StringComparison.OrdinalIgnoreCase))
                {
                    host.RegistryRecords.RemoveAll(r => r.SubKeyName == "AcmeExe");
                }
                return new UninstallExecResult(true, 0, "Uninstalled", "", false);
            };

            var svc = new InstalledApplicationsService(pm, host);

            // 1. Reject unconfirmed request
            var unconfirmed = await svc.UninstallApplicationsAsync(new UninstallAppsRequest
            {
                AppKeys = new List<string> { $"REG:User:Registry64:AcmeExe" },
                Confirmed = false
            });
            Assert.False(unconfirmed.Success);
            Assert.Empty(host.ExecutedCommands);

            // 2. Confirmed uninstall: a running app is not blocked (its uninstaller handles that); AcmeExe verifies absent
            var batch = await svc.UninstallApplicationsAsync(new UninstallAppsRequest
            {
                AppKeys = new List<string> { $"REG:Machine:Registry64:{msiGuid}", "REG:User:Registry64:AcmeExe" },
                Confirmed = true
            });

            Assert.Equal(0, batch.RunningBlockedCount);
            Assert.Equal(1, batch.VerifiedCount);
            Assert.Equal(1, batch.FailedCount); // MSI fake exits 0 but stays registered
            Assert.Equal("UNINSTALL_FAILED", batch.Results.First(r => r.Name == "Acme MSI Utility").Outcome);
            Assert.Contains(host.ExecutedCommands, c => c.FilePath.EndsWith("msiexec.exe", StringComparison.OrdinalIgnoreCase));
            var okRes = batch.Results.First(r => r.Name == "Acme Desktop Tool");
            Assert.Equal("UNINSTALL_SUCCESS", okRes.Outcome);
            Assert.True(okRes.Verified);
            Assert.DoesNotContain(batch.UpdatedAppsScan!.Apps, a => a.Name == "Acme Desktop Tool");

            // 3. Stop running process and make fake uninstaller fail readback (record not removed) -> must report UNINSTALL_FAILED!
            host.RunningProcesses.Clear();
            host.RegistryRecords.Add(new RegistryUninstallRecord(
                "GhostApp", "User:Registry64", "Win32 Registry (User)",
                "Ghost Uninstaller App", "Ghost Co.", "1.0", "20250210",
                "", $"\"{_fakeUninstExe}\" /S", "", false, false, "", ""));

            var failedReadback = await svc.UninstallApplicationsAsync(new UninstallAppsRequest
            {
                AppKeys = new List<string> { "REG:User:Registry64:GhostApp" },
                Confirmed = true
            });
            Assert.Equal(1, failedReadback.FailedCount);
            Assert.Equal("UNINSTALL_FAILED", failedReadback.Results.Single().Outcome);
            Assert.False(failedReadback.Results.Single().Verified);
        }

        [Fact]
        public void UninstallParser_KeepsVendorArgumentsVerbatim_AndResolvesSystemTools()
        {
            string nvidia = "\"C:\\Program Files\\NVIDIA Corporation\\InstallerCore\\NVI2.DLL\",UninstallPackage Display.Driver";
            var rundll = InstalledApplicationsService.ParseUninstallCommand(
                "Nv", "RunDll32.EXE " + nvidia, "", false, false, _ => true);
            Assert.True(rundll.IsValid);
            Assert.Equal(Path.Combine(Environment.SystemDirectory, "RunDll32.EXE"), rundll.FilePath);
            Assert.Equal(nvidia, rundll.RawArguments);

            var ampersandPath = InstalledApplicationsService.ParseUninstallCommand(
                "Att", "\"C:\\AT&T\\uninst.exe\" --dir=\"C:\\A & B\"", "", false, false, _ => true);
            Assert.True(ampersandPath.IsValid);
            Assert.Equal("--dir=\"C:\\A & B\"", ampersandPath.RawArguments);

            var script = RegisteredUninstallerLauncher.BuildLaunch(@"C:\Red Giant\un.bat", "/x");
            Assert.EndsWith("cmd.exe", script.FileName);
            Assert.Equal("/d /s /c \"\"C:\\Red Giant\\un.bat\" /x\"", script.Arguments);
        }

        [Fact]
        public async Task Uninstall_NeverUsesQuietString_AndJudgesByRegistrationNotExitCode()
        {
            var host = new FakeHostAdapter();
            host.RegistryRecords.Add(new RegistryUninstallRecord(
                "Gone", "User:Registry64", "Win32 Registry (User)", "Gone App", "", "1.0", "", "",
                $"\"{_fakeUninstExe}\" /ui", $"\"{_fakeUninstExe}\" /silent", false, false, "", "", EstimatedSizeKb: 2048));
            host.RegistryRecords.Add(new RegistryUninstallRecord(
                "Kept", "User:Registry64", "Win32 Registry (User)", "Kept App", "Acme", "1.0", "", "",
                $"\"{_fakeUninstExe}\" /keep", "", false, false, "", ""));
            host.OnExecute = (_, args) =>
            {
                if (args.Contains("/keep")) return new UninstallExecResult(true, 1602, "", "", false);
                host.RegistryRecords.RemoveAll(r => r.SubKeyName == "Gone");
                return new UninstallExecResult(true, 1, "", "", false); // non-zero, yet removed
            };
            var svc = new InstalledApplicationsService(new FakePackageManager(), host);

            var gone = Assert.Single((await svc.ScanInstalledApplicationsAsync()).Apps, a => a.Name == "Gone App");
            Assert.Equal(2048, gone.EstimatedSizeKb);
            Assert.Equal("", gone.Publisher);

            var batch = await svc.UninstallApplicationsAsync(new UninstallAppsRequest
            {
                AppKeys = new List<string> { gone.AppKey, "REG:User:Registry64:Kept" },
                Confirmed = true
            });

            Assert.Equal(new[] { "/ui" }, host.ExecutedCommands[0].Args);
            Assert.Equal("UNINSTALL_SUCCESS", batch.Results[0].Outcome);
            Assert.Equal("USER_CANCELLED", batch.Results[1].Outcome);
        }

        [Fact]
        public async Task Launcher_WaitsForSpawnedUninstaller_ButNotOnceUnregistered()
        {
            int polls = 0;
            // The launcher (100) has exited; its temp copy (200) lives for three polls. 300 predates the launch.
            await RegisteredUninstallerLauncher.WaitForUninstallerAsync(
                100, new HashSet<int> { 300 }, () => true,
                () => ++polls <= 3 ? new[] { (200, 100), (300, 100) } : new[] { (300, 100) },
                () => true, TimeSpan.FromMilliseconds(1), CancellationToken.None);
            Assert.Equal(4, polls);

            polls = 0;
            await RegisteredUninstallerLauncher.WaitForUninstallerAsync(
                100, new HashSet<int>(), () => true,
                () => { polls++; return new[] { (200, 100) }; },
                () => false, TimeSpan.FromMilliseconds(1), CancellationToken.None);
            Assert.Equal(1, polls);
        }

        [Fact]
        public async Task RealAdapter_CannotLaunchAnUninstallerUnderTest()
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                new WindowsInstalledAppHostAdapter().ExecuteProcessAsync(
                    Path.Combine(_tempDir, "does-not-exist.exe"), Array.Empty<string>(), TimeSpan.FromSeconds(1), CancellationToken.None));
        }

        [Fact]
        public async Task UnifiedDebloat_DeduplicatesTargets_SkipsAlreadyOptimalAndIneligible_AndExecutesOnce()
        {
            var fakeEngine = new FakeUniversalEngine();
            fakeEngine.PlanToReturn.Items.AddRange(new[]
            {
                new UniversalOptimizationItemDto
                {
                    Id = "debloat.privacy.advertising",
                    Name = "Disable Advertising ID",
                    Category = "Privacy",
                    Action = "SetRegistryValue",
                    Target = @"HKCU\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo\Enabled",
                    EligibilityState = EligibilityState.ELIGIBLE
                },
                new UniversalOptimizationItemDto
                {
                    // Duplicate underlying registry target with different catalog ID -> must be deduplicated!
                    Id = "debloat.privacy.advertising_dup",
                    Name = "Duplicate Advertising ID",
                    Category = "Privacy",
                    Action = "SetRegistryValue",
                    Target = @"HKCU\Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo\Enabled",
                    EligibilityState = EligibilityState.ELIGIBLE
                },
                new UniversalOptimizationItemDto
                {
                    Id = "debloat.feature.cortana",
                    Name = "Disable Cortana",
                    Category = "Windows Features",
                    Action = "SetRegistryValue",
                    Target = @"HKLM\SOFTWARE\Policies\Microsoft\Windows\Windows Search\AllowCortana",
                    EligibilityState = EligibilityState.ALREADY_OPTIMIZED,
                    Reason = "Already configured to 0"
                }
            });
            fakeEngine.PlanToReturn.ExcludedItems.Add(new UniversalOptimizationItemDto
            {
                Id = "debloat.appx.protected_example",
                Name = "Microsoft Store Core",
                Category = "Bloatware",
                Action = "RemoveAppxPackage",
                Target = "Microsoft.WindowsStore",
                EligibilityState = EligibilityState.INELIGIBLE,
                Reason = "Protected Store package"
            });

            var host = new FakeHostAdapter();
            var appsSvc = new InstalledApplicationsService(new FakePackageManager(), host);
            var unified = new UnifiedDebloatService(fakeEngine, appsSvc);

            var catalog = unified.GetUnifiedCatalog();
            Assert.Equal(1, catalog.DeduplicatedCount);
            Assert.Equal(3, catalog.TotalCatalogCount);
            Assert.Equal(1, catalog.EligibleCount);
            Assert.Equal(1, catalog.AlreadyOptimizedCount);
            Assert.Equal(1, catalog.IneligibleCount);

            // Request ALL IDs (including AlreadyOptimized & Protected & alias) -> only eligible executes once!
            var exec = await unified.ExecuteUnifiedAsync(new UnifiedDebloatExecuteRequest
            {
                SelectedItemIds = new List<string>
                {
                    "debloat.privacy.advertising",
                    "debloat.feature.cortana",
                    "debloat.appx.protected_example"
                }
            });

            Assert.Single(fakeEngine.ExecutedBatches);
            Assert.Single(fakeEngine.ExecutedBatches[0]);
            Assert.Contains("debloat.privacy.advertising", fakeEngine.ExecutedBatches[0]);
            Assert.Equal(3, exec.SelectedCount);
            Assert.Equal(1, exec.VerifiedCount);
            Assert.Equal(1, exec.AlreadyOptimizedCount);
            Assert.Equal(1, exec.BlockedCount);
            Assert.Equal(0, exec.SkippedCount);
            Assert.Equal(exec.SelectedCount, exec.VerifiedCount + exec.RequiresRestartCount + exec.AlreadyOptimizedCount + exec.SkippedCount + exec.BlockedCount + exec.FailedCount);
        }

        [Fact]
        public async Task RealWindowsHost_DetectsOsVersion_And_InstalledApplicationsWithAccurateSafeguards()
        {
            if (!OperatingSystem.IsWindows()) return;

            var pm = new WindowsPackageManager();
            var svc = new InstalledApplicationsService(pm);
            var os = svc.GetOsInfo();

            Assert.True(os.BuildNumber >= 10240);
            Assert.True(os.IsWindows10 || os.IsWindows11);

            // Real non-destructive Windows inventory scan on this host
            var scan = await svc.ScanInstalledApplicationsAsync();
            Assert.True(scan.Success);
            Assert.True(scan.TotalCount > 0);
            Assert.True(scan.ProtectedCount > 0);
            Assert.All(scan.Apps, a => Assert.False(a.IsSystemComponent));

            // Self-protection & essential shared runtimes MUST stay PROTECTED; ordinary OEM/GPU apps MUST NOT be blanket protected
            foreach (var app in scan.Apps.Where(a =>
                         a.Name.Contains("ERROR OPTIMIZER", StringComparison.OrdinalIgnoreCase) ||
                         a.Name.Contains("Visual C++", StringComparison.OrdinalIgnoreCase) ||
                         a.Name.Contains("Windows Desktop Runtime", StringComparison.OrdinalIgnoreCase)))
            {
                Assert.Equal("PROTECTED", app.EligibilityState);
            }
            foreach (var app in scan.Apps.Where(a =>
                         a.Name.Contains("Lenovo Vantage", StringComparison.OrdinalIgnoreCase) ||
                         a.Name.Contains("NVIDIA Graphics Driver", StringComparison.OrdinalIgnoreCase)))
            {
                Assert.True(app.CanUninstall);
                Assert.True(app.HasSafeguardWarning);
            }
        }

        [Fact]
        public async Task ProgramsAndFeatures_EnforcesArpVisibility_Deduplicates32And64_AndPreservesMultiVersionAndNoRemove()
        {
            var host = new FakeHostAdapter();
            var pm = new FakePackageManager();
            string fakeBat1 = Path.Combine(_tempDir, "uninst_v15.bat");
            string fakeBat2 = Path.Combine(_tempDir, "uninst_v23.bat");
            File.WriteAllText(fakeBat1, "@echo off");
            File.WriteAllText(fakeBat2, "@echo off");

            host.RegistryRecords.AddRange(new[]
            {
                // Excluded: empty DisplayName
                new RegistryUninstallRecord("NoName", "Machine:Registry64", "Win32 Registry (x64)", "", "Acme", "1.0", "", "", $"\"{_fakeUninstExe}\"", "", false, false, "", ""),
                // Excluded: SystemComponent = 1
                new RegistryUninstallRecord("SysComp", "Machine:Registry64", "Win32 Registry (x64)", "Hidden Helper", "Acme", "1.0", "", "", $"\"{_fakeUninstExe}\"", "", true, true, "", ""),
                // Excluded: ParentKeyName set (nested update)
                new RegistryUninstallRecord("ChildPatch", "Machine:Registry64", "Win32 Registry (x64)", "Patch 1", "Acme", "1.0", "", "", $"\"{_fakeUninstExe}\"", "", false, false, "", "MainApp"),
                // Excluded: ReleaseType Hotfix / Security Update
                new RegistryUninstallRecord("HF1", "Machine:Registry64", "Win32 Registry (x64)", "Hotfix 1", "Acme", "1.0", "", "", $"\"{_fakeUninstExe}\"", "", false, false, "Hotfix", ""),
                // Included & UNSUPPORTED: no UninstallString or QuietUninstallString
                new RegistryUninstallRecord("NoCmd", "Machine:Registry64", "Win32 Registry (x64)", "Stub Entry", "Acme", "1.0", "", "", "", "", false, false, "", ""),
                // Included & UNSUPPORTED: NoRemove = 1 (like Edge ARP registration)
                new RegistryUninstallRecord("LockedApp", "Machine:Registry32", "Win32 Registry (x86)", "NoRemove Utility", "Vendor Inc.", "2.0", "", "", $"\"{_fakeUninstExe}\"", "", false, false, "", "", NoRemove: true),
                // Included 2 distinct versions sharing DisplayName in different subkeys with different .bat uninstallers
                new RegistryUninstallRecord("Suite_v15", "Machine:Registry64", "Win32 Registry (x64)", "Media Suite", "Maxon Test", "", "", "", $"\"{fakeBat1}\"", "", false, false, "", ""),
                new RegistryUninstallRecord("Suite_v23", "Machine:Registry64", "Win32 Registry (x64)", "Media Suite", "Maxon Test", "", "", "", $"\"{fakeBat2}\"", "", false, false, "", ""),
                // Duplicate across Machine 64 & 32 views (identical DisplayName + Version + Command) -> deduplicated cleanly
                new RegistryUninstallRecord("DupApp", "Machine:Registry64", "Win32 Registry (x64)", "DualView App", "Acme", "3.1", "", "", $"\"{_fakeUninstExe}\" /S", "", false, false, "", ""),
                new RegistryUninstallRecord("DupApp", "Machine:Registry32", "Win32 Registry (x86)", "DualView App", "Acme", "3.1", "", "", $"\"{_fakeUninstExe}\" /S", "", false, false, "", ""),
            });

            var svc = new InstalledApplicationsService(pm, host);
            var scan = await svc.ScanInstalledApplicationsAsync();

            Assert.Equal(5, scan.TotalCount);
            Assert.Equal(3, scan.EligibleCount);
            Assert.Equal(2, scan.UnsupportedCount);
            Assert.Equal(2, scan.Apps.Count(a => a.Name == "Media Suite"));
            Assert.Single(scan.Apps, a => a.Name == "DualView App");
            var noRemoveApp = Assert.Single(scan.Apps, a => a.Name == "NoRemove Utility");
            Assert.Equal("UNSUPPORTED", noRemoveApp.EligibilityState);
            Assert.False(noRemoveApp.HasValidUninstallMechanism);
            var stubApp = Assert.Single(scan.Apps, a => a.Name == "Stub Entry");
            Assert.Equal("UNSUPPORTED", stubApp.EligibilityState);
            Assert.Equal("UNSUPPORTED", stubApp.Classification);
            Assert.False(stubApp.HasValidUninstallMechanism);

            // Fallback to UninstallString if QuietUninstallString points to a missing file
            var fallbackRec = new RegistryUninstallRecord(
                "BrokenQuiet", "User:Registry64", "Win32 Registry (User)",
                "Quiet Fallback App", "Contoso", "1.0", "", "",
                $"\"{_fakeUninstExe}\" /interactive",
                @"C:\NonExistent\broken_quiet.exe /silent",
                false, false, "", "");
            host.RegistryRecords.Add(fallbackRec);

            var scan2 = await svc.ScanInstalledApplicationsAsync();
            var fallbackDto = Assert.Single(scan2.Apps, a => a.Name == "Quiet Fallback App");
            Assert.Equal("UNINSTALLABLE", fallbackDto.EligibilityState);
            Assert.Equal("UNINSTALLABLE", fallbackDto.Classification);
            Assert.True(fallbackDto.CanUninstall);
            Assert.False(fallbackDto.QuietUninstallSupported);
        }

        [Fact]
        public async Task Uninstall_HandlesRebootRequired3010_AsPendingReboot_AndDetectsAlreadyRemoved()
        {
            var host = new FakeHostAdapter();
            var pm = new FakePackageManager();
            string msiGuid = "{11223344-5566-7788-99AA-BBCCDDEEFF00}";

            host.RegistryRecords.Add(new RegistryUninstallRecord(
                msiGuid, "User:Registry64", "MSI",
                "Reboot Needed App", "Contoso", "1.0", "", "",
                $"MsiExec.exe /X{msiGuid}", "", false, true, "", ""));

            // Return 3010 without removing the registry key yet (reboot required)
            host.OnExecute = (_, _) => new UninstallExecResult(true, 3010, "", "", false, RebootRequired: true);

            var svc = new InstalledApplicationsService(pm, host);
            var batch = await svc.UninstallApplicationsAsync(new UninstallAppsRequest
            {
                AppKeys = new List<string> { $"REG:User:Registry64:{msiGuid}" },
                Confirmed = true
            });

            Assert.Equal(1, batch.PendingRebootCount);
            Assert.Equal(0, batch.VerifiedCount);
            Assert.Equal(0, batch.FailedCount);
            var item = Assert.Single(batch.Results);
            Assert.Equal("RESTART_REQUIRED", item.Outcome);
            Assert.False(item.Verified);
            Assert.Contains("3010", item.Message);
            var pendingApp = Assert.Single(batch.UpdatedAppsScan!.Apps, a => a.Name == "Reboot Needed App");
            Assert.Equal("RESTART_REQUIRED", pendingApp.Classification);

            // Remove record externally before second call -> reports ALREADY_UNINSTALLED
            host.RegistryRecords.Clear();
            var alreadyRemoved = await svc.UninstallApplicationsAsync(new UninstallAppsRequest
            {
                AppKeys = new List<string> { $"REG:User:Registry64:{msiGuid}" },
                Confirmed = true
            });
            Assert.Single(alreadyRemoved.Results);
            Assert.Equal("ALREADY_UNINSTALLED", alreadyRemoved.Results[0].Outcome);
        }

        private sealed class FakeDeniedRegistryManager : IRegistryManager
        {
            private readonly Dictionary<string, RegistryValueData> _store = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> DenyTargets { get; } = new(StringComparer.OrdinalIgnoreCase);

            private static string MakeKey(string hive, string path, string valueName) => $"{hive}\\{path}\\{valueName}";
            public RegistryValueData? ReadValue(string hive, string path, string valueName) =>
                _store.TryGetValue(MakeKey(hive, path, valueName), out var v) ? v : null;

            public bool WriteValue(string hive, string path, string valueName, object value, RegistryValueType type)
            {
                string key = MakeKey(hive, path, valueName);
                if (DenyTargets.Contains(key))
                    throw new UnauthorizedAccessException("Requested registry access is not allowed.") { HResult = unchecked((int)0x80070005) };

                _store[key] = new RegistryValueData { Hive = hive, Path = path, ValueName = valueName, Value = value, ValueType = type };
                return true;
            }
            public bool DeleteValue(string hive, string path, string valueName) => _store.Remove(MakeKey(hive, path, valueName));
            public bool BackupValue(string hive, string path, string valueName, string backupFilePath) => true;
            public bool RestoreValue(string backupFilePath) => true;
        }

        [Fact]
        public void WidgetsRegistry_AccessDenied0x80070005_ReturnsBlocked_PreservesOriginalState_AndKeepsWidgetsOperationsIndependent()
        {
            var fakeReg = new FakeDeniedRegistryManager();
            fakeReg.DenyTargets.Add(@"HKLM\SOFTWARE\Policies\Microsoft\Dsh\AllowNewsAndInterests");
            var handler = new SetRegistryValueHandler(fakeReg);

            var lockscreenEntry = new OptimizationEntry
            {
                Id = "debloat.feature.widgets_lockscreen_disable",
                DisplayName = "Disable Widgets on Taskbar & Lock Screen (Policy)",
                Category = "Windows UI",
                Action = "SetRegistryValue",
                Target = @"HKLM\SOFTWARE\Policies\Microsoft\Dsh\AllowNewsAndInterests",
                Value = 0,
                ValueType = "REG_DWORD"
            };
            var taskbarEntry = new OptimizationEntry
            {
                Id = "debloat.feature.widgets",
                DisplayName = "Disable Windows 11 Widgets Feed & Taskbar Daemon",
                Category = "Windows Features",
                Action = "SetRegistryValue",
                Target = @"HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced\TaskbarDa",
                Value = 0,
                ValueType = "REG_DWORD"
            };

            var dshRes = handler.Apply(lockscreenEntry);
            Assert.Equal(ResultStatus.Blocked, dshRes.Status);
            Assert.Contains("0x80070005", dshRes.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Null(fakeReg.ReadValue("HKLM", @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests"));

            var taskbarRes = handler.Apply(taskbarEntry);
            Assert.Equal(ResultStatus.Success, taskbarRes.Status);
            Assert.Equal(0, fakeReg.ReadValue("HKCU", @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa")?.Value);
            Assert.Null(fakeReg.ReadValue("HKLM", @"SOFTWARE\Policies\Microsoft\Dsh", "AllowNewsAndInterests"));
        }

        [Fact]
        public async Task ExecutionReport_ReconcilesCountsMutuallyExclusively_ExcludesAlreadyOptimizedAndDisappearsAfterExecution()
        {
            var fakeEngine = new FakeUniversalEngine();
            fakeEngine.PlanToReturn.Items.AddRange(new[]
            {
                new UniversalOptimizationItemDto
                {
                    Id = "debloat.item.instant",
                    Name = "Instant Registry Tweak",
                    Category = "Privacy",
                    Action = "SetRegistryValue",
                    Target = @"HKCU\Software\Test\Instant",
                    CurrentValue = "1",
                    TargetValue = "0",
                    EligibilityState = EligibilityState.ELIGIBLE
                },
                new UniversalOptimizationItemDto
                {
                    Id = "debloat.item.restart",
                    Name = "Widgets Restart Needed",
                    Category = "Bloatware",
                    Action = "RemoveAppxPackage",
                    Target = "Microsoft.WidgetsPlatformRuntime",
                    CurrentValue = "Installed (1.0)",
                    TargetValue = "Removed",
                    RequiresRestart = true,
                    EligibilityState = EligibilityState.ELIGIBLE
                },
                new UniversalOptimizationItemDto
                {
                    Id = "debloat.item.already",
                    Name = "Already Optimized Op",
                    Category = "Privacy",
                    Action = "SetRegistryValue",
                    Target = @"HKCU\Software\Test\Already",
                    CurrentValue = "0",
                    TargetValue = "0",
                    EligibilityState = EligibilityState.ALREADY_OPTIMIZED,
                    Reason = "Already configured"
                }
            });
            fakeEngine.PlanToReturn.ExcludedItems.Add(new UniversalOptimizationItemDto
            {
                Id = "debloat.item.unsupported",
                Name = "Absent App",
                Category = "Bloatware",
                Action = "RemoveAppxPackage",
                Target = "Microsoft.AbsentApp",
                EligibilityState = EligibilityState.NOT_APPLICABLE,
                Reason = "Not installed"
            });

            var unified = new UnifiedDebloatService(fakeEngine, new InstalledApplicationsService(new FakePackageManager(), new FakeHostAdapter()));
            var exec = await unified.ExecuteUnifiedAsync(new UnifiedDebloatExecuteRequest
            {
                SelectedItemIds = new List<string> { "debloat.item.instant", "debloat.item.restart", "debloat.item.already", "debloat.item.unsupported", "debloat.item.instant" }
            });

            Assert.Equal(4, exec.SelectedCount);
            Assert.Equal(2, exec.ExecutedCount);
            Assert.Equal(1, exec.VerifiedCount);
            Assert.Equal(1, exec.RequiresRestartCount);
            Assert.Equal(1, exec.AlreadyOptimizedCount);
            Assert.Equal(1, exec.SkippedCount);
            Assert.Equal(0, exec.BlockedCount);
            Assert.Equal(0, exec.FailedCount);
            Assert.Equal(exec.SelectedCount, exec.VerifiedCount + exec.RequiresRestartCount + exec.AlreadyOptimizedCount + exec.SkippedCount + exec.BlockedCount + exec.FailedCount);
            Assert.Single(fakeEngine.ExecutedBatches[0].Where(id => id == "debloat.item.instant"));
            Assert.DoesNotContain("debloat.item.already", fakeEngine.ExecutedBatches[0]);

            // Post-execution reconciliation & rollback re-eligibility
            fakeEngine.PlanToReturn.Items.First(i => i.Id == "debloat.item.instant").EligibilityState = EligibilityState.ALREADY_OPTIMIZED;
            var afterScan = unified.GetUnifiedCatalog();
            Assert.DoesNotContain(afterScan.Items, i => i.Id == "debloat.item.instant" && i.EligibilityState == "ELIGIBLE");

            fakeEngine.PlanToReturn.Items.First(i => i.Id == "debloat.item.instant").EligibilityState = EligibilityState.ELIGIBLE;
            var restoredScan = unified.GetUnifiedCatalog();
            Assert.Contains(restoredScan.Items, i => i.Id == "debloat.item.instant" && i.EligibilityState == "ELIGIBLE");
        }

        [Fact]
        public async Task UninstallExitCodes_And_MsixPendingRemoval_AreHandledAccurately()
        {
            var host = new FakeHostAdapter();
            var pm = new FakePackageManager();

            pm.Packages.Add(new InstalledPackage
            {
                Name = "5319275A.WhatsAppDesktop",
                DisplayName = "WhatsApp",
                FullName = "5319275A.WhatsAppDesktop_2.2647.101.0_x64__cv1g1gvanyjgm",
                Publisher = "WhatsApp Inc.",
                Version = "2.2647.101.0",
                IsInstalledForActiveUser = true
            });
            pm.Packages.Add(new InstalledPackage
            {
                Name = "Microsoft.StartExperiencesApp",
                DisplayName = "Start Experiences",
                FullName = "Microsoft.StartExperiencesApp_1.398.2.0_x64__8wekyb3d8bbwe",
                Publisher = "Microsoft Corporation",
                Version = "1.398.2.0",
                IsInstalledForActiveUser = true,
                IsPendingRemoval = true
            });

            host.RegistryRecords.Add(new RegistryUninstallRecord("UserCancelApp", "User:Registry32", "Win32 Registry (User x86)", "Cancel Test App", "Vendor", "1.0", "", "", $"\"{_fakeUninstExe}\" /S", "", false, false, "", ""));
            host.RegistryRecords.Add(new RegistryUninstallRecord("MissingCmdApp", "Machine:Registry32", "Win32 Registry (x86)", "Broken Entry", "Vendor", "1.0", "", "", "", "", false, false, "", ""));

            host.OnExecute = (_, _) => new UninstallExecResult(true, 1602, "", "Cancelled by user", false);

            var svc = new InstalledApplicationsService(pm, host);
            var scan = await svc.ScanInstalledApplicationsAsync();

            var broken = Assert.Single(scan.Apps, a => a.Name == "Broken Entry");
            Assert.Equal("UNSUPPORTED", broken.Classification);
            Assert.Equal("UNSUPPORTED", broken.EligibilityState);

            var pending = Assert.Single(scan.Apps, a => a.Name == "Start Experiences");
            Assert.Equal("RESTART_REQUIRED", pending.Classification);
            Assert.False(pending.CanUninstall);

            var cancelRes = await svc.UninstallApplicationsAsync(new UninstallAppsRequest
            {
                AppKeys = new List<string> { "REG:User:Registry32:UserCancelApp" },
                Confirmed = true
            });
            Assert.Equal("USER_CANCELLED", Assert.Single(cancelRes.Results).Outcome);
            Assert.Equal(1, cancelRes.UserCancelledCount);

            var msixRes = await svc.UninstallApplicationsAsync(new UninstallAppsRequest
            {
                AppKeys = new List<string> { "APPX:5319275A.WhatsAppDesktop_2.2647.101.0_x64__cv1g1gvanyjgm" },
                Confirmed = true
            });
            Assert.Equal("UNINSTALL_SUCCESS", Assert.Single(msixRes.Results).Outcome);
            Assert.Empty(pm.Packages.Where(p => p.Name == "5319275A.WhatsAppDesktop"));
        }

        [Fact]
        public void WindowsUpdateControl_LiveStatus_DerivesStatesFromActualProbe()
        {
            string tempBackupRoot = Path.Combine(Path.GetTempPath(), "eo_wu_probe_test_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempBackupRoot);
                WindowsUpdateControlCoordinator.SoftwareDistributionBackupRootOverride = tempBackupRoot;
                WindowsUpdateControlCoordinator.ProbeHook = () => new WindowsUpdateControlProbe
                {
                    IsSupported = true,
                    IsAlreadyOptimal = false,
                    ControlledServicesCount = 3,
                    DisabledServicesCount = 0
                };
                Assert.Equal("NOT_CONFIGURED", WindowsUpdateControlCoordinator.GetDebloatStatus().LiveStatus);

                WindowsUpdateControlCoordinator.ProbeHook = () => new WindowsUpdateControlProbe
                {
                    IsSupported = true,
                    IsAlreadyOptimal = false,
                    ControlledServicesCount = 3,
                    DisabledServicesCount = 0,
                    AnyControlledServiceRunning = true,
                    EnabledUpdateTasksCount = 4
                };
                Assert.Equal("AUTOMATIC_UPDATES_ENABLED", WindowsUpdateControlCoordinator.GetDebloatStatus().LiveStatus);

                WindowsUpdateControlCoordinator.ProbeHook = () => new WindowsUpdateControlProbe
                {
                    IsSupported = true,
                    IsAlreadyOptimal = false,
                    NoAutoUpdateEnabled = true,
                    AuOptionsDisabled = true,
                    DeliveryOptDisabled = true,
                    ControlledServicesCount = 3,
                    DisabledServicesCount = 3,
                    AnyControlledServiceRunning = true,
                    EnabledUpdateTasksCount = 0
                };
                Assert.Equal("DISABLE_PENDING", WindowsUpdateControlCoordinator.GetDebloatStatus().LiveStatus);

                WindowsUpdateControlCoordinator.ProbeHook = () => new WindowsUpdateControlProbe
                {
                    IsSupported = true,
                    IsAlreadyOptimal = false,
                    NoAutoUpdateEnabled = true,
                    AuOptionsDisabled = false,
                    ControlledServicesCount = 3,
                    DisabledServicesCount = 1
                };
                Assert.Equal("DISABLE_PARTIAL", WindowsUpdateControlCoordinator.GetDebloatStatus().LiveStatus);

                WindowsUpdateControlCoordinator.ProbeHook = () => new WindowsUpdateControlProbe
                {
                    IsSupported = true,
                    IsAlreadyOptimal = true,
                    NoAutoUpdateEnabled = true,
                    AuOptionsDisabled = true,
                    DeliveryOptDisabled = true,
                    ControlledServicesCount = 3,
                    DisabledServicesCount = 3,
                    EnabledUpdateTasksCount = 0
                };
                Assert.Equal("AUTOMATIC_UPDATES_SUPPRESSED", WindowsUpdateControlCoordinator.GetDebloatStatus().LiveStatus);

                WindowsUpdateControlCoordinator.ProbeHook = () => new WindowsUpdateControlProbe
                {
                    IsSupported = true,
                    LiveStatus = "RESTORE_PENDING"
                };
                Assert.Equal("RESTORE_PENDING", WindowsUpdateControlCoordinator.GetDebloatStatus().LiveStatus);

                WindowsUpdateControlCoordinator.ProbeHook = () => new WindowsUpdateControlProbe
                {
                    IsSupported = true,
                    LiveStatus = "RESTORED"
                };
                Assert.Equal("RESTORED", WindowsUpdateControlCoordinator.GetDebloatStatus().LiveStatus);
            }
            finally
            {
                WindowsUpdateControlCoordinator.ProbeHook = null;
                WindowsUpdateControlCoordinator.SoftwareDistributionBackupRootOverride = null;
                try { if (Directory.Exists(tempBackupRoot)) Directory.Delete(tempBackupRoot, true); } catch { }
            }
        }
    }
}
