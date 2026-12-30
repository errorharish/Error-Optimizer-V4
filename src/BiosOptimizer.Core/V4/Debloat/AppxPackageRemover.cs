#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using BiosOptimizer.Core.Common;
using Windows.Management.Deployment;

namespace BiosOptimizer.Core.V4.Debloat
{
    /// <summary>
    /// Which AppX registration surface a removal is allowed to touch.
    /// <see cref="AllUsers"/> means "remove the interactive user's registration AND deprovision the staged
    /// copy", never "call Remove-AppxPackage -AllUsers", which is what fails with E_ACCESSDENIED from a
    /// Session 0 LocalSystem service.
    /// </summary>
    public enum AppxRemovalScope
    {
        ActiveUser = 0,
        AllUsers = 1
    }

    /// <summary>Facts the planner reasons over. Pure data so the decision is unit-testable off-device.</summary>
    public sealed class AppxRemovalFacts
    {
        public string PackageFullName { get; init; } = string.Empty;
        public string PackageFamilyName { get; init; } = string.Empty;
        public string PackageName { get; init; } = string.Empty;
        public bool IsRunningAsSystem { get; init; }
        public bool IsElevated { get; init; }
        public string? ActiveUserSid { get; init; }
        public IReadOnlyList<string> RegisteredUserSids { get; init; } = Array.Empty<string>();
        public bool IsProvisioned { get; init; }
        public bool RegistrationEnumerationFailed { get; init; }
        public bool ProvisionedEnumerationFailed { get; init; }
    }

    public sealed class AppxRemovalPlan
    {
        public bool DeprovisionStagedCopy { get; init; }
        public bool UnregisterActiveUser { get; init; }
        public IReadOnlyList<string> OtherUserSids { get; init; } = Array.Empty<string>();
        public bool AlreadyAbsent { get; init; }
        /// <summary>True when the interactive user has no registration, so this run owes them nothing.</summary>
        public bool ActiveUserAlreadyAbsent { get; init; }
        public string? Blocker { get; init; }
        public string? BlockerCode { get; init; }
        public string Summary { get; init; } = string.Empty;
    }

    public sealed record AppxRemovalOutcome(
        bool Removed,
        bool AlreadyAbsent,
        bool PendingReboot,
        bool Deprovisioned,
        bool DeferredOtherUsers,
        bool RequiresAdmin,
        string Method,
        string? NativeErrorCode,
        string? TargetSid,
        string? ExecutionIdentity,
        string Details);

    /// <summary>
    /// Removes an AppX/MSIX package from any execution context the product runs in: an elevated user process,
    /// or the LocalSystem Session 0 service. Per-user unregistration always happens in the interactive user's
    /// own token (thread impersonation, with a CreateProcessAsUser child-process fallback); the staged copy is
    /// removed with DeprovisionPackageForAllUsersAsync / Remove-AppxProvisionedPackage, which is the only
    /// supported way to retire that surface.
    /// </summary>
    public static class AppxPackageRemover
    {
        private const string ErrorAccessDenied = "0x80070005";
        private const string ErrorPackageNotFound = "0x80073CF1";
        private const string ErrorPackageNotRemovable = "0x80073CFA";

        private static readonly TimeSpan PerUserRemovalTimeout = TimeSpan.FromSeconds(90);

        public static AppxRemovalOutcome Remove(string packageFullName, AppxRemovalScope scope, string? packageFamilyNameHint = null)
        {
            if (string.IsNullOrWhiteSpace(packageFullName))
            {
                return new AppxRemovalOutcome(false, false, false, false, false, false,
                    "AppxPackageRemover", null, null, null, "Package full name was empty.");
            }

            HostIsolation.DemandHostMutation($"remove AppX package {packageFullName}");

            string executingIdentity = InteractiveUserContext.CurrentIdentityName();
            var facts = CollectFacts(packageFullName, packageFamilyNameHint, out string activeSidReason);

            string familyName = facts.PackageFamilyName;
            string? activeSid = facts.ActiveUserSid;
            bool isSystem = facts.IsRunningAsSystem;
            bool isElevated = facts.IsElevated;

            var plan = BuildPlan(facts, scope);

            if (plan.Blocker != null)
            {
                return new AppxRemovalOutcome(false, plan.AlreadyAbsent, false, false, false, !isElevated,
                    "AppxPackageRemover.Plan", plan.BlockerCode, activeSid, executingIdentity,
                    $"{plan.Blocker} [Package={packageFullName}, SID={activeSid ?? "none"}{(!string.IsNullOrWhiteSpace(activeSidReason) ? $", UserResolution={activeSidReason}" : string.Empty)}]");
            }

            if (plan.AlreadyAbsent)
            {
                return new AppxRemovalOutcome(true, true, false, false, false, false,
                    "AppxPackageRemover.Verify", null, activeSid, executingIdentity,
                    $"Package '{packageFullName}' is not registered for any user and is not staged in the provisioned store.");
            }

            var diagnostics = new List<string>();
            bool deprovisioned = false;
            bool perUserRemoved = false;
            bool deferredOtherUsers = false;
            bool pendingReboot = false;
            string? nativeCode = null;
            var methods = new List<string>();

            // --- 1. Retire the staged (provisioned) copy so new profiles never receive it again. ---
            if (plan.DeprovisionStagedCopy)
            {
                var (ok, code, detail) = Deprovision(familyName, packageFullName);
                deprovisioned = ok;
                methods.Add("DeprovisionPackageForAllUsersAsync");
                if (!ok)
                {
                    nativeCode ??= code;
                    diagnostics.Add($"Deprovision: {detail}");
                }
                else
                {
                    diagnostics.Add("Deprovision: staged copy removed from the provisioned store.");
                }
            }

            // --- 2. Unregister the interactive user's copy in that user's own context. ---
            if (plan.UnregisterActiveUser && facts.ActiveUserSid != null)
            {
                var (ok, code, method, detail, queued) = RemoveForActiveUser(packageFullName, facts.ActiveUserSid);
                perUserRemoved = ok;
                pendingReboot = queued;
                methods.Add(method);
                if (!ok)
                {
                    nativeCode ??= code;
                    diagnostics.Add($"Per-user removal ({method}): {detail}");
                }
                else
                {
                    diagnostics.Add(queued
                        ? $"Per-user removal ({method}): Windows queued the removal for {facts.ActiveUserSid}; sign-out or restart completes it."
                        : $"Per-user removal ({method}): registration removed for {facts.ActiveUserSid}.");
                }
            }

            // --- 3. Other users' registrations cannot safely be removed without their interactive tokens -> defer cleanly. ---
            if (plan.OtherUserSids.Count > 0)
            {
                foreach (string otherSid in plan.OtherUserSids)
                {
                    var (_, _, detail) = DeferOtherUserRemoval(otherSid);
                    deferredOtherUsers = true;
                    diagnostics.Add($"Other-user removal deferred for {otherSid}: {detail}");
                }
            }

            // --- 4. Verify against the live registration store; never trust the call's return alone. ---
            var (remainingSids, _) = EnumerateRegisteredUsers(packageFullName);
            var (stillProvisioned, _) = IsPackageProvisioned(packageFullName, familyName);

            bool activeStillRegistered = facts.ActiveUserSid != null &&
                                         remainingSids.Any(s => string.Equals(s, facts.ActiveUserSid, StringComparison.OrdinalIgnoreCase));

            if (activeStillRegistered)
            {
                var state = GetRegistrationState(packageFullName, facts.ActiveUserSid!);
                pendingReboot = pendingReboot || state.PendingRemoval || state.NeedsRemediation;
            }

            bool stagedCopyGone = scope != AppxRemovalScope.AllUsers || !stillProvisioned;
            bool onlyDeferredOtherUsersWithNoWork = plan.ActiveUserAlreadyAbsent && !plan.DeprovisionStagedCopy && deferredOtherUsers;
            bool removed = !onlyDeferredOtherUsersWithNoWork &&
                           !activeStillRegistered &&
                           stagedCopyGone &&
                           (perUserRemoved || !plan.UnregisterActiveUser);

            if (!removed && nativeCode == null && !onlyDeferredOtherUsersWithNoWork)
                nativeCode = activeStillRegistered ? ErrorPackageNotRemovable : ErrorAccessDenied;

            string methodSummary = methods.Count == 0
                ? (onlyDeferredOtherUsersWithNoWork ? "AppxPackageRemover.DeferredOtherUsers" : "AppxPackageRemover.NoOp")
                : string.Join(" + ", methods.Distinct(StringComparer.OrdinalIgnoreCase));
            string details = string.Join(" | ", diagnostics);
            if (plan.ActiveUserAlreadyAbsent && !plan.DeprovisionStagedCopy)
                details = $"Package was not registered for the interactive user ({facts.ActiveUserSid ?? "none"}) before this run. {details}".Trim();
            if (deferredOtherUsers)
                details += $" | Remaining registrations for other users ({string.Join(", ", remainingSids)}) are deferred cleanly: no interactive token exists for them in this session.";

            bool nothingOwedToActiveUser = plan.ActiveUserAlreadyAbsent && !plan.DeprovisionStagedCopy && !deferredOtherUsers;

            return new AppxRemovalOutcome(
                Removed: removed,
                AlreadyAbsent: nothingOwedToActiveUser,
                PendingReboot: pendingReboot,
                Deprovisioned: deprovisioned,
                DeferredOtherUsers: deferredOtherUsers,
                RequiresAdmin: !isElevated && (scope == AppxRemovalScope.AllUsers || facts.IsProvisioned),
                Method: methodSummary,
                NativeErrorCode: removed ? null : nativeCode,
                TargetSid: scope == AppxRemovalScope.AllUsers ? "AllUsers" : facts.ActiveUserSid,
                ExecutionIdentity: executingIdentity,
                Details: details);
        }

        /// <summary>
        /// Reads the live facts the plan is built from: the interactive user, every registration of this
        /// package, and whether a staged copy exists in the provisioned store. Read-only, so it is safe to
        /// call for diagnostics, eligibility revalidation and tests.
        /// </summary>
        internal static AppxRemovalFacts CollectFacts(string packageFullName, string? packageFamilyNameHint, out string activeSidReason)
        {
            string familyName = string.IsNullOrWhiteSpace(packageFamilyNameHint)
                ? DeriveFamilyName(packageFullName)
                : packageFamilyNameHint!;

            string? activeSid = null;
            activeSidReason = string.Empty;
            if (InteractiveUserContext.TryResolve(out var session, out string resolveReason) && session != null)
                activeSid = session.Sid;
            else
                activeSidReason = resolveReason;

            var (registeredSids, registrationFailed) = EnumerateRegisteredUsers(packageFullName);
            var (isProvisioned, provisionedFailed) = IsPackageProvisioned(packageFullName, familyName);

            return new AppxRemovalFacts
            {
                PackageFullName = packageFullName,
                PackageFamilyName = familyName,
                PackageName = DerivePackageName(packageFullName),
                IsRunningAsSystem = InteractiveUserContext.IsRunningAsSystem(),
                IsElevated = IsProcessElevated(),
                ActiveUserSid = activeSid,
                RegisteredUserSids = registeredSids,
                IsProvisioned = isProvisioned,
                RegistrationEnumerationFailed = registrationFailed,
                ProvisionedEnumerationFailed = provisionedFailed
            };
        }

        /// <summary>
        /// Pure planning step. No OS calls: given the facts, decide which surfaces may be retired and whether
        /// anything is left to do. Never returns a plan that calls Remove-AppxPackage -AllUsers.
        /// </summary>
        public static AppxRemovalPlan BuildPlan(AppxRemovalFacts facts, AppxRemovalScope scope)
        {
            ArgumentNullException.ThrowIfNull(facts);

            bool knownRegistration = !facts.RegistrationEnumerationFailed;
            bool activeRegistered = facts.ActiveUserSid != null &&
                                    facts.RegisteredUserSids.Any(s => string.Equals(s, facts.ActiveUserSid, StringComparison.OrdinalIgnoreCase));

            var otherSids = scope == AppxRemovalScope.AllUsers
                ? facts.RegisteredUserSids
                    .Where(s => !string.Equals(s, facts.ActiveUserSid, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList()
                : new List<string>();

            // Deprovision only when a staged copy is actually known to exist, or when the provisioned-store
            // enumeration failed and the state is unknown. Calling it against an absent staged copy returns
            // 0x80073CF1 ("package not found"), which is not a failure but is wasted work.
            bool deprovision = scope == AppxRemovalScope.AllUsers &&
                               facts.IsElevated &&
                               (facts.IsProvisioned || facts.ProvisionedEnumerationFailed);

            // Unregister the interactive user only when there is evidence of a registration for them, or when
            // the registration enumeration itself failed and the state cannot be trusted. A clean enumeration
            // that returns no SIDs means the package genuinely is not registered for anybody here.
            bool unregisterActive = facts.ActiveUserSid != null &&
                                    (activeRegistered || !knownRegistration);

            bool alreadyAbsent = !facts.IsProvisioned &&
                                 !facts.ProvisionedEnumerationFailed &&
                                 !activeRegistered &&
                                 otherSids.Count == 0 &&
                                 !facts.RegistrationEnumerationFailed;

            string? blocker = null;
            string? blockerCode = null;

            // The interactive user is not registered. That is not a failure for this run even when another
            // profile still holds a copy - that registration needs its own token, which this session does not
            // have, so it is reported as deferred and never as an error.
            bool activeUserAlreadyAbsent = knownRegistration && !activeRegistered;

            if (!alreadyAbsent && !unregisterActive && !deprovision)
            {
                if (facts.ActiveUserSid == null)
                {
                    blocker = "No interactive user session is available, so the per-user registration cannot be removed in its own context.";
                    blockerCode = ErrorPackageNotFound;
                }
                else if (activeUserAlreadyAbsent && otherSids.Count > 0)
                {
                    // Nothing owed to the interactive user; other profiles keep their copies.
                    blocker = null;
                }
                else if (!facts.IsElevated && (facts.IsProvisioned || scope == AppxRemovalScope.AllUsers))
                {
                    blocker = "Administrator privileges are required to deprovision the staged AppX copy.";
                    blockerCode = ErrorAccessDenied;
                }
                else
                {
                    blocker = "No removable registration or staged copy was found for this package.";
                    blockerCode = ErrorPackageNotRemovable;
                }
            }

            string summary = alreadyAbsent
                ? "Already absent: not registered for any user and not provisioned."
                : $"Deprovision={(deprovision ? "yes" : "no")}, unregisterActiveUser={(unregisterActive ? "yes" : "no")}, otherUsers={otherSids.Count}, blocker={blocker ?? "none"}";

            return new AppxRemovalPlan
            {
                DeprovisionStagedCopy = deprovision,
                UnregisterActiveUser = unregisterActive,
                OtherUserSids = otherSids,
                AlreadyAbsent = alreadyAbsent,
                ActiveUserAlreadyAbsent = activeUserAlreadyAbsent,
                Blocker = blocker,
                BlockerCode = blockerCode,
                Summary = summary
            };
        }

        private static (bool Ok, string? Code, string Method, string Detail, bool Pending) RemoveForActiveUser(
            string fullName, string activeSid)
        {
            // "Am I the user?" decides the path - not "am I SYSTEM?". A LocalService account or an elevated
            // administrator is not the user either, and deployment calls made under those tokens cannot
            // unregister the user's package.
            bool asSelf = InteractiveUserContext.IsCurrentProcessTheInteractiveUser(activeSid);

            // Each attempt is verified against the live registration store before the next one runs. A
            // deployment call can report success while the registration survives (queued, or serviced by a
            // different stack), and a per-user call made under the wrong token can report success while
            // touching nothing. Success is only what the store says.
            bool Attempt(Func<(bool Ok, string? Code, string Detail)> attempt, string method,
                         out string? code, out string detail, out bool pending)
            {
                var result = attempt();
                code = result.Code;
                detail = result.Detail;
                pending = false;

                if (!StillRegisteredForUser(fullName, activeSid))
                    return result.Ok;

                var state = GetRegistrationState(fullName, activeSid);
                if (state.PendingRemoval || state.NeedsRemediation)
                {
                    pending = true;
                    return true;
                }

                detail = $"{detail} Verification: package is still registered for {activeSid}.";
                return false;
            }

            if (asSelf)
            {
                if (Attempt(() => TryWinRtRemove(fullName, impersonate: false, out _), "RemovePackageAsync(current user)",
                            out string? directCode, out string directDetail, out bool directPending))
                    return (true, null, "RemovePackageAsync(current user)", directDetail, directPending);

                // The direct deployment call was refused: relaunch in a child bound to this same user token so
                // the deployment stack always sees a clean per-user caller.
                if (Attempt(() => RunPowerShellRemoveAsUser(fullName, asSelf: true), "Remove-AppxPackage(user token child process)",
                            out string? childCode, out string childDetail, out bool childPending))
                    return (true, null, "Remove-AppxPackage(user token child process)", childDetail, childPending);

                return (false, directCode ?? childCode, "RemovePackageAsync(current user)",
                    $"{directDetail}; child-process retry: {childDetail}", false);
            }

            // Session 0 (LocalSystem) or any other service identity: impersonate the interactive user first
            // (fast, in-process), then fall back to a child process carrying the user's primary token.
            if (Attempt(() => TryWinRtRemove(fullName, impersonate: true, out _), "RemovePackageAsync(impersonated interactive user)",
                        out string? impCode, out string impDetail, out bool impPending))
                return (true, null, "RemovePackageAsync(impersonated interactive user)", impDetail, impPending);

            if (Attempt(() => RunPowerShellRemoveAsUser(fullName, asSelf: false), "Remove-AppxPackage(interactive user token process)",
                        out string? viaChildCode, out string viaChildDetail, out bool viaChildPending))
                return (true, null, "Remove-AppxPackage(interactive user token process)", viaChildDetail, viaChildPending);

            return (false, impCode ?? viaChildCode,
                "RemovePackageAsync(impersonated interactive user)",
                $"{impDetail}; child-process fallback: {viaChildDetail}", false);
        }

        /// <summary>Live read of the per-user registration store. Unknown reads count as "still registered".</summary>
        private static bool StillRegisteredForUser(string fullName, string sid)
        {
            try
            {
                var manager = new PackageManager();
                return manager.FindPackagesForUser(sid)
                    .Any(p => string.Equals(p.Id.FullName, fullName, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return true;
            }
        }

        private static (bool Ok, string? Code, string Detail) TryWinRtRemove(string fullName, bool impersonate, out string detail)
        {
            detail = string.Empty;

            if (!impersonate)
            {
                try
                {
                    var result = RemoveCore(fullName);
                    detail = result.Detail;
                    return (result.Ok, result.Code, result.Detail);
                }
                catch (Exception ex)
                {
                    detail = $"RemovePackageAsync threw {ex.GetType().Name}: {ex.Message} (0x{ex.HResult:X8})";
                    return (false, $"0x{ex.HResult:X8}", detail);
                }
            }

            // Impersonation is a *thread* token: the deployment call must be made on this thread. Never hand it
            // to Task.Run, whose threadpool thread would carry the LocalSystem token again.
            using var scope = InteractiveUserContext.TryImpersonate(out string impersonationReason);
            if (scope == null)
            {
                detail = $"Interactive user impersonation unavailable: {impersonationReason}";
                return (false, null, detail);
            }

            try
            {
                var result = RemoveCore(fullName);
                detail = result.Detail;
                return (result.Ok, result.Code, result.Detail);
            }
            catch (Exception ex)
            {
                detail = $"RemovePackageAsync (impersonated) threw {ex.GetType().Name}: {ex.Message} (0x{ex.HResult:X8})";
                return (false, $"0x{ex.HResult:X8}", detail);
            }
        }

        private static (bool Ok, string Detail, string? Code) RemoveCore(string fullName)
        {
            var manager = new PackageManager();
            DeploymentResult result = manager.RemovePackageAsync(fullName).GetAwaiter().GetResult();

            if (result == null)
                return (false, "RemovePackageAsync returned no deployment result.", ErrorPackageNotRemovable);

            if (result.ExtendedErrorCode == null && string.IsNullOrWhiteSpace(result.ErrorText))
                return (true, "RemovePackageAsync reported success.", null);

            string code = result.ExtendedErrorCode != null
                ? $"0x{result.ExtendedErrorCode.HResult:X8}"
                : ErrorPackageNotRemovable;
            string text = string.IsNullOrWhiteSpace(result.ErrorText)
                ? result.ExtendedErrorCode?.Message ?? "(no error text)"
                : result.ErrorText.Trim();
            return (false, $"RemovePackageAsync failed: {text} ({code})", code);
        }

        private static (bool Ok, string? Code, string Detail) RunPowerShellRemoveAsUser(string fullName, bool asSelf)
        {
            string escaped = fullName.Replace("'", "''");
            string script = $"  Remove-AppxPackage -Package '{escaped}' -ErrorAction Stop";
            var outcome = InteractiveUserContext.RunPowerShellAsUser(script, PerUserRemovalTimeout, asSelf);

            if (!outcome.Started)
                return (false, null, outcome.Diagnostics);

            if (outcome.ExitCode == 0)
                return (true, null, outcome.Diagnostics);

            string code = ExtractHResult(outcome.StandardError) ?? ErrorAccessDenied;
            string detail = string.IsNullOrWhiteSpace(outcome.StandardError)
                ? outcome.Diagnostics
                : outcome.StandardError;
            return (false, code, detail);
        }

        private static (bool Ok, string? Code, string Detail) DeferOtherUserRemoval(string sid)
        {
            // Never issue RemovePackageAsync(RemoveForAllUsers) / Remove-AppxPackage -AllUsers from Session 0:
            // without that other user's interactive token Windows refuses the call with 0x80070005.
            return (false, null, $"No interactive user token is active for SID '{sid}'; leaving other profile untouched.");
        }

        private static (bool Ok, string? Code, string Detail) Deprovision(string familyName, string packageFullName)
        {
            if (string.IsNullOrWhiteSpace(familyName))
                return (false, null, "Package family name is unknown, so the staged copy cannot be deprovisioned.");

            string? winrtFailureCode = null;
            string? winrtFailureText = null;
            try
            {
                var manager = new PackageManager();
                DeploymentResult result = manager.DeprovisionPackageForAllUsersAsync(familyName).GetAwaiter().GetResult();

                if (result == null || (result.ExtendedErrorCode == null && string.IsNullOrWhiteSpace(result.ErrorText)))
                {
                    var (stillProv, _) = IsPackageProvisioned(packageFullName, familyName);
                    if (!stillProv)
                        return (true, null, "DeprovisionPackageForAllUsersAsync completed.");
                    winrtFailureText = "DeprovisionPackageForAllUsersAsync succeeded, but provisioned entry remained present.";
                }
                else
                {
                    string code = result.ExtendedErrorCode != null
                        ? $"0x{result.ExtendedErrorCode.HResult:X8}"
                        : ErrorPackageNotRemovable;

                    if (string.Equals(code, ErrorPackageNotFound, StringComparison.OrdinalIgnoreCase))
                        return (true, null, "Package was not present in the provisioned store.");

                    winrtFailureCode = code;
                    winrtFailureText = string.IsNullOrWhiteSpace(result.ErrorText)
                        ? result.ExtendedErrorCode?.Message ?? "(no error text)"
                        : result.ErrorText.Trim();
                }
            }
            catch (Exception ex)
            {
                if (ex.HResult == unchecked((int)0x80073CF1))
                    return (true, null, "Package was not present in the provisioned store.");

                winrtFailureCode = $"0x{ex.HResult:X8}";
                winrtFailureText = $"DeprovisionPackageForAllUsersAsync threw {ex.GetType().Name}: {ex.Message}";
            }

            // DISM/PowerShell fallback for Windows 10/11 24H2-26H2 provisioned stubs that reject WinRT DeprovisionPackageForAllUsersAsync
            if (IsProcessElevated())
            {
                string escName = DerivePackageName(packageFullName).Replace("'", "''");
                string escFull = packageFullName.Replace("'", "''");
                string dismScript =
                    $"  $prov = @(Get-AppxProvisionedPackage -Online -ErrorAction Stop | Where-Object {{ $_.PackageName -eq '{escFull}' -or $_.DisplayName -eq '{escName}' }});\n" +
                    "  foreach ($p in $prov) { Remove-AppxProvisionedPackage -Online -PackageName $p.PackageName -ErrorAction Stop | Out-Null }";
                var dismOutcome = InteractiveUserContext.RunPowerShellAsUser(dismScript, PerUserRemovalTimeout, asSelf: true);
                if (dismOutcome.Started && dismOutcome.ExitCode == 0)
                {
                    var (stillProvAfterDism, _) = IsPackageProvisioned(packageFullName, familyName);
                    if (!stillProvAfterDism)
                        return (true, null, "Remove-AppxProvisionedPackage -Online completed and verified absent.");
                }
                else if (!string.IsNullOrWhiteSpace(dismOutcome.StandardError))
                {
                    winrtFailureText = $"{winrtFailureText}; DISM fallback: {dismOutcome.StandardError}";
                }
            }

            return (false, winrtFailureCode, winrtFailureText ?? "Deprovision failed.");
        }

        private static (List<string> Sids, bool Failed) EnumerateRegisteredUsers(string fullName)
        {
            try
            {
                var manager = new PackageManager();
                var sids = new List<string>();
                foreach (var user in manager.FindUsers(fullName))
                {
                    if (!string.IsNullOrWhiteSpace(user.UserSecurityId))
                        sids.Add(user.UserSecurityId!);
                }
                return (sids.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), false);
            }
            catch
            {
                return (new List<string>(), true);
            }
        }

        private static (bool Provisioned, bool Failed) IsPackageProvisioned(string fullName, string familyName)
        {
            string packageName = DerivePackageName(fullName);
            try
            {
                var manager = new PackageManager();
                foreach (var staged in manager.FindProvisionedPackages())
                {
                    string stagedFull = staged.Id.FullName ?? string.Empty;
                    string stagedFamily = staged.Id.FamilyName ?? string.Empty;
                    string stagedName = staged.Id.Name ?? string.Empty;

                    if (string.Equals(stagedFull, fullName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(stagedFamily, familyName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(stagedName, packageName, StringComparison.OrdinalIgnoreCase))
                        return (true, false);
                }
                return (false, false);
            }
            catch
            {
                return (false, true);
            }
        }

        private static (bool PendingRemoval, bool NeedsRemediation) GetRegistrationState(string fullName, string sid)
        {
            try
            {
                var manager = new PackageManager();
                var pkg = manager.FindPackagesForUser(sid).FirstOrDefault(p =>
                    string.Equals(p.Id.FullName, fullName, StringComparison.OrdinalIgnoreCase));

                if (pkg == null) return (false, false);

                try
                {
                    var status = pkg.Status;
                    if (!status.VerifyIsOK() && (status.NeedsRemediation || status.Disabled))
                        return (true, true);
                }
                catch { }

                return (false, false);
            }
            catch
            {
                return (false, false);
            }
        }

        private static bool IsProcessElevated()
        {
            if (!OperatingSystem.IsWindows()) return false;
            try
            {
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                if (identity.IsSystem) return true;
                return new System.Security.Principal.WindowsPrincipal(identity)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>"Microsoft.BingNews_4.6.2.0_x64__8wekyb3d8bbwe" -> "Microsoft.BingNews_8wekyb3d8bbwe".</summary>
        internal static string DeriveFamilyName(string fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return string.Empty;
            if (!fullName.Contains('_')) return fullName;
            int first = fullName.IndexOf('_');
            int last = fullName.LastIndexOf('_');
            if (last <= first) return fullName.Trim();
            return $"{fullName[..first]}_{fullName[(last + 1)..]}";
        }

        /// <summary>"Microsoft.BingNews_4.6.2.0_x64__8wekyb3d8bbwe" -> "Microsoft.BingNews".</summary>
        internal static string DerivePackageName(string fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName)) return string.Empty;
            int underscore = fullName.IndexOf('_');
            return underscore > 0 ? fullName[..underscore] : fullName.Trim();
        }

        private static string? ExtractHResult(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var match = Regex.Match(text, @"0x[0-9A-Fa-f]{8}");
            return match.Success ? match.Value.ToUpperInvariant() : null;
        }
    }
}
