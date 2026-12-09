#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    public enum ProcessLifecycleCategory
    {
        UserActiveApplication,
        UserActiveDependency,
        AutomaticBackgroundCandidate,
        UnknownOrAmbiguous
    }

    public sealed record ProcessLifecycleEvaluation(
        ProcessStableIdentity Identity,
        ProcessLifecycleCategory LifecycleCategory,
        SafetyDecisionResult Decision,
        string Publisher,
        string StartupOrigin,
        string SessionPresenceSummary,
        bool HasActiveUserSession);

    public sealed class LifecycleCycleResult
    {
        public bool EngineEnabled { get; init; }
        public AutonomousOperationMode EffectiveMode { get; init; }
        public int TotalProcessesEvaluated { get; init; }
        public int ProtectedUserActiveCount { get; init; }
        public int ProtectedDependenciesCount { get; init; }
        public int ProtectedSystemAndDriversCount { get; init; }
        public int UnknownProtectedCount { get; init; }
        public int CandidateCount { get; init; }
        public int TerminatedProcessesCount { get; init; }
        public int DeactivatedServicesCount { get; init; }
        public List<ProcessLifecycleEvaluation> Evaluations { get; } = new();
        public List<string> Messages { get; } = new();
    }

    /// <summary>
    /// Authoritative facade delegating all evaluation and execution calls through the single
    /// UnifiedLifecycleExecutor + BackgroundClassificationEngine pipeline.
    /// Zero separate execution paths exist.
    /// </summary>
    public sealed class ApplicationAwareLifecycleEngine
    {
        private static readonly Lazy<ApplicationAwareLifecycleEngine> _instance =
            new(() => new ApplicationAwareLifecycleEngine());
        public static ApplicationAwareLifecycleEngine Instance => _instance.Value;

        private readonly UnifiedDiscoveryAndIdentityEngine _discovery;
        private readonly BackgroundClassificationEngine _classifier;
        private readonly UnifiedLifecycleExecutor _executor;

        public ApplicationAwareLifecycleEngine(
            UnifiedDiscoveryAndIdentityEngine? discovery = null,
            BackgroundClassificationEngine? classifier = null,
            UnifiedLifecycleExecutor? executor = null)
        {
            _discovery = discovery ?? UnifiedDiscoveryAndIdentityEngine.Instance;
            _classifier = classifier ?? BackgroundClassificationEngine.Instance;
            _executor = executor ?? UnifiedLifecycleExecutor.Instance;
        }

        public static bool IsEngineEnabledFromSettings(AdaptiveProcessManagerConfig? runtimeConfig = null) =>
            UnifiedLifecycleExecutor.IsProcessKillerEnabledInSettings(runtimeConfig);

        public ProcessLifecycleEvaluation EvaluateProcess(
            ProcessStableIdentity identity,
            AutonomousOperationMode requestedMode,
            bool engineEnabled)
        {
            var cfg = new AdaptiveProcessManagerConfig
            {
                IsEnabled = engineEnabled,
                AutonomousMode = requestedMode
            };

            var snapshot = _discovery.GetOrCaptureSnapshot();
            DiscoveredProcessInfo procInfo = snapshot.ProcessByPid.TryGetValue(identity.ProcessId, out var existing)
                ? existing
                : new DiscoveredProcessInfo
                {
                    Identity = identity,
                    InstallDirectory = UnifiedDiscoveryAndIdentityEngine.ExtractInstallDir(identity.ExecutablePath)
                };

            var cls = _classifier.ClassifyProcess(procInfo, snapshot, cfg);
            return MapToLifecycleEvaluation(cls, engineEnabled, requestedMode);
        }

        public async Task<LifecycleCycleResult> RunBoundedCycleAsync(
            AdaptiveProcessManagerConfig config,
            bool forceDryRun = false)
        {
            var summary = await _executor.ExecutePipelineAsync(config, forceDryRun).ConfigureAwait(false);
            var evals = summary.ProcessResults
                .Select(r => MapToLifecycleEvaluation(r, summary.EngineEnabled, summary.EffectiveMode))
                .ToList();

            var result = new LifecycleCycleResult
            {
                EngineEnabled = summary.EngineEnabled,
                EffectiveMode = summary.EffectiveMode,
                TotalProcessesEvaluated = summary.EvaluatedProcessesCount,
                ProtectedUserActiveCount = evals.Count(e => e.LifecycleCategory == ProcessLifecycleCategory.UserActiveApplication),
                ProtectedDependenciesCount = evals.Count(e => e.LifecycleCategory == ProcessLifecycleCategory.UserActiveDependency),
                ProtectedSystemAndDriversCount = summary.ProcessResults.Count(r => r.LifecycleClass == CandidateLifecycleClass.Protected),
                UnknownProtectedCount = summary.UnknownProtectedCount,
                CandidateCount = summary.UnwantedBackgroundCount,
                TerminatedProcessesCount = summary.TerminatedProcessesCount,
                DeactivatedServicesCount = summary.StoppedServicesCount
            };
            result.Evaluations.AddRange(evals);
            result.Messages.AddRange(summary.Messages);
            return result;
        }

        public ProcessExecutionOutcome ExecuteSafeProcessTermination(
            ProcessStableIdentity identity,
            string auditTrigger = "Authoritative",
            bool allowExplicitInteractiveOperation = false)
        {
            var cfg = new AdaptiveProcessManagerConfig
            {
                IsEnabled = true,
                AutonomousMode = AutonomousOperationMode.PROTECTED_AUTONOMOUS
            };

            return _executor.TerminateProcessSafely(
                identity,
                cfg,
                auditTrigger,
                bypassEnabledCheckForExplicitUserAction: allowExplicitInteractiveOperation);
        }

        private static ProcessLifecycleEvaluation MapToLifecycleEvaluation(
            ProcessClassificationResult r,
            bool engineEnabled,
            AutonomousOperationMode mode)
        {
            ProcessLifecycleCategory cat = r.LifecycleClass switch
            {
                CandidateLifecycleClass.Active when r.DeterministicState == DeterministicProcessState.REQUIRED_CHILD_PROCESS
                    => ProcessLifecycleCategory.UserActiveDependency,
                CandidateLifecycleClass.Active
                    => ProcessLifecycleCategory.UserActiveApplication,
                CandidateLifecycleClass.UnwantedBackground
                    => ProcessLifecycleCategory.AutomaticBackgroundCandidate,
                _ => ProcessLifecycleCategory.UnknownOrAmbiguous
            };

            bool authorized = engineEnabled &&
                              mode == AutonomousOperationMode.PROTECTED_AUTONOMOUS &&
                              r.LifecycleClass == CandidateLifecycleClass.UnwantedBackground;

            var decision = new SafetyDecisionResult(
                r.Process.Identity,
                authorized ? DeterministicProcessState.TERMINATION_AUTHORIZED : r.DeterministicState,
                authorized,
                r.Reason,
                r.OwningApplication,
                authorized ? new[] { r.StartupOrigin } : Array.Empty<string>(),
                authorized ? Array.Empty<string>() : new[] { r.Reason },
                DateTime.UtcNow);

            return new ProcessLifecycleEvaluation(
                r.Process.Identity,
                cat,
                decision,
                r.Process.Publisher,
                r.StartupOrigin,
                r.HasActiveSession ? r.OwningApplication : "None",
                r.HasActiveSession);
        }
    }
}
