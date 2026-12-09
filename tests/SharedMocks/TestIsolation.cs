#nullable enable
using System;
using System.IO;
using System.Runtime.CompilerServices;
using BiosOptimizer.Core.Common;
using Xunit;

namespace BiosOptimizer.Tests.Isolation
{
    /// <summary>
    /// By default a test run cannot change this PC: app data goes to a temporary folder, real Windows
    /// changes throw, and tests marked [LiveFact]/[LiveTheory] are skipped. Set EO_ALLOW_LIVE_TESTS=1
    /// only on a disposable machine or VM.
    /// </summary>
    internal static class LiveTests
    {
        public const string OptInVariable = "EO_ALLOW_LIVE_TESTS";

        public const string SkipReason = "Changes the real PC. Set EO_ALLOW_LIVE_TESTS=1 on a disposable VM to run.";

        public static bool Enabled => Environment.GetEnvironmentVariable(OptInVariable) == "1";

        [ModuleInitializer]
        internal static void Isolate()
        {
            if (Enabled) return;

            string root = Path.Combine(Path.GetTempPath(), "eo_test_data", $"{Environment.ProcessId}_{Guid.NewGuid():N}");
            HostIsolation.DataRootOverride = root;
            HostIsolation.BlockHostMutations = true;
            Directory.CreateDirectory(HostIsolation.CommonAppData);
            Directory.CreateDirectory(HostIsolation.LocalAppData);
        }
    }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class LiveFactAttribute : FactAttribute
    {
        public LiveFactAttribute()
        {
            if (!LiveTests.Enabled) Skip = LiveTests.SkipReason;
        }
    }

    [AttributeUsage(AttributeTargets.Method)]
    public sealed class LiveTheoryAttribute : TheoryAttribute
    {
        public LiveTheoryAttribute()
        {
            if (!LiveTests.Enabled) Skip = LiveTests.SkipReason;
        }
    }
}
