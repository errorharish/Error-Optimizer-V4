using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Startup;
using BiosOptimizer.IPC.Contracts;
using BiosOptimizer.Service;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace BiosOptimizer.Core.Tests
{
    // Never call InProcessBackend.StartAsync here: it retires a real legacy service registration.
    [Collection("UnifiedSettingsSerial")]
    public class SingleProcessArchitectureTests
    {
        private sealed class FakeScm : ILegacyServiceControl
        {
            public readonly Dictionary<string, string> Registered = new(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Running = new(StringComparer.OrdinalIgnoreCase);
            public readonly List<string> Commands = new();
            public bool RefuseStop;
            public bool RefuseDelete;

            public string? GetImagePath(string serviceName) => Registered.GetValueOrDefault(serviceName);
            public bool IsStopped(string serviceName) => !Running.Contains(serviceName);

            public void RunSc(string arguments)
            {
                Commands.Add(arguments);
                string name = arguments.Split('"')[1];
                if (arguments.StartsWith("stop ") && !RefuseStop) Running.Remove(name);
                if (arguments.StartsWith("delete ") && !RefuseDelete) Registered.Remove(name);
            }
        }

        private const string OurImage = "\"C:\\Program Files\\Error Optimizer V4\\core\\BiosOptimizer.Service.exe\" --service";

        [Fact]
        public void LegacyService_IsDisarmedStoppedAndDeleted()
        {
            var scm = new FakeScm();
            scm.Registered["BiosOptimizer.Service"] = OurImage;
            scm.Running.Add("BiosOptimizer.Service");

            var result = LegacyServiceRemoval.EnsureRemoved(scm, 100);

            Assert.True(result.SafeToHostBackend);
            Assert.Equal(new[] { "BiosOptimizer.Service" }, result.Removed);
            Assert.Empty(scm.Registered);
            Assert.StartsWith("failure ", scm.Commands[0]);
            Assert.True(scm.Commands.FindIndex(c => c.StartsWith("stop ")) < scm.Commands.FindIndex(c => c.StartsWith("delete ")));
        }

        [Fact]
        public void LegacyService_ThatWillNotStop_BlocksSecondOwner()
        {
            var scm = new FakeScm { RefuseStop = true };
            scm.Registered["BiosOptimizer.Service"] = OurImage;
            scm.Running.Add("BiosOptimizer.Service");

            var result = LegacyServiceRemoval.EnsureRemoved(scm, 100);

            Assert.False(result.SafeToHostBackend);
            Assert.DoesNotContain(scm.Commands, c => c.StartsWith("delete "));
        }

        [Fact]
        public void LegacyService_PendingDeletion_IsReportedButSafe()
        {
            var scm = new FakeScm { RefuseDelete = true };
            scm.Registered["BiosOptimizer.Service"] = OurImage;

            var result = LegacyServiceRemoval.EnsureRemoved(scm, 100);

            Assert.True(result.SafeToHostBackend);
            Assert.Equal(new[] { "BiosOptimizer.Service" }, result.Remaining);
            Assert.Contains(scm.Commands, c => c.EndsWith("start= disabled"));
        }

        [Fact]
        public void UnrelatedServiceWithSameName_IsNotTouched()
        {
            var scm = new FakeScm();
            scm.Registered["BiosOptimizerService"] = "C:\\Vendor\\other.exe";

            var result = LegacyServiceRemoval.EnsureRemoved(scm, 100);

            Assert.True(result.SafeToHostBackend);
            Assert.Empty(scm.Commands);
        }

        [Fact]
        public void ElevatedAutostart_IsOnlyAllowedFromProgramFiles()
        {
            string installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Error Optimizer V4", "ERROR OPTIMIZER V4.exe");

            Assert.True(ElevatedLogonTask.IsProtectedInstallPath(installed));
            Assert.False(ElevatedLogonTask.IsProtectedInstallPath(Path.Combine(Path.GetTempPath(), "ERROR OPTIMIZER V4.exe")));
            Assert.False(ElevatedLogonTask.IsProtectedInstallPath(null));
        }

        [Fact]
        public void ElevatedAutostart_TaskLaunchesOnlyTheApplicationForTheSignedInUser()
        {
            string xml = ElevatedLogonTask.BuildXml(@"C:\Program Files\A & B\ERROR OPTIMIZER V4.exe", "--startup-background", "S-1-5-21-1");
            var doc = System.Xml.Linq.XDocument.Parse(xml);
            string Value(string name) => doc.Descendants().First(e => e.Name.LocalName == name).Value;

            Assert.Equal(@"C:\Program Files\A & B\ERROR OPTIMIZER V4.exe", Value("Command"));
            Assert.Equal("--startup-background", Value("Arguments"));
            Assert.Equal("HighestAvailable", Value("RunLevel"));
            Assert.Equal("InteractiveToken", Value("LogonType"));
            Assert.Equal("IgnoreNew", Value("MultipleInstancesPolicy"));
            Assert.Single(doc.Descendants(), e => e.Name.LocalName == "Exec");
        }

        [Fact]
        public async Task BackendComposition_RoutesRequestsInProcess()
        {
            using IHost host = InProcessBackend.BuildHost(includeWorkers: false);
            var router = host.Services.GetRequiredService<NamedPipeServer>();

            var version = await router.DispatchInProcessAsync(new IpcMessage { Type = IpcMessageType.GetVersion }, _ => { }, CancellationToken.None);
            var oversized = await router.DispatchInProcessAsync(
                new IpcMessage { Type = IpcMessageType.GetVersion, Payload = new string('x', 1048577) }, _ => { }, CancellationToken.None);

            Assert.True(version.Success, version.ErrorMessage);
            Assert.Contains("v2", version.Data);
            Assert.False(oversized.Success);
        }

        [Fact]
        public void BackendComposition_HostsEveryFormerServiceWorker()
        {
            using IHost host = InProcessBackend.BuildHost(includeWorkers: true);

            var workers = host.Services.GetServices<IHostedService>().Select(s => s.GetType().Name).ToList();

            Assert.Equal(
                new[] { "AdaptiveProcessWorker", "AutoOptimizeWorker", "LicenseSessionMonitorWorker", "LiveSystemMetricsService", "PolicySupervisorWorker" },
                workers.OrderBy(n => n, StringComparer.Ordinal));
        }

        [Fact]
        public void Packaging_ProducesNoServiceExecutableOrRegistration()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "ErrorOptimizerSetup.iss"))) dir = dir.Parent;
            Assert.NotNull(dir);
            string Read(params string[] parts) => File.ReadAllText(Path.Combine(new[] { dir!.FullName }.Concat(parts).ToArray()));

            string library = Read("src", "BiosOptimizer.Service", "BiosOptimizer.Service.csproj");
            string app = Read("prototype_standalone", "host", "PrototypeHost.csproj");
            string setup = Read("ErrorOptimizerSetup.iss");

            Assert.Contains("<OutputType>Library</OutputType>", library);
            Assert.DoesNotContain("PublishCompanionService", app);
            Assert.DoesNotContain("'create \"BiosOptimizer", setup);
            Assert.DoesNotContain("'start \"BiosOptimizer.Service\"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);\r\n  Result := True", setup);
            Assert.Contains("--register-startup", setup);
            Assert.Contains("--sync-startup", setup);
            Assert.Contains("RemoveLegacyBackgroundService()", setup);
            Assert.Contains("/delete /tn \"ERROR OPTIMIZER V4 Autostart\"", setup);
        }

        [Fact]
        public void SynchronizeSavedStartupState_HonorsSavedPreferenceWithoutMutatingSettings()
        {
            var prevRunner = ElevatedLogonTask.Runner;
            var prevUserReader = WindowsStartupRegistrar.UserRunReaderForTests;
            var prevUserWriter = WindowsStartupRegistrar.UserRunWriterForTests;
            var prevUserRemover = WindowsStartupRegistrar.UserRunRemoverForTests;
            string? registeredXml = null;
            string? runCmd = null;
            var calls = new List<string>();
            try
            {
                WindowsStartupRegistrar.UserRunReaderForTests = () => runCmd;
                WindowsStartupRegistrar.UserRunWriterForTests = (exe, a) => { runCmd = $"\"{exe}\" {a}".Trim(); return true; };
                WindowsStartupRegistrar.UserRunRemoverForTests = () => { runCmd = null; return true; };
                ElevatedLogonTask.Runner = args =>
                {
                    calls.Add(args);
                    if (args.StartsWith("/query ", StringComparison.OrdinalIgnoreCase))
                    {
                        return registeredXml == null ? (1, string.Empty) : (0, registeredXml);
                    }
                    if (args.StartsWith("/create ", StringComparison.OrdinalIgnoreCase))
                    {
                        int idx = args.IndexOf("/xml \"", StringComparison.OrdinalIgnoreCase);
                        string xmlFile = args.Substring(idx + 6).Split('"')[0];
                        registeredXml = File.ReadAllText(xmlFile);
                        return (0, "SUCCESS");
                    }
                    if (args.StartsWith("/delete ", StringComparison.OrdinalIgnoreCase))
                    {
                        registeredXml = null;
                        return (0, "SUCCESS");
                    }
                    return (0, string.Empty);
                };

                string fakeProgramFilesExe = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "Error Optimizer V4",
                    "ERROR OPTIMIZER V4.exe");

                var before = BiosOptimizer.Core.Implementations.Config.UnifiedSettingsStore.LoadSafe();

                // 1. Disabled saved preference ensures task absent even if previously created, and does not mutate settings
                registeredXml = ElevatedLogonTask.BuildXml(fakeProgramFilesExe, "--startup-background", "S-1-5-21-1");
                bool disabledSync = WindowsStartupRegistrar.Instance.SynchronizeSavedStartupState(false, true, fakeProgramFilesExe);
                Assert.True(disabledSync);
                Assert.Null(registeredXml);

                // 2. If exe exists on disk under Program Files, verify enabling creates exactly one task with matching visibility arg
                if (File.Exists(fakeProgramFilesExe))
                {
                    Assert.True(WindowsStartupRegistrar.Instance.SynchronizeSavedStartupState(true, true, fakeProgramFilesExe));
                    Assert.Contains("--startup-background", registeredXml);
                    Assert.True(WindowsStartupRegistrar.Instance.SynchronizeSavedStartupState(true, false, fakeProgramFilesExe));
                    Assert.Contains("--startup</Arguments>", registeredXml);
                    // Cleanup mock task state
                    Assert.True(WindowsStartupRegistrar.Instance.SynchronizeSavedStartupState(false, false, fakeProgramFilesExe));
                }

                var after = BiosOptimizer.Core.Implementations.Config.UnifiedSettingsStore.LoadSafe();
                Assert.Equal(before.StartWithWindows, after.StartWithWindows);
                Assert.Equal(before.StartMinimized, after.StartMinimized);
                Assert.Equal(before.AiOptimizationEnabled, after.AiOptimizationEnabled);
                Assert.Equal(before.AutoOptimizationEnabled, after.AutoOptimizationEnabled);
            }
            finally
            {
                ElevatedLogonTask.Runner = prevRunner;
                WindowsStartupRegistrar.UserRunReaderForTests = prevUserReader;
                WindowsStartupRegistrar.UserRunWriterForTests = prevUserWriter;
                WindowsStartupRegistrar.UserRunRemoverForTests = prevUserRemover;
            }
        }
    }
}
