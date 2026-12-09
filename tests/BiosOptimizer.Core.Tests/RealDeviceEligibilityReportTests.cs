using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using BiosOptimizer.Detection;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BiosOptimizer.Core.Tests
{
    /// <summary>
    /// READ-ONLY real-device eligibility report. Runs the production UniversalEligibilityEngine (the same
    /// EvaluateTierProfile path the UI uses) with the real Windows adapters over every shipped profile and
    /// writes a per-entry CSV. It never calls Apply / ExecutePlanAsync, so nothing on the machine is mutated.
    /// Opt-in: set EO_ELIGIBILITY_REPORT_DIR to an output folder (otherwise the test is a no-op).
    /// </summary>
    public sealed class RealDeviceEligibilityReportTests
    {
        [Fact]
        public void GenerateReadOnlyEligibilityReport_AllProfileEntries()
        {
            string? outDir = Environment.GetEnvironmentVariable("EO_ELIGIBILITY_REPORT_DIR");
            if (string.IsNullOrWhiteSpace(outDir)) return; // opt-in only
            Directory.CreateDirectory(outDir);

            string profilesDir = FindProfilesDir();
            string tmpBackup = Path.Combine(Path.GetTempPath(), "eo_elig_report_" + Guid.NewGuid().ToString("N"));

            var services = new ServiceCollection();
            services.AddSingleton<IWorkloadDetector, BiosOptimizer.CLI.Adapters.Workloads.EmulatorWorkloadDetector>();
            services.AddSingleton<IWorkloadDetector, BiosOptimizer.CLI.Adapters.Workloads.AdobeWorkloadDetector>();
            services.AddSingleton<IWorkloadDetector, BiosOptimizer.CLI.Adapters.Workloads.TopazWorkloadDetector>();
            services.AddSingleton<IWorkloadDetector, BiosOptimizer.CLI.Adapters.Workloads.GameWorkloadDetector>();
            services.AddSingleton<IProfileRepository>(_ => new ProfileRepository(profilesDir));
            services.AddSingleton<IEnvironmentDetector>(sp => new EnvironmentDetector(sp.GetServices<IWorkloadDetector>()));
            services.AddSingleton<IProcessSnapshot, ProcessSnapshot>();
            services.AddSingleton<ISafetyPolicy, BiosOptimizer.Safety.ProtectedTargetsPolicy>();
            services.AddSingleton<IVerificationEngine, BiosOptimizer.Safety.VerificationEngine>();
            services.AddSingleton<IServiceManager, BiosOptimizer.CLI.Adapters.WindowsServiceManager>();
            services.AddSingleton<IRegistryManager, BiosOptimizer.CLI.Adapters.WindowsRegistryManager>();
            services.AddSingleton<IScheduledTaskManager, BiosOptimizer.CLI.Adapters.WindowsScheduledTaskManager>();
            services.AddSingleton<IStartupManager, BiosOptimizer.CLI.Adapters.WindowsStartupManager>();
            services.AddSingleton<IPackageManager, BiosOptimizer.CLI.Adapters.WindowsPackageManager>();
            services.AddSingleton<BiosOptimizer.CLI.Adapters.Bios.IAcpiEvaluator, BiosOptimizer.CLI.Adapters.Bios.NullAcpiEvaluator>();
            services.AddSingleton<IProviderManager, BiosOptimizer.CLI.Adapters.Bios.ProviderManager>();
            services.AddSingleton<IBackupManager>(sp => new BackupManager(tmpBackup, sp.GetRequiredService<IRegistryManager>(), sp.GetRequiredService<IServiceManager>()));
            foreach (Type t in typeof(IActionHandler).Assembly.GetTypes()
                         .Where(t => t.IsClass && !t.IsAbstract && typeof(IActionHandler).IsAssignableFrom(t))
                         .OrderBy(t => t.FullName, StringComparer.Ordinal))
                services.AddSingleton(typeof(IActionHandler), t);
            services.AddSingleton<IActionRegistry>(sp =>
            {
                var r = new ActionRegistry();
                foreach (var h in sp.GetServices<IActionHandler>()) r.RegisterHandler(h);
                return r;
            });
            services.AddSingleton<TierEngine>();
            services.AddSingleton<UniversalEligibilityEngine>();

            using var provider = services.BuildServiceProvider();
            var engine = provider.GetRequiredService<UniversalEligibilityEngine>();
            var registry = provider.GetRequiredService<IActionRegistry>();
            var repo = provider.GetRequiredService<IProfileRepository>();

            var sb = new StringBuilder();
            sb.AppendLine("Profile,Id,Category,Action,Target,Handler,HandlerResolved,Status,EligibilityState,CurrentValue,TargetValue,RequiresAdmin,RequiresRestart,Reversible,ExecutionType,DeclaredVerification,DeclaredRollback,Reason");
            int total = 0;
            var byStatus = new SortedDictionary<string, int>();

            foreach (string file in Directory.GetFiles(profilesDir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
            {
                string tier = Path.GetFileNameWithoutExtension(file);
                var entries = (repo.LoadResolvedProfile(tier)?.Entries ?? new List<OptimizationEntry>())
                    .GroupBy(e => e.Id, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

                var plan = engine.EvaluateTierProfile(tier);
                foreach (var item in plan.Items.Concat(plan.DeferredItems).Concat(plan.ExcludedItems))
                {
                    entries.TryGetValue(item.Id, out var e);
                    var handler = registry.GetHandler(item.Action);
                    total++;
                    string status = item.CanonicalStatus;
                    byStatus[status] = byStatus.GetValueOrDefault(status) + 1;
                    sb.AppendLine(string.Join(",", new[]
                    {
                        tier, item.Id, item.Category, item.Action, item.Target,
                        handler?.GetType().Name ?? "NONE", (handler != null).ToString(),
                        status, item.EligibilityState.ToString(), item.CurrentValue, item.TargetValue,
                        item.RequiresAdmin.ToString(), item.RequiresRestart.ToString(), item.IsReversible.ToString(),
                        item.ExecutionType, e?.Verification ?? "", e?.Rollback ?? "", item.Reason
                    }.Select(Csv)));
                }
            }

            File.WriteAllText(Path.Combine(outDir, "v3_eligibility_report.csv"), sb.ToString(), new UTF8Encoding(true));
            File.WriteAllText(Path.Combine(outDir, "v3_eligibility_summary.txt"),
                $"total rows: {total}\n" + string.Join("\n", byStatus.Select(kv => $"{kv.Key}: {kv.Value}")), Encoding.UTF8);
            Assert.True(total > 0);

            // The shipped UI routes Normal/Pro/Ultimate/MaximumPerformance/Apex through the Apex planner
            // (tier:scan -> ApexOptimizationEngine.PlanAsync); report that authoritative plan as well.
            var apex = new BiosOptimizer.Core.V4.Apex.ApexEligibilityEvaluator()
                .GeneratePlanAsync(new BiosOptimizer.Core.V4.Apex.ApexExecutionOptions { Profile = "MaximumPerformance" }, repo, registry)
                .GetAwaiter().GetResult();
            var ax = new StringBuilder();
            ax.AppendLine("CandidateId,Category,OriginProfile,MergedFrom,Action,Handler,Target,Current,TargetValue,Status,Eligible,AlreadyOptimal,Protected,RequiresAdmin,RequiresRestart,SupportsBackup,VerificationMode,RollbackStrategy,Reason");
            var apexByStatus = new SortedDictionary<string, int>();
            foreach (var c in apex.Candidates)
            {
                apexByStatus[c.EligibilityStatus] = apexByStatus.GetValueOrDefault(c.EligibilityStatus) + 1;
                ax.AppendLine(string.Join(",", new[]
                {
                    c.CandidateId, c.Category.ToString(), c.OriginProfile, string.Join("/", c.MergedFromProfiles), c.ActionType,
                    registry.GetHandler(c.ActionType)?.GetType().Name ?? "NONE", c.Target, c.CurrentValue, c.TargetValueDisplay,
                    c.EligibilityStatus, c.IsEligible.ToString(), c.IsAlreadyOptimal.ToString(), c.IsProtected.ToString(),
                    c.RequiresAdmin.ToString(), c.RequiresRestart.ToString(), c.SupportsBackup.ToString(),
                    c.VerificationMode, c.RollbackStrategy, c.ExclusionExplanation
                }.Select(Csv)));
            }
            File.WriteAllText(Path.Combine(outDir, "apex_eligibility_report.csv"), ax.ToString(), new UTF8Encoding(true));
            File.WriteAllText(Path.Combine(outDir, "apex_eligibility_summary.txt"),
                $"apex candidates: {apex.Candidates.Count} (dedup {apex.DeduplicatedCount}); admin={apex.HardwareProfile.IsAdministrator}\n" +
                string.Join("\n", apexByStatus.Select(kv => $"{kv.Key}: {kv.Value}")), Encoding.UTF8);
            Assert.True(apex.Candidates.Count > 50);
            try { Directory.Delete(tmpBackup, true); } catch { }
        }

        private static string Csv(string? s)
        {
            s ??= "";
            s = s.Replace("\r", " ").Replace("\n", " ");
            return "\"" + s.Replace("\"", "\"\"") + "\"";
        }

        private static string FindProfilesDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                string c = Path.Combine(dir.FullName, "profiles");
                if (File.Exists(Path.Combine(c, "Normal.json")) && File.Exists(Path.Combine(c, "Ultimate.json"))) return c;
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("profiles");
        }
    }
}
