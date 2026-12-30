#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BiosOptimizer.Core.V4.Debloat;
using Windows.Management.Deployment;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    /// <summary>
    /// Live, read-only probes of the AppX removal machinery. Nothing here mutates Windows state: the facts
    /// collector, the interactive-user resolution and the user-context launcher are exercised against the
    /// real OS so the Session 0 assumptions are validated, not just the pure planning function.
    /// </summary>
    public sealed class AppxRemovalLiveProbeTests
    {
        [Fact]
        public void CollectFacts_AgreesWithTheAuthoritativeRegistrationStore()
        {
            if (!OperatingSystem.IsWindows()) return;

            if (!InteractiveUserContext.TryResolve(out var session, out string resolveReason) || session == null)
            {
                // No console session attached (headless builder): the resolver is expected to say so, and
                // every removal is then reported as blocked with that reason instead of guessing a SID.
                Assert.False(string.IsNullOrWhiteSpace(resolveReason));
                return;
            }

            Assert.True(InteractiveUserResolverAccepts(session.Sid), $"Interactive SID '{session.Sid}' was not accepted.");

            var manager = new PackageManager();
            var probe = manager.FindPackagesForUser(session.Sid)
                .FirstOrDefault(p => !p.IsFramework && !p.IsResourcePackage);

            if (probe == null) return; // A profile with no removable package: nothing to compare.

            var facts = AppxPackageRemover.CollectFacts(probe.Id.FullName, null, out string activeSidReason);

            Assert.Equal(session.Sid, facts.ActiveUserSid, ignoreCase: true);
            Assert.False(facts.RegistrationEnumerationFailed, $"FindUsers failed for {probe.Id.FullName}.");
            Assert.Contains(facts.RegisteredUserSids, s => string.Equals(s, session.Sid, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(probe.Id.FamilyName, facts.PackageFamilyName, ignoreCase: true);
            Assert.Equal(probe.Id.Name, facts.PackageName, ignoreCase: true);
            Assert.True(string.IsNullOrEmpty(activeSidReason) || facts.ActiveUserSid != null);

            bool actuallyProvisioned = manager.FindProvisionedPackages().Any(p =>
                string.Equals(p.Id.FamilyName, probe.Id.FamilyName, StringComparison.OrdinalIgnoreCase));
            Assert.Equal(actuallyProvisioned, facts.IsProvisioned);

            var plan = AppxPackageRemover.BuildPlan(facts, AppxRemovalScope.AllUsers);
            Assert.True(plan.UnregisterActiveUser, "A package registered for the interactive user must be unregistered for them.");
            Assert.False(plan.AlreadyAbsent);
            Assert.Null(plan.Blocker);
            Assert.DoesNotContain(session.Sid, plan.OtherUserSids, StringComparer.OrdinalIgnoreCase);
        }

        [Fact]
        public void RunPowerShellAsUser_ExecutesInTheCurrentUserContext()
        {
            if (!OperatingSystem.IsWindows()) return;
            if (InteractiveUserContext.IsRunningAsSystem()) return; // Session 0 path needs a real console user

            var outcome = InteractiveUserContext.RunPowerShellAsUser("  $null = 0", TimeSpan.FromSeconds(60), asSelf: true);

            Assert.True(outcome.Started, outcome.Diagnostics);
            Assert.Equal(0, outcome.ExitCode);
        }

        [Fact]
        public void RunPowerShellAsUser_SurfacesTheRealErrorAndLeavesNoScratchFile()
        {
            if (!OperatingSystem.IsWindows()) return;
            if (InteractiveUserContext.IsRunningAsSystem()) return;

            string temp = Path.GetTempPath();
            var before = ScratchFiles(temp);

            var outcome = InteractiveUserContext.RunPowerShellAsUser("  throw 'appx-probe-failure'", TimeSpan.FromSeconds(60), asSelf: true);

            Assert.True(outcome.Started, outcome.Diagnostics);
            Assert.NotEqual(0, outcome.ExitCode);
            Assert.True(outcome.StandardError.Contains("appx-probe-failure", StringComparison.OrdinalIgnoreCase),
                $"Error text was not surfaced. stderr='{outcome.StandardError}' diagnostics='{outcome.Diagnostics}' exit={outcome.ExitCode}");
            Assert.Empty(ScratchFiles(temp).Except(before, StringComparer.OrdinalIgnoreCase));
        }

        [Fact]
        public void TryImpersonate_ReturnsEitherAScopeOrAnExplicitReason()
        {
            if (!OperatingSystem.IsWindows()) return;

            using var scope = InteractiveUserContext.TryImpersonate(out string reason);

            // Never a silent failure: either the thread token is set, or the caller is told exactly why not.
            if (scope == null)
                Assert.False(string.IsNullOrWhiteSpace(reason));
        }

        private static bool InteractiveUserResolverAccepts(string sid) =>
            BiosOptimizer.Core.Services.InteractiveUserResolver.IsInteractiveUserSid(sid);

        private static HashSet<string> ScratchFiles(string directory) =>
            Directory.Exists(directory)
                ? Directory.GetFiles(directory, "eo-appx-*.err").ToHashSet(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    }
}
