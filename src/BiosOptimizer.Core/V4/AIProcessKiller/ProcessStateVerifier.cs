#nullable enable
using System;
using System.Threading;

namespace BiosOptimizer.Core.V4.AIProcessKiller
{
    public sealed record StateVerificationResult(
        bool Verified,
        string ObservedAfterState,
        string Detail);

    /// <summary>
    /// Verifies actual OS state after cleanup execution (never reports fake success without live re-check).
    /// </summary>
    public sealed class ProcessStateVerifier
    {
        private readonly IProcessSystemControl _systemControl;

        public ProcessStateVerifier(IProcessSystemControl? systemControl = null)
        {
            _systemControl = systemControl ?? WindowsProcessSystemControl.Default;
        }

        public StateVerificationResult VerifyProcessTerminated(int pid, DateTime expectedStartUtc, string processName)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                bool alive = _systemControl.IsProcessAlive(pid, out DateTime actualStart);
                if (!alive)
                {
                    return new StateVerificationResult(true, "Terminated",
                        $"Confirmed PID {pid} ('{processName}') is no longer running.");
                }

                // PID reused by an unrelated newly spawned process means the original process exited
                if (expectedStartUtc != DateTime.MinValue &&
                    actualStart != DateTime.MinValue &&
                    Math.Abs((expectedStartUtc - actualStart).TotalSeconds) > 2.0)
                {
                    return new StateVerificationResult(true, "Terminated (PID recycled)",
                        $"Original PID {pid} ('{processName}') exited; PID now belongs to a different process.");
                }

                if (attempt < 2) Thread.Sleep(50);
            }

            return new StateVerificationResult(false, "StillRunning",
                $"Post-cleanup verification failed: process '{processName}' (PID {pid}) is still running.");
        }

        public StateVerificationResult VerifyServiceStopped(string serviceName)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (!_systemControl.IsServiceRunning(serviceName))
                {
                    return new StateVerificationResult(true, "Stopped",
                        $"Confirmed service '{serviceName}' stopped via SCM.");
                }
                if (attempt < 2) Thread.Sleep(100);
            }

            return new StateVerificationResult(false, "Running",
                $"Post-cleanup verification failed: service '{serviceName}' did not stop.");
        }
    }
}
