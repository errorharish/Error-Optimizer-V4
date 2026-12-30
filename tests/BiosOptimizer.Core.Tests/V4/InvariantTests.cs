#nullable enable
using System;
using System.Threading.Tasks;
using BiosOptimizer.Core.V4.Execution;
using BiosOptimizer.Core.V4.Planning;
using BiosOptimizer.Core.V4.Power;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.IPC.Contracts;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    public class InvariantTests
    {
        [Fact]
        public void T_INV_1_AssertAll_PassesOnHealthyHost()
        {
            InvariantChecks.InvariantTestHook = null;
            bool ok = InvariantChecks.AssertAll(out string failingCode);
            Assert.True(ok, $"Expected InvariantChecks.AssertAll to pass on host system, but failed with: {failingCode}");
            Assert.Empty(failingCode);
        }

        [Theory]
        [InlineData("I1")]
        [InlineData("I2")]
        [InlineData("I3")]
        [InlineData("I4")]
        [InlineData("I5")]
        [InlineData("I6")]
        [InlineData("I7")]
        [InlineData("I8")]
        [InlineData("I9")]
        [InlineData("I10")]
        public void T_INV_2_IndividualInvariantViolation_TriggersFalseInAssertAll(string invariantCode)
        {
            try
            {
                InvariantChecks.InvariantTestHook = code => code == invariantCode ? false : true;
                bool ok = InvariantChecks.AssertAll(out string failingCode);
                Assert.False(ok);
                Assert.Equal(invariantCode, failingCode);
            }
            finally
            {
                InvariantChecks.InvariantTestHook = null;
            }
        }

        [Fact]
        public void T_INV_2_LegacyMethodChecks_Preserved()
        {
            // I1: PID 0 and PID 4 must be flagged as non-terminable (CheckI1 returns false)
            Assert.False(InvariantChecks.CheckI1(0));
            Assert.False(InvariantChecks.CheckI1(4));
            Assert.True(InvariantChecks.CheckI1(1234));

            // I2: Driver service stop is rejected
            Assert.False(InvariantChecks.CheckI2(0x00000001)); // Kernel driver
            Assert.True(InvariantChecks.CheckI2(0x00000020));  // Win32 Share Process

            // I3: Boot/System start service stop is rejected
            Assert.False(InvariantChecks.CheckI3(0)); // Boot start
            Assert.False(InvariantChecks.CheckI3(1)); // System start
            Assert.True(InvariantChecks.CheckI3(3));  // Demand start

            // I4: Service that does not accept stop is rejected
            Assert.False(InvariantChecks.CheckI4(0x0)); // Does not accept stop
            Assert.True(InvariantChecks.CheckI4(0x1));  // Accepts stop

            // I10: Process with kernel callback cannot be terminated
            Assert.False(InvariantChecks.CheckI10(hasKernelCallback: true));
            Assert.True(InvariantChecks.CheckI10(hasKernelCallback: false));
        }

        [Fact]
        public void T_INV_3_BatteryOnLaptop_EnforcesPowerRules()
        {
            // When on laptop + battery, high performance aggressive plan is rejected by R14
            var decision = PowerPlanEngine.EvaluatePowerPlanAdjustment(isLaptop: true, isOnBattery: true);
            Assert.False(decision.AllowAggressivePlan);
            Assert.Contains("battery", decision.Reason, StringComparison.OrdinalIgnoreCase);

            // On AC / desktop, aggressive power plan is permitted
            var acDecision = PowerPlanEngine.EvaluatePowerPlanAdjustment(isLaptop: true, isOnBattery: false);
            Assert.True(acDecision.AllowAggressivePlan);

            // I9: System must always have a valid power plan
            Assert.True(InvariantChecks.CheckI9(Guid.NewGuid(), null));
            Assert.False(InvariantChecks.CheckI9(null, null));
        }

        [Fact]
        public void T_INV_4_AffinityAndWorkingSet_InvariantsPreserved()
        {
            // I7: Affinity mask with 0 processors is prohibited
            Assert.False(InvariantChecks.CheckI7(IntPtr.Zero));
            Assert.True(InvariantChecks.CheckI7((IntPtr)0x3));

            // I8: Target working set below minimum is prohibited
            Assert.False(InvariantChecks.CheckI8(10 * 1024)); // 10 KB
            Assert.True(InvariantChecks.CheckI8(500 * 1024)); // 500 KB
        }

        [Fact]
        public void T_R03_1_Lsass_Ppl_Denied_R03()
        {
            var kernel = new SafetyKernel();
            int lsassPid = 0;
            try
            {
                var lsassProcs = System.Diagnostics.Process.GetProcessesByName("lsass");
                if (lsassProcs.Length > 0) lsassPid = lsassProcs[0].Id;
            }
            catch { }

            var proc = new ProcessIdentityDto
            {
                ProcessId = lsassPid > 0 ? lsassPid : 9999,
                ProcessName = "lsass",
                DisplayName = "Local Security Authority Process",
                ExecutablePath = @"C:\Windows\System32\lsass.exe"
            };

            var verdict = kernel.EvaluateProcessKill(proc, false, false, out string ruleCode, out string reason);

            Assert.Equal(SafetyVerdict.Deny, verdict);
            Assert.Equal("R03", ruleCode);
        }

        [Fact]
        public void T_R03_2_NormalProcess_IsPplProtected_ReturnsFalse()
        {
            int currentPid = System.Diagnostics.Process.GetCurrentProcess().Id;
            bool isPpl = SafetyKernel.IsPplProtected(currentPid);

            Assert.False(isPpl);
        }

        [Fact]
        public void T_R05_1_Svchost_HostingKernelDriverService_Denied_R05()
        {
            var kernel = new SafetyKernel();
            SafetyKernel.ServiceTypeQueryHook = svc => svc == "DriverHostService" ? 0x00000001u : 0x00000020u; // SERVICE_KERNEL_DRIVER

            try
            {
                var proc = new ProcessIdentityDto
                {
                    ProcessId = 12345,
                    ProcessName = "svchost",
                    DisplayName = "Host Process for Windows Services",
                    ServiceAssociation = "DriverHostService"
                };

                var verdict = kernel.EvaluateProcessKill(proc, false, false, out string ruleCode, out string reason);

                Assert.Equal(SafetyVerdict.Deny, verdict);
                Assert.Equal("R05", ruleCode);
                Assert.Contains("DriverHostService", reason);
            }
            finally
            {
                SafetyKernel.ServiceTypeQueryHook = null;
            }
        }

        [Fact]
        public void T_R05_2_Svchost_HostingUserModeService_NotBlockedByR05()
        {
            SafetyKernel.ServiceTypeQueryHook = svc => 0x00000020u; // SERVICE_WIN32_SHARE_PROCESS (User Mode)

            try
            {
                var proc = new ProcessIdentityDto
                {
                    ProcessId = 12346,
                    ProcessName = "svchost",
                    DisplayName = "Host Process for Windows Services",
                    ServiceAssociation = "UserModeService"
                };

                bool hostsDriver = SafetyKernel.HostsKernelDriverService(proc, out string driverSvcName);

                Assert.False(hostsDriver);
                Assert.Empty(driverSvcName);
            }
            finally
            {
                SafetyKernel.ServiceTypeQueryHook = null;
            }
        }
    }
}
