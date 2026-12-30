#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Intelligence;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.IPC.Contracts;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("UnifiedSettingsSerial")]
    public class V4PostUpgradeCriticalValidationTests : IDisposable
    {
        private readonly string _tempDir;

        public V4PostUpgradeCriticalValidationTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), "EO_CriticalVal_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try { Directory.Delete(_tempDir, true); } catch { }
        }

        [Theory]
        [InlineData("svchost")]
        [InlineData("svchost.exe")]
        [InlineData("dllhost")]
        [InlineData("dllhost.exe")]
        [InlineData("taskhostw")]
        [InlineData("taskhostw.exe")]
        [InlineData("sihost")]
        [InlineData("sihost.exe")]
        [InlineData("rundll32")]
        [InlineData("rundll32.exe")]
        public void T_CRIT_1_SharedServiceHosts_NeverKilledBySafetyKernel(string procName)
        {
            var kernel = new SafetyKernel();
            var proc = new ProcessIdentityDto
            {
                ProcessId = 9876,
                ProcessName = procName,
                DisplayName = "Shared Service Host",
                ServiceAssociation = "NonCriticalService"
            };

            var verdict = kernel.EvaluateProcessKill(
                proc,
                isGamingActive: false,
                isEditingActive: false,
                out string ruleCode,
                out string reason);

            Assert.Equal(SafetyVerdict.Deny, verdict);
            Assert.Equal("R02", ruleCode);
            Assert.Contains("protected against direct termination", reason, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData("svchost")]
        [InlineData("svchost.exe")]
        [InlineData("dllhost")]
        [InlineData("taskhostw")]
        [InlineData("sihost")]
        public void T_CRIT_2_SharedServiceHosts_NeverAllowedForProcessKill(string procName)
        {
            var kernel = new SafetyKernel();
            var proc = new ProcessIdentityDto
            {
                ProcessId = 4321,
                ProcessName = procName,
                DisplayName = procName,
                ServiceAssociation = "DiagTrack",
                SessionId = 0
            };

            var verdict = kernel.EvaluateProcessKill(
                proc,
                isGamingActive: false,
                isEditingActive: false,
                out string ruleCode,
                out string reason);

            Assert.Equal(SafetyVerdict.Deny, verdict);
            Assert.Equal("R02", ruleCode);
        }

        [Fact]
        public void T_CRIT_3_CrashDetector_ExecuteDeferredRecovery_ReplaysTransactionsAndPreventsLoops()
        {
            string sessionPath = Path.Combine(_tempDir, "last_session.json");
            string journalPath = Path.Combine(_tempDir, "rollback_journal.json");
            string blacklistPath = Path.Combine(_tempDir, "blacklist.json");

            var blacklist = new BugcheckBlacklist(blacklistPath);
            var detector = new CrashDetector(blacklist, sessionPath);
            var rollbackEngine = new V4RollbackEngine(journalPath);

            string batchId = "TEST-BATCH-RECOVERY-001";
            var session = new LastSessionLog
            {
                SessionId = batchId,
                LastActionTimestampUtc = DateTimeOffset.UtcNow,
                Actions = new List<LastSessionAction>
                {
                    new() { ActionSignature = "Service:DiagTrack", Description = "Stop DiagTrack", TimestampUtc = DateTimeOffset.UtcNow }
                }
            };
            detector.SaveLastSession(session);

            // Record a non-destructive transaction in the rollback journal for this batch
            // (Unknown TargetType intentionally fails closed in V4RollbackEngine)
            var tx = new V4TransactionRecord
            {
                TransactionId = Guid.NewGuid().ToString("N"),
                BatchId = batchId,
                TargetType = "ProcessManagement",
                TargetIdentifier = "TestBackgroundWorker",
                PreviousState = "Original",
                NewState = "Mutated",
                Timestamp = DateTime.UtcNow,
                Restored = false
            };
            rollbackEngine.RecordTransaction(tx);

            // Execute deferred recovery
            bool ok = detector.ExecuteDeferredRecovery(rollbackEngine, out string summary);

            Assert.True(ok);
            Assert.Contains("Deferred recovery executed", summary);

            // Verify original last_session.json was moved/archived to prevent infinite recovery loops
            Assert.False(File.Exists(sessionPath));

            // Verify transaction was marked as restored in the journal
            var updatedTxs = rollbackEngine.GetTransactions(batchId);
            Assert.True(updatedTxs[0].Restored);

            // Unknown TargetType must fail closed (never silently return true)
            Assert.False(V4RollbackEngine.Rollback(new V4TransactionRecord
            {
                TargetType = "UnknownSyntheticTargetType",
                TargetIdentifier = "test"
            }));
        }

        [Fact]
        public void T_CRIT_4_CrashDetector_ExecuteDeferredRecovery_RejectsStaleSessions()
        {
            string sessionPath = Path.Combine(_tempDir, "last_session_stale.json");
            string journalPath = Path.Combine(_tempDir, "rollback_journal_stale.json");

            var detector = new CrashDetector(null, sessionPath);
            var rollbackEngine = new V4RollbackEngine(journalPath);

            var staleSession = new LastSessionLog
            {
                SessionId = "OLD-BATCH-1999",
                LastActionTimestampUtc = DateTimeOffset.UtcNow.AddDays(-3), // 72 hours ago (> 48h)
                Actions = new List<LastSessionAction>
                {
                    new() { ActionSignature = "Tweak:Old", Description = "Old tweak", TimestampUtc = DateTimeOffset.UtcNow.AddDays(-3) }
                }
            };
            detector.SaveLastSession(staleSession);

            bool ok = detector.ExecuteDeferredRecovery(rollbackEngine, out string summary);

            Assert.False(ok);
            Assert.Contains("stale", summary, StringComparison.OrdinalIgnoreCase);
            Assert.False(File.Exists(sessionPath)); // Archived
        }

        [Fact]
        public void T_CRIT_5_CPUHeterogeneousTopologyEngine_UsesDetectedMasks()
        {
            var isolatedSnap = new HardwareSnapshot
            {
                Cpu = new CpuHardwareSnapshot
                {
                    LogicalProcessors = 16,
                    PerformanceCoreAffinityMask = 0x00FF,
                    EfficientCoreAffinityMask = 0xFF00
                }
            };

            var engine = new CPUHeterogeneousTopologyEngine(() => isolatedSnap);
            IntPtr pMask = engine.GetPerformanceCoreAffinityMask();
            IntPtr eMask = engine.GetEfficiencyCoreAffinityMask();

            Assert.Equal(new IntPtr(0x00FF), pMask);
            Assert.Equal(new IntPtr(0xFF00), eMask);
        }
    }
}
