using System;
using System.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.ActionHandlers;
using BiosOptimizer.Detection;
using BiosOptimizer.Safety;
using BiosOptimizer.Core.Models;
using BiosOptimizer.CLI.Adapters.Workloads;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations.Cleaners;
using BiosOptimizer.Core.Implementations.Diagnostics;
using BiosOptimizer.Core.Implementations.Storage;
using BiosOptimizer.Core.Implementations.Tools;
using BiosOptimizer.Core.V4.Debloat;
using BiosOptimizer.Core.V4.Emulator;

namespace BiosOptimizer.Service
{
    internal static class BackendServiceRegistration
    {
        internal static void RegisterBackendServices(IServiceCollection services)
        {
            var exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
            var baseDir = !string.IsNullOrEmpty(exePath) ? Path.GetDirectoryName(exePath) : AppContext.BaseDirectory;
            var profilesDir = Path.Combine(baseDir ?? AppContext.BaseDirectory, "profiles");
            
            if (!Directory.Exists(profilesDir))
                profilesDir = Path.Combine(baseDir ?? "", "..", "profiles");
            if (!Directory.Exists(profilesDir))
                profilesDir = Path.Combine(Directory.GetCurrentDirectory(), "profiles");
            if (!Directory.Exists(profilesDir))
                profilesDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "profiles");
            if (!Directory.Exists(profilesDir))
                profilesDir = Path.Combine(BiosOptimizer.Core.Common.HostIsolation.LocalAppData, "ErrorOptimizer", "profiles");

            var workloadDetectors = new System.Collections.Generic.List<IWorkloadDetector>
            {
                new EmulatorWorkloadDetector(),
                new AdobeWorkloadDetector(),
                new TopazWorkloadDetector(),
                new GameWorkloadDetector()
            };

            IProfileRepository profileRepo = new ProfileRepository(profilesDir);
            IEnvironmentDetector envDetector = new EnvironmentDetector(workloadDetectors);
            IProcessSnapshot processSnapshot = new ProcessSnapshot();
            ISafetyPolicy safetyPolicy = new ProtectedTargetsPolicy();
            IVerificationEngine verificationEngine = new VerificationEngine();

            IServiceManager serviceManager = new BiosOptimizer.CLI.Adapters.WindowsServiceManager();
            IRegistryManager registryManager = new BiosOptimizer.CLI.Adapters.WindowsRegistryManager();
            IScheduledTaskManager taskManager = new BiosOptimizer.CLI.Adapters.WindowsScheduledTaskManager();
            IStartupManager startupManager = new BiosOptimizer.CLI.Adapters.WindowsStartupManager();
            IPackageManager packageManager = new BiosOptimizer.CLI.Adapters.WindowsPackageManager();
            BiosOptimizer.CLI.Adapters.Bios.IAcpiEvaluator acpiEvaluator = new BiosOptimizer.CLI.Adapters.Bios.NullAcpiEvaluator();
            IProviderManager providerManager = new BiosOptimizer.CLI.Adapters.Bios.ProviderManager(envDetector, acpiEvaluator);

            IActionRegistry actionRegistry = new ActionRegistry();
            actionRegistry.RegisterHandler(new SetServiceStartupHandler(serviceManager, safetyPolicy, verificationEngine));
            actionRegistry.RegisterHandler(new SetRegistryValueHandler(registryManager));
            actionRegistry.RegisterHandler(new DisableScheduledTaskHandler(taskManager));
            actionRegistry.RegisterHandler(new DisableStartupEntryHandler(startupManager));
            actionRegistry.RegisterHandler(new RemoveAppxPackageHandler(packageManager, safetyPolicy, verificationEngine));
            actionRegistry.RegisterHandler(new OptionalFeatureHandler());
            actionRegistry.RegisterHandler(new SetBiosSettingHandler(providerManager, verificationEngine));
            actionRegistry.RegisterHandler(new PowerPlanOptimizationHandler());
            actionRegistry.RegisterHandler(new PowerSettingOptimizationHandler());
            actionRegistry.RegisterHandler(new ProcessPriorityHandler());
            actionRegistry.RegisterHandler(new CpuAffinityHandler());
            actionRegistry.RegisterHandler(new ForegroundPriorityHandler());
            actionRegistry.RegisterHandler(new HagsConfigurationHandler());
            actionRegistry.RegisterHandler(new PagefileOptimizationHandler());
            actionRegistry.RegisterHandler(new DnsFlushHandler());
            actionRegistry.RegisterHandler(new TcpAutoTuningHandler());
            actionRegistry.RegisterHandler(new CongestionControlHandler());
            actionRegistry.RegisterHandler(new NetworkThrottlingHandler());
            actionRegistry.RegisterHandler(new VisualFxHandler());
            actionRegistry.RegisterHandler(new GpuPerformanceHandler());
            actionRegistry.RegisterHandler(new CpuParkingHandler());
            actionRegistry.RegisterHandler(new MouseOptimizationHandler());
            actionRegistry.RegisterHandler(new KeyboardOptimizationHandler());
            actionRegistry.RegisterHandler(new ManagedRegistryHealthHandler());
            actionRegistry.RegisterHandler(new GodModeHandler());
            actionRegistry.RegisterHandler(new SvchostSplitThresholdHandler());
            actionRegistry.RegisterHandler(new EvaluatePlatformKeyStatusHandler());
            actionRegistry.RegisterHandler(new EvaluateDbxRevocationListHandler());
            actionRegistry.RegisterHandler(new EvaluateFirmwareTpmVersionHandler());
            actionRegistry.RegisterHandler(new EvaluateModernStandbyS0ixHandler());
            actionRegistry.RegisterHandler(new PurgeStandbyListHandler());

            IOptimizationScoreEngine scoreEngine = new OptimizationScoreEngine();
            IBackupManager backupManager = new BackupManager(registryManager, serviceManager);
            ITierEngine tierEngine = new TierEngine(profileRepo, envDetector, actionRegistry, processSnapshot, backupManager);
            IUniversalEligibilityEngine universalEligibilityEngine = new UniversalEligibilityEngine(profileRepo, envDetector, actionRegistry, backupManager, packageManager, processSnapshot);
            var diagEngine = new DiagnosticsEngine();
            var storageEngine = new StorageEngine();
            var ramCleaner = new RamCleanupEngine();
            var tempCleaner = new TempCleanerEngine();

            // Singleton registrations
            services.AddSingleton<IEnvironmentDetector>(envDetector);
            services.AddSingleton<IProfileRepository>(profileRepo);
            services.AddSingleton<IActionRegistry>(actionRegistry);
            BiosOptimizer.Core.V4.Apex.ApexOptimizationEngine.ConfigureRuntimeDependencies(actionRegistry, profileRepo, envDetector);
            services.AddSingleton<IBackupManager>(backupManager);
            services.AddSingleton<IProcessReductionEngine, ProcessReductionEngine>();
            services.AddSingleton<IInputOptimizerEngine, InputOptimizerEngine>();
            services.AddSingleton<IRegistryTweakEngine, RegistryTweakEngine>();
            services.AddSingleton<INetworkOptimizerEngine, NetworkOptimizerEngine>();
            services.AddSingleton<ITierEngine>(tierEngine);
            services.AddSingleton<IUniversalEligibilityEngine>(universalEligibilityEngine);
            services.AddSingleton<UniversalEligibilityEngine>((UniversalEligibilityEngine)universalEligibilityEngine);
            services.AddSingleton<IProcessSnapshot>(processSnapshot);
            services.AddSingleton<IOptimizationScoreEngine>(scoreEngine);
            services.AddSingleton<IStartupManager>(startupManager);
            services.AddSingleton<IServiceManager>(serviceManager);
            services.AddSingleton<IProviderManager>(providerManager);
            services.AddSingleton(diagEngine);
            services.AddSingleton(storageEngine);
            services.AddSingleton(ramCleaner);
            services.AddSingleton(tempCleaner);
            services.AddSingleton<IPackageManager>(packageManager);
            services.AddSingleton<IAdbCommandExecutor, AdbCommandExecutor>();
            services.AddSingleton<AdbConnectionManager>();
            services.AddSingleton<EmulatorDiscoveryService>();
            services.AddSingleton<EmulatorBackupService>();
            services.AddSingleton<IEmulatorDebloaterService, EmulatorDebloaterService>();
            services.AddSingleton<IEmulatorPerformanceService, EmulatorPerformanceService>();
            services.AddSingleton(sp => new InstalledApplicationsService(
                sp.GetRequiredService<IPackageManager>(),
                host: null,
                backupManager: sp.GetRequiredService<IBackupManager>()));
            services.AddSingleton(sp => new UnifiedDebloatService(
                sp.GetRequiredService<IUniversalEligibilityEngine>(),
                sp.GetRequiredService<InstalledApplicationsService>()));
            services.AddSingleton<ILicensingService, BiosOptimizer.Core.Implementations.Licensing.PwfLicensingService>();
            services.AddSingleton<IReleaseIntegrityVerifier, ApplicationIntegrityReleaseVerifier>();
            services.AddSingleton<IUpdateService, BiosOptimizer.Core.Implementations.Updates.AutoUpdateService>();
        }

        private sealed class ApplicationIntegrityReleaseVerifier : IReleaseIntegrityVerifier
        {
            public ReleaseIntegrityCheckOutcome VerifyReleaseDirectory(string directoryPath)
            {
                var report = BiosOptimizer.Safety.ApplicationIntegrityGuard.VerifyInstallationIntegrity(
                    directoryPath,
                    enforceManifestOverride: true);
                return new ReleaseIntegrityCheckOutcome(
                    report.IsIntegrityVerified && report.IsCryptographicallyVerified,
                    report.Status == BiosOptimizer.Safety.ReleaseIntegrityStatus.ManifestSignatureInvalid,
                    report.VerifiedFileCount,
                    report.DiagnosticSummary);
            }
        }
    }
}
