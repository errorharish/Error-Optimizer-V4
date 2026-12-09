#nullable enable
using System;
using System.IO;
using System.Linq;
using BiosOptimizer.Core.V4.Rollback;
using BiosOptimizer.Core.V4.Verification;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    [Collection("SystemPerformanceOptimizerHooks")]
    public sealed class CoreVerifierNormalizationTests
    {
        [Theory]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "2")]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "0x2")]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "0x00000002")]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "Enabled (2)")]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "Prefer Performant P-Cores (2)")]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "2 (Enabled)")]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "Attributes=2")]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "Attributes=2 (Enabled)")]
        [InlineData(1, RegistryValueKind.DWord, "PowerMizerLevel", "PowerMizerLevel=1 (Prefer Maximum Performance)")]
        [InlineData(0, RegistryValueKind.DWord, "DisableDeleteNotify", "0 (Disabled on SSD)")]
        [InlineData(-1, RegistryValueKind.DWord, "NetworkThrottlingIndex", "Disabled (0xFFFFFFFF)")]
        [InlineData(-1, RegistryValueKind.DWord, "NetworkThrottlingIndex", "-1")]
        [InlineData(67108864, RegistryValueKind.DWord, "SvcHostSplitThresholdInKB", "67108864 KB (Grouped SvcHost)")]
        [InlineData("506", RegistryValueKind.String, "Flags", "Flags=506 (Shortcuts Disabled)")]
        [InlineData("0", RegistryValueKind.String, "MenuShowDelay", "0 ms (Instant Menus)")]
        [InlineData("High", RegistryValueKind.String, "Priority", "High Priority (High)")]
        public void MatchesNormalizedRegistryTarget_AcceptsValidNumericAndSemanticTargets(
            object actualValue,
            RegistryValueKind kind,
            string valueName,
            string targetState)
        {
            bool ok = OptimizationVerificationEngine.MatchesNormalizedRegistryTarget(
                actualValue,
                kind,
                valueName,
                targetState,
                out string message);

            Assert.True(ok, message);
            Assert.Contains("Verified", message, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData(1, RegistryValueKind.DWord, "Attributes", "Enabled (2)")]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "Enabled (1)")]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "0")]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "22")]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "Enabled")]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "OtherKey=2")]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "Enabled (1) or (2)")]
        [InlineData(2, RegistryValueKind.DWord, "Attributes", "High Priority (High)")]
        [InlineData("Low", RegistryValueKind.String, "Priority", "High Priority (High)")]
        [InlineData("20", RegistryValueKind.String, "Flags", "Flags=2 (Test)")]
        public void MatchesNormalizedRegistryTarget_RejectsMismatchesAndAmbiguousLabels(
            object actualValue,
            RegistryValueKind kind,
            string valueName,
            string targetState)
        {
            bool ok = OptimizationVerificationEngine.MatchesNormalizedRegistryTarget(
                actualValue,
                kind,
                valueName,
                targetState,
                out string message);

            Assert.False(ok, $"Expected mismatch for '{actualValue}' vs '{targetState}', got: {message}");
            Assert.Contains("Verification failed", message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void VerifyAction_HeteroSchedulingLiveRegistryLifecycle_VerifiesEnabled2AndRestoresOriginal1()
        {
            string relPath = @"Software\ErrorOptimizerTests_HeteroVerify_" + Guid.NewGuid().ToString("N");
            string fullKey = $@"HKCU\{relPath}\Attributes";
            string tempRollbackDir = Path.Combine(Path.GetTempPath(), "eo_v4_hetero_verify_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempRollbackDir);

            try
            {
                OptimizationVerificationEngine.ForceLiveRegistryVerificationForTests = true;

                // Start at initial original state Attributes = 1 (hidden)
                using (var key = Registry.CurrentUser.CreateSubKey(relPath, true))
                {
                    key.SetValue("Attributes", 1, RegistryValueKind.DWord);
                }

                var candidate = new OptimizationCandidateDto
                {
                    CandidateId = "TUNE_CORE_CPU_HETERO_SCHEDULING_POLICY",
                    TargetType = "CpuSetting",
                    TargetIdentifier = fullKey,
                    TargetState = "Enabled (2)",
                    InitialState = "1"
                };

                var verifier = new OptimizationVerificationEngine();

                // 1. Before mutation (Attributes = 1), verifier must fail honestly (1 != 2)
                bool preCheck = verifier.VerifyAction(candidate, out string preMsg);
                Assert.False(preCheck);
                Assert.Contains("is 1 (DWord)", preMsg, StringComparison.OrdinalIgnoreCase);

                // 2. Apply optimization (Attributes = 2) and record transaction
                using (var key = Registry.CurrentUser.OpenSubKey(relPath, true)!)
                {
                    key.SetValue("Attributes", 2, RegistryValueKind.DWord);
                }

                var rollback = new V4RollbackEngine(tempRollbackDir);
                string batchId = "V4-HETERO-VERIFY-" + Guid.NewGuid().ToString("N");
                rollback.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "Registry",
                    TargetIdentifier = fullKey,
                    PreviousState = "1",
                    NewState = "2",
                    Reason = "Core Intel Thread Director Heterogeneous Scheduling Policy"
                });

                // 3. Verifier must confirm DWORD 2 matches semantic target "Enabled (2)"
                bool postCheck = verifier.VerifyAction(candidate, out string postMsg);
                Assert.True(postCheck, postMsg);
                Assert.Contains("matches normalized numeric target 2", postMsg, StringComparison.OrdinalIgnoreCase);

                // 4. Rollback must restore exact original value 1 (preserves DWORD type)
                bool rbOk = rollback.RollbackBatch(batchId, out int restored, out int failed, out string rbSummary);
                Assert.True(rbOk, rbSummary);
                Assert.Equal(1, restored);
                Assert.Equal(0, failed);

                using (var verifyKey = Registry.CurrentUser.OpenSubKey(relPath, false)!)
                {
                    Assert.Equal(RegistryValueKind.DWord, verifyKey.GetValueKind("Attributes"));
                    Assert.Equal(1, Convert.ToInt32(verifyKey.GetValue("Attributes")));
                }

                // 5. After rollback to 1, verifier must once again reject "Enabled (2)"
                bool afterRbCheck = verifier.VerifyAction(candidate, out _);
                Assert.False(afterRbCheck);
            }
            finally
            {
                OptimizationVerificationEngine.ForceLiveRegistryVerificationForTests = false;
                try { Registry.CurrentUser.DeleteSubKeyTree(relPath, false); } catch { }
                try { if (Directory.Exists(tempRollbackDir)) Directory.Delete(tempRollbackDir, true); } catch { }
            }
        }
    }
}
