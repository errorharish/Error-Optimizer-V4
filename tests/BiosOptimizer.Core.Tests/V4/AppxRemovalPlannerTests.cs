#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using BiosOptimizer.Core.V4.Debloat;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    /// <summary>
    /// Locks the AppX removal *decision* that used to be made from process elevation alone. The failing
    /// client-PC path was: mere provisioning coerced the call into Remove-AppxPackage -AllUsers, which a
    /// Session 0 LocalSystem service is not allowed to issue, so every such package failed with 0x80070005.
    /// </summary>
    public sealed class AppxRemovalPlannerTests
    {
        private const string LocalAdminSid = "S-1-5-21-1004336348-1177238915-682003330-1001";
        private const string EntraUserSid = "S-1-12-1-3487534218-1183631148-2694587006-3075692986";
        private const string SecondUserSid = "S-1-5-21-1004336348-1177238915-682003330-1002";

        private const string BingNewsFullName = "Microsoft.BingNews_4.6.2.0_x64__8wekyb3d8bbwe";

        private static AppxRemovalFacts Facts(
            bool isSystem = true,
            bool isElevated = true,
            string? activeSid = LocalAdminSid,
            IEnumerable<string>? registered = null,
            bool provisioned = false,
            bool registrationEnumerationFailed = false)
            => new()
            {
                PackageFullName = BingNewsFullName,
                PackageFamilyName = "Microsoft.BingNews_8wekyb3d8bbwe",
                PackageName = "Microsoft.BingNews",
                IsRunningAsSystem = isSystem,
                IsElevated = isElevated,
                ActiveUserSid = activeSid,
                RegisteredUserSids = (registered ?? Array.Empty<string>()).ToList(),
                IsProvisioned = provisioned,
                RegistrationEnumerationFailed = registrationEnumerationFailed
            };

        [Fact]
        public void ProvisonedPackageRegisteredForInteractiveUser_DeprovisionsAndUnregistersThatUser()
        {
            var plan = AppxPackageRemover.BuildPlan(
                Facts(registered: new[] { LocalAdminSid }, provisioned: true),
                AppxRemovalScope.AllUsers);

            Assert.True(plan.DeprovisionStagedCopy);
            Assert.True(plan.UnregisterActiveUser);
            Assert.Empty(plan.OtherUserSids);
            Assert.False(plan.AlreadyAbsent);
            Assert.Null(plan.Blocker);
        }

        [Fact]
        public void PerUserPackage_IsRemovedOnlyForTheInteractiveUser()
        {
            var plan = AppxPackageRemover.BuildPlan(
                Facts(registered: new[] { LocalAdminSid }, provisioned: false),
                AppxRemovalScope.ActiveUser);

            Assert.False(plan.DeprovisionStagedCopy);
            Assert.True(plan.UnregisterActiveUser);
            Assert.Null(plan.Blocker);
        }

        [Fact]
        public void EntraIdUserSid_IsTreatedAsTheInteractiveUser()
        {
            var plan = AppxPackageRemover.BuildPlan(
                Facts(activeSid: EntraUserSid, registered: new[] { EntraUserSid }, provisioned: true),
                AppxRemovalScope.AllUsers);

            Assert.True(plan.UnregisterActiveUser);
            Assert.Empty(plan.OtherUserSids);
        }

        [Fact]
        public void PackageRegisteredOnlyForAnotherUser_IsDeferredNotFailed()
        {
            var plan = AppxPackageRemover.BuildPlan(
                Facts(registered: new[] { SecondUserSid }, provisioned: false),
                AppxRemovalScope.AllUsers);

            Assert.False(plan.UnregisterActiveUser);
            Assert.Single(plan.OtherUserSids);
            Assert.Equal(SecondUserSid, plan.OtherUserSids[0]);
            // A registration belonging to a non-interactive user must never turn into a hard failure for
            // the interactive user's run.
            Assert.Null(plan.Blocker);
        }

        [Fact]
        public void Session0WithNoInteractiveUser_BlocksWithDiagnosticsInsteadOfGuessingASid()
        {
            var plan = AppxPackageRemover.BuildPlan(
                Facts(activeSid: null, registered: Array.Empty<string>(), provisioned: true),
                AppxRemovalScope.ActiveUser);

            Assert.False(plan.UnregisterActiveUser);
            Assert.False(plan.DeprovisionStagedCopy);
            Assert.NotNull(plan.Blocker);
            Assert.Equal("0x80073CF1", plan.BlockerCode);
        }

        [Fact]
        public void StandardUser_DoesNotDeprovisionButStillRemovesOwnRegistration()
        {
            var plan = AppxPackageRemover.BuildPlan(
                Facts(isSystem: false, isElevated: false, registered: new[] { LocalAdminSid }, provisioned: true),
                AppxRemovalScope.AllUsers);

            Assert.False(plan.DeprovisionStagedCopy);
            Assert.True(plan.UnregisterActiveUser);
            Assert.Null(plan.Blocker);
        }

        [Fact]
        public void PackageAbsentEverywhere_IsAlreadyApplied()
        {
            var plan = AppxPackageRemover.BuildPlan(
                Facts(registered: Array.Empty<string>(), provisioned: false),
                AppxRemovalScope.AllUsers);

            Assert.True(plan.AlreadyAbsent);
            Assert.False(plan.UnregisterActiveUser);
            Assert.False(plan.DeprovisionStagedCopy);
            Assert.Null(plan.Blocker);
        }

        [Fact]
        public void RegistrationEnumerationFailure_StillAttemptsTheActiveUserRemoval()
        {
            var plan = AppxPackageRemover.BuildPlan(
                Facts(registered: Array.Empty<string>(), provisioned: false, registrationEnumerationFailed: true),
                AppxRemovalScope.ActiveUser);

            Assert.True(plan.UnregisterActiveUser);
            Assert.False(plan.AlreadyAbsent);
            Assert.Null(plan.Blocker);
        }

        [Theory]
        [InlineData("Microsoft.BingNews_4.6.2.0_x64__8wekyb3d8bbwe", "Microsoft.BingNews_8wekyb3d8bbwe", "Microsoft.BingNews")]
        [InlineData("Microsoft.WindowsCalculator_11.2210.0.0_x64__8wekyb3d8bbwe", "Microsoft.WindowsCalculator_8wekyb3d8bbwe", "Microsoft.WindowsCalculator")]
        [InlineData("Microsoft.XboxGamingOverlay_5.823.11262.0_x64__8wekyb3d8bbwe", "Microsoft.XboxGamingOverlay_8wekyb3d8bbwe", "Microsoft.XboxGamingOverlay")]
        public void IdentityDerivation_MatchesWindowsNaming(string fullName, string expectedFamily, string expectedName)
        {
            Assert.Equal(expectedFamily, AppxPackageRemover.DeriveFamilyName(fullName));
            Assert.Equal(expectedName, AppxPackageRemover.DerivePackageName(fullName));
        }

        [Fact]
        public void ProvisionedWithOnlyOtherUser_DeprovisionsStagedCopyAndDefersOtherProfile()
        {
            var plan = AppxPackageRemover.BuildPlan(
                Facts(isSystem: true, isElevated: true, activeSid: LocalAdminSid, registered: new[] { SecondUserSid }, provisioned: true),
                AppxRemovalScope.AllUsers);

            Assert.True(plan.DeprovisionStagedCopy);
            Assert.False(plan.UnregisterActiveUser);
            Assert.True(plan.ActiveUserAlreadyAbsent);
            Assert.Single(plan.OtherUserSids);
            Assert.Equal(SecondUserSid, plan.OtherUserSids[0]);
            Assert.Null(plan.Blocker);
        }

        [Fact]
        public void InteractiveUserSidValidation_AcceptsLocalDomainAndEntraId_AndRejectsSystemServiceAccounts()
        {
            Assert.True(BiosOptimizer.Core.Services.InteractiveUserResolver.IsInteractiveUserSid(LocalAdminSid));
            Assert.True(BiosOptimizer.Core.Services.InteractiveUserResolver.IsInteractiveUserSid(EntraUserSid));
            Assert.False(BiosOptimizer.Core.Services.InteractiveUserResolver.IsInteractiveUserSid("S-1-5-18"));
            Assert.False(BiosOptimizer.Core.Services.InteractiveUserResolver.IsInteractiveUserSid("S-1-5-19"));
            Assert.False(BiosOptimizer.Core.Services.InteractiveUserResolver.IsInteractiveUserSid("S-1-5-20"));
            Assert.False(BiosOptimizer.Core.Services.InteractiveUserResolver.IsInteractiveUserSid(null));
        }
    }
}
