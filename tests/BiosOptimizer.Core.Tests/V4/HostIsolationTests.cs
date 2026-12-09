#nullable enable
using System;
using System.IO;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations.Services;
using BiosOptimizer.Core.Interfaces;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    public class HostIsolationTests
    {
        [Fact]
        public void DefaultTestRun_UsesTemporaryDataAndBlocksRealChanges()
        {
            if (BiosOptimizer.Tests.Isolation.LiveTests.Enabled) return;

            Assert.StartsWith(Path.GetTempPath(), HostIsolation.CommonAppData, StringComparison.OrdinalIgnoreCase);
            Assert.StartsWith(Path.GetTempPath(), HostIsolation.LocalAppData, StringComparison.OrdinalIgnoreCase);

            // A service that does not exist, so nothing can change even if the block were missing.
            var ex = Assert.Throws<InvalidOperationException>(() =>
                new WindowsServiceManager().SetStartupType("EoNoSuchService_Isolation", ServiceStartupType.Manual));
            Assert.Contains("blocked by test isolation", ex.Message);
        }
    }
}
