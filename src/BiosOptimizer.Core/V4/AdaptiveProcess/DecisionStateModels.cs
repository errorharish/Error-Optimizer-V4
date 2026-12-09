#nullable enable
using System;
using System.Collections.Generic;

namespace BiosOptimizer.Core.V4.AdaptiveProcess
{
    /// <summary>
    /// Explicit 17-state deterministic lifecycle and safety decision state model.
    /// NON-NEGOTIABLE PRINCIPLE: WINDOWS AND DRIVER COMPONENTS ARE PROTECTED.
    /// THIRD-PARTY APPLICATIONS RUN ONLY WHEN REQUIRED BY AN EXPLICIT USER APPLICATION SESSION.
    /// NEVER TERMINATE A USER-OPENED APPLICATION OR ANY PROCESS/SERVICE REQUIRED BY IT.
    /// </summary>
    public enum DeterministicProcessState
    {
        // 1-4: Protected User Applications (Never Terminate)
        USER_LAUNCHED_PROTECTED = 1,
        USER_LAUNCHED_BACKGROUND = 2,
        USER_LAUNCHED_MINIMIZED = 3,
        USER_LAUNCHED_TRAY = 4,

        // 5-6: Protected Dependencies (Never Terminate / Never Stop)
        REQUIRED_CHILD_PROCESS = 5,
        REQUIRED_SHARED_SERVICE = 6,

        // 7-9: Protected Operating System, Drivers & Security
        WINDOWS_SYSTEM_PROTECTED = 7,
        SECURITY_PROTECTED = 8,
        DRIVER_PROTECTED = 9,

        // 10-11: Fail-Closed Protection States (Ambiguity / Inconclusive Provenance)
        UNKNOWN_IDENTITY_PROTECTED = 10,
        DEPENDENCY_UNCERTAIN_PROTECTED = 11,

        // 12-13: Verified Candidates (Only these may proceed to evaluation)
        STARTUP_CANDIDATE = 12,
        UNOPENED_UNWANTED_CANDIDATE = 13,

        // 14-17: Authorization and Execution Outcomes
        TERMINATION_AUTHORIZED = 14,
        TERMINATION_BLOCKED = 15,
        TERMINATION_CANCELLED = 16,
        TERMINATION_VERIFIED = 17
    }

    /// <summary>
    /// Extension methods for DeterministicProcessState.
    /// </summary>
    public static class DeterministicProcessStateExtensions
    {
        public static bool IsProtected(this DeterministicProcessState state) =>
            state switch
            {
                DeterministicProcessState.USER_LAUNCHED_PROTECTED => true,
                DeterministicProcessState.USER_LAUNCHED_BACKGROUND => true,
                DeterministicProcessState.USER_LAUNCHED_MINIMIZED => true,
                DeterministicProcessState.USER_LAUNCHED_TRAY => true,
                DeterministicProcessState.REQUIRED_CHILD_PROCESS => true,
                DeterministicProcessState.REQUIRED_SHARED_SERVICE => true,
                DeterministicProcessState.WINDOWS_SYSTEM_PROTECTED => true,
                DeterministicProcessState.SECURITY_PROTECTED => true,
                DeterministicProcessState.DRIVER_PROTECTED => true,
                DeterministicProcessState.UNKNOWN_IDENTITY_PROTECTED => true,
                DeterministicProcessState.DEPENDENCY_UNCERTAIN_PROTECTED => true,
                DeterministicProcessState.TERMINATION_BLOCKED => true,
                DeterministicProcessState.TERMINATION_CANCELLED => true,
                _ => false
            };

        public static bool IsCandidate(this DeterministicProcessState state) =>
            state == DeterministicProcessState.STARTUP_CANDIDATE ||
            state == DeterministicProcessState.UNOPENED_UNWANTED_CANDIDATE;
    }

    /// <summary>
    /// Autonomous Operational Modes.
    /// </summary>
    public enum AutonomousOperationMode
    {
        /// <summary>
        /// Discover and classify processes without terminating anything.
        /// </summary>
        OBSERVE = 0,

        /// <summary>
        /// Generate proposed actions and explain why each candidate is or is not eligible. Do not execute actions.
        /// </summary>
        DRY_RUN = 1,

        /// <summary>
        /// Only verified candidates that pass all safety gates may be managed.
        /// </summary>
        PROTECTED_AUTONOMOUS = 2
    }

    /// <summary>
    /// Stable process identity snapshot guaranteed against PID recycling.
    /// </summary>
    public sealed record ProcessStableIdentity(
        int ProcessId,
        DateTime StartTimeUtc,
        string ProcessName,
        string ExecutablePath,
        int SessionId,
        int ParentProcessId,
        string ParentProcessName);

    /// <summary>
    /// Immutable safety evaluation result produced exclusively by SafetyDecisionEngine.
    /// </summary>
    public sealed record SafetyDecisionResult(
        ProcessStableIdentity Identity,
        DeterministicProcessState State,
        bool IsTerminationAuthorized,
        string Reason,
        string OwningApplication,
        IReadOnlyList<string> SatisfiedGates,
        IReadOnlyList<string> BlockedGates,
        DateTime DecisionTimeUtc)
    {
        public static SafetyDecisionResult Blocked(
            ProcessStableIdentity identity,
            DeterministicProcessState state,
            string reason,
            string owningApp = "") =>
            new(identity, state, false, reason, owningApp, Array.Empty<string>(), new[] { reason }, DateTime.UtcNow);

        public static SafetyDecisionResult Cancelled(
            ProcessStableIdentity identity,
            string cancelReason,
            string owningApp = "") =>
            new(identity, DeterministicProcessState.TERMINATION_CANCELLED, false, cancelReason, owningApp,
                Array.Empty<string>(), new[] { cancelReason }, DateTime.UtcNow);
    }

    /// <summary>
    /// Final execution outcome produced by AuthorizedExecutionEngine.
    /// </summary>
    public sealed record ProcessExecutionOutcome(
        ProcessStableIdentity Identity,
        bool Success,
        string Message,
        DeterministicProcessState FinalState,
        DateTime ExecutionTimeUtc);
}
