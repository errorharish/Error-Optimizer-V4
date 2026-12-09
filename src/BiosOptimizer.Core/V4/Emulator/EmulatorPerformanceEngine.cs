#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.Emulator
{
    public sealed class PerformanceVerificationService
    {
        private readonly IAdbCommandExecutor _adb;
        public PerformanceVerificationService(IAdbCommandExecutor adb) => _adb = adb;

        public static bool ValuesMatch(string? actual, string? target)
        {
            if (string.IsNullOrWhiteSpace(actual) || string.IsNullOrWhiteSpace(target))
                return false;

            string a = actual.Trim();
            string t = target.Trim();
            if (a.Equals(t, StringComparison.OrdinalIgnoreCase))
                return true;

            if (decimal.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var da) &&
                decimal.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var dt))
            {
                return da == dt;
            }

            return false;
        }

        public async Task<(bool Ok, string Value, bool IsUnset)> ReadSettingAsync(
            string adbPath,
            string serial,
            EmulatorPerformanceTweakDefinition def,
            CancellationToken ct = default)
        {
            string cmd = def.Mechanism switch
            {
                EmulatorTweakMechanism.SystemProperty or EmulatorTweakMechanism.ReadOnlyProperty =>
                    $"-s {serial} shell getprop {def.Key}",
                _ =>
                    $"-s {serial} shell settings get {def.Namespace} {def.Key}"
            };

            var res = await _adb.RunAsync(adbPath, cmd, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            if (!res.Succeeded) return (false, string.Empty, true);

            string raw = res.StdOut.Trim();
            bool unset = string.IsNullOrEmpty(raw) || raw.Equals("null", StringComparison.OrdinalIgnoreCase);
            return (true, unset ? string.Empty : raw, unset);
        }

        public async Task<bool> CheckSystemPropertyWritePermissionAsync(string adbPath, string serial, CancellationToken ct = default)
        {
            var idRes = await _adb.RunAsync(adbPath, $"-s {serial} shell id", TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
            if (idRes.Succeeded && idRes.StdOut.Contains("uid=0", StringComparison.OrdinalIgnoreCase))
                return true;

            var probeRes = await _adb.RunAsync(adbPath, $"-s {serial} shell getprop service.adb.root", TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
            return probeRes.Succeeded && probeRes.StdOut.Trim() == "1";
        }

        public async Task<Dictionary<string, string>> ReadNamespaceBulkAsync(
            string adbPath,
            string serial,
            string scope,
            CancellationToken ct = default)
        {
            var (_, map) = await TryReadNamespaceBulkAsync(adbPath, serial, scope, ct).ConfigureAwait(false);
            return map;
        }

        public async Task<(bool Loaded, Dictionary<string, string> Map)> TryReadNamespaceBulkAsync(
            string adbPath,
            string serial,
            string scope,
            CancellationToken ct = default)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string cmd = scope == "prop" ? $"-s {serial} shell getprop" : $"-s {serial} shell settings list {scope}";
            var res = await _adb.RunAsync(adbPath, cmd, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            if (!res.Succeeded) return (false, map);
            if (string.IsNullOrWhiteSpace(res.StdOut)) return (true, map);

            foreach (var rawLine in res.StdOut.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (scope == "prop")
                {
                    if (line.StartsWith('[') && line.Contains("]: ["))
                    {
                        int split = line.IndexOf("]: [", StringComparison.Ordinal);
                        if (split > 1 && line.EndsWith(']'))
                        {
                            string k = line[1..split];
                            string v = line[(split + 4)..^1];
                            map[k] = v;
                        }
                    }
                }
                else
                {
                    int eq = line.IndexOf('=');
                    if (eq > 0)
                    {
                        map[line[..eq].Trim()] = line[(eq + 1)..].Trim();
                    }
                }
            }
            return (true, map);
        }
    }

    public sealed class EmulatorRollbackService
    {
        private readonly IAdbCommandExecutor _adb;
        private readonly AdbConnectionManager _conn;
        private readonly PerformanceVerificationService _verifier;
        private readonly EmulatorBackupService _backup;

        public EmulatorRollbackService(
            IAdbCommandExecutor adb,
            AdbConnectionManager conn,
            PerformanceVerificationService verifier,
            EmulatorBackupService backup)
        {
            _adb = adb;
            _conn = conn;
            _verifier = verifier;
            _backup = backup;
        }

        public async Task<EmulatorPerformanceBatchResponse> RollbackTweaksAsync(
            EmulatorInstanceDto target,
            EmulatorPerformanceRollbackRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var resp = new EmulatorPerformanceBatchResponse
            {
                InstanceId = target.InstanceId,
                DeviceSerial = target.DeviceSerial
            };

            var guest = await _conn.ProbeGuestReadinessAsync(target.AdbExecutablePath, target.DeviceSerial, ct).ConfigureAwait(false);
            if (!guest.IsGuestReady)
            {
                resp.AbortedDueToSafety = true;
                resp.AbortReason = guest.Message;
                resp.Message = guest.Message;
                return resp;
            }

            var history = _backup.GetPerformanceHistory()
                .Where(h => !h.RolledBack && h.Verified && h.Reversible)
                .ToList();

            if (!string.IsNullOrWhiteSpace(request.BatchId))
                history = history.Where(h => h.BatchId.Equals(request.BatchId, StringComparison.OrdinalIgnoreCase)).ToList();

            if (request.TweakIds.Count > 0)
            {
                var set = new HashSet<string>(request.TweakIds, StringComparer.OrdinalIgnoreCase);
                history = history.Where(h => set.Contains(h.TweakId) || set.Contains(h.Key)).ToList();
            }

            // Keep most recent entry per Key
            var latestPerKey = history
                .GroupBy(h => $"{h.Namespace}:{h.Key}", StringComparer.OrdinalIgnoreCase)
                .Select(g => g.OrderByDescending(x => x.TimestampUtc).First())
                .ToList();

            resp.RequestedCount = latestPerKey.Count;
            if (latestPerKey.Count == 0)
            {
                resp.Success = true;
                resp.Message = "No reversible applied performance history found to roll back.";
                return resp;
            }

            var rolledBackIds = new List<string>();
            for (int i = 0; i < latestPerKey.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var item = latestPerKey[i];
                int pct = 10 + (int)((i + 1) * 85.0 / latestPerKey.Count);
                progress?.Invoke(pct, $"Rolling back {item.Key} ({i + 1}/{latestPerKey.Count})...");

                var def = EmulatorPerformanceCatalog.All.FirstOrDefault(d => d.TweakId.Equals(item.TweakId, StringComparison.OrdinalIgnoreCase));

                if (def != null)
                {
                    var (preOk, preVal, preUnset) = await _verifier.ReadSettingAsync(target.AdbExecutablePath, target.DeviceSerial, def, ct).ConfigureAwait(false);
                    bool alreadyOriginal = preOk && (item.WasUnset ? preUnset : PerformanceVerificationService.ValuesMatch(preVal, item.PreviousValue));
                    if (alreadyOriginal)
                    {
                        resp.Results.Add(new EmulatorPerformanceTweakResultDto
                        {
                            TweakId = item.TweakId,
                            Key = item.Key,
                            PreviousValue = item.AppliedValue,
                            TargetValue = item.WasUnset ? "<unset>" : item.PreviousValue,
                            VerifiedValue = preVal,
                            Mechanism = item.Mechanism,
                            Succeeded = true,
                            Verified = true,
                            Reversible = true,
                            Status = EmulatorTweakStatus.RolledBack,
                            Message = "Already at original pre-optimization state (verified)."
                        });
                        resp.SucceededCount++;
                        resp.VerifiedCount++;
                        rolledBackIds.Add(item.EntryId);
                        continue;
                    }
                }

                string cmd;
                if (item.Mechanism == EmulatorTweakMechanism.SystemProperty)
                {
                    // Pass single quotes when clearing an unset property so Android sh passes empty arg2 to setprop cleanly
                    string valArg = string.IsNullOrEmpty(item.PreviousValue) ? "''" : $"\"{item.PreviousValue}\"";
                    cmd = $"-s {target.DeviceSerial} shell setprop {item.Key} {valArg}";
                }
                else if (item.WasUnset)
                {
                    cmd = $"-s {target.DeviceSerial} shell settings delete {item.Namespace} {item.Key}";
                }
                else
                {
                    cmd = $"-s {target.DeviceSerial} shell settings put {item.Namespace} {item.Key} \"{item.PreviousValue}\"";
                }

                var writeRun = await _adb.RunAsync(target.AdbExecutablePath, cmd, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                bool verified = writeRun.Succeeded;
                string readVal = string.Empty;

                if (def != null)
                {
                    var (_, v, unset) = await _verifier.ReadSettingAsync(target.AdbExecutablePath, target.DeviceSerial, def, ct).ConfigureAwait(false);
                    readVal = v;
                    verified = writeRun.Succeeded && (item.WasUnset ? unset : PerformanceVerificationService.ValuesMatch(v, item.PreviousValue));
                }

                resp.Results.Add(new EmulatorPerformanceTweakResultDto
                {
                    TweakId = item.TweakId,
                    Key = item.Key,
                    BeforeState = item.AppliedValue,
                    PreviousValue = item.AppliedValue,
                    TargetValue = item.WasUnset ? "<unset>" : item.PreviousValue,
                    AfterState = string.IsNullOrEmpty(readVal) ? "<unset>" : readVal,
                    VerifiedValue = readVal,
                    CommandResult = writeRun.Succeeded ? "OK" : writeRun.CombinedOutput,
                    VerificationResult = verified ? "VERIFIED_RESTORED" : "MISMATCH",
                    Mechanism = item.Mechanism,
                    Succeeded = verified,
                    Verified = verified,
                    Reversible = true,
                    Status = verified ? EmulatorTweakStatus.RolledBack : EmulatorTweakStatus.Failed,
                    EligibilityCategory = verified ? EmulatorEligibilityCategory.RESTORED : EmulatorEligibilityCategory.FAILED,
                    ClassificationLabel = verified ? "RESTORED" : "FAILED",
                    Message = verified ? "Rolled back and verified." : $"Rollback verification mismatch: {writeRun.CombinedOutput}"
                });

                if (verified)
                {
                    resp.SucceededCount++;
                    resp.VerifiedCount++;
                    rolledBackIds.Add(item.EntryId);
                }
                else
                {
                    resp.FailedCount++;
                }
            }

            _backup.MarkPerformanceEntriesRolledBack(rolledBackIds);
            resp.Success = resp.FailedCount == 0;
            resp.Message = $"Rolled back and verified {resp.VerifiedCount}/{resp.RequestedCount} tweaks ({resp.FailedCount} failed).";
            return resp;
        }
    }

    /// <summary>
    /// Inspects and executes the existing verified 83-setting EmulatorPerformanceCatalog against Android guest
    /// over ADB with real pre/post readback verification and zero synthetic claims.
    /// Powers Primary Button 3 ("One-Click Apply 80+ Pro Performance Tweaks & Verify").
    /// </summary>
    public sealed class EmulatorPerformanceEngine
    {
        private readonly IAdbCommandExecutor _adb;
        private readonly AdbConnectionManager _conn;
        private readonly PerformanceVerificationService _verifier;
        private readonly EmulatorBackupService _backup;

        public EmulatorPerformanceEngine(
            IAdbCommandExecutor adb,
            AdbConnectionManager conn,
            PerformanceVerificationService verifier,
            EmulatorBackupService backup)
        {
            _adb = adb;
            _conn = conn;
            _verifier = verifier;
            _backup = backup;
        }

        public async Task<EmulatorPerformanceScanResponse> InspectAllAsync(
            EmulatorInstanceDto target,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var resp = new EmulatorPerformanceScanResponse
            {
                InstanceId = target.InstanceId,
                DeviceSerial = target.DeviceSerial,
                AdbExecutablePath = target.AdbExecutablePath
            };

            var guest = await _conn.ProbeGuestReadinessAsync(target.AdbExecutablePath, target.DeviceSerial, ct).ConfigureAwait(false);
            if (!guest.IsGuestReady)
            {
                resp.Success = false;
                resp.Message = guest.Message;
                return resp;
            }

            progress?.Invoke(20, "Inspecting guest root capability, Android API level & live settings...");
            var guestCap = await _conn.ProbeGuestCapabilityAsync(target.AdbExecutablePath, target.DeviceSerial, target, ct).ConfigureAwait(false);
            var (sysLoaded, sysMap) = await _verifier.TryReadNamespaceBulkAsync(target.AdbExecutablePath, target.DeviceSerial, "system", ct).ConfigureAwait(false);
            var (secLoaded, secMap) = await _verifier.TryReadNamespaceBulkAsync(target.AdbExecutablePath, target.DeviceSerial, "secure", ct).ConfigureAwait(false);
            var (glbLoaded, glbMap) = await _verifier.TryReadNamespaceBulkAsync(target.AdbExecutablePath, target.DeviceSerial, "global", ct).ConfigureAwait(false);
            var (propLoaded, propMap) = await _verifier.TryReadNamespaceBulkAsync(target.AdbExecutablePath, target.DeviceSerial, "prop", ct).ConfigureAwait(false);

            var catalog = EmulatorPerformanceCatalog.All;
            resp.GuestCapability = guestCap;
            resp.HasRootForProperties = guestCap.RootAvailable;
            resp.TotalCount = catalog.Count;

            for (int i = 0; i < catalog.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var def = catalog[i];

                var (bulkLoaded, lookupMap) = def.Mechanism switch
                {
                    EmulatorTweakMechanism.AndroidSettingsSystem => (sysLoaded, sysMap),
                    EmulatorTweakMechanism.AndroidSettingsSecure => (secLoaded, secMap),
                    EmulatorTweakMechanism.SystemProperty or EmulatorTweakMechanism.ReadOnlyProperty => (propLoaded, propMap),
                    _ => (glbLoaded, glbMap)
                };

                bool foundBulk = lookupMap.TryGetValue(def.Key, out string? curVal);
                bool isUnset = !foundBulk || string.IsNullOrEmpty(curVal) || curVal.Equals("null", StringComparison.OrdinalIgnoreCase);

                // Fallback to per-key read only if bulk `settings list` failed to load on guest
                if (!bulkLoaded)
                {
                    var (_, singleVal, singleUnset) = await _verifier.ReadSettingAsync(target.AdbExecutablePath, target.DeviceSerial, def, ct).ConfigureAwait(false);
                    curVal = singleVal;
                    isUnset = singleUnset;
                    foundBulk = !singleUnset;
                }

                string valStr = curVal ?? string.Empty;
                var eval = EvaluateEligibility(def, guestCap, foundBulk, valStr, isUnset, bulkLoaded);

                string requiredPerm = ResolveRequiredPermission(def, guestCap);
                string opCmd = def.Mechanism switch
                {
                    EmulatorTweakMechanism.ReadOnlyProperty => $"Read-only `getprop {def.Key}` (boot property)",
                    EmulatorTweakMechanism.SystemProperty when guestCap.SuRootGranted && !guestCap.IsShellRoot =>
                        $"adb shell su -c \"setprop {def.Key} \\\"{def.RecommendedValue}\\\"\"",
                    EmulatorTweakMechanism.SystemProperty => $"adb shell setprop {def.Key} \"{def.RecommendedValue}\"",
                    _ => $"adb shell settings put {def.Namespace} {def.Key} \"{def.RecommendedValue}\""
                };

                string rbCmd = def.Mechanism switch
                {
                    EmulatorTweakMechanism.ReadOnlyProperty => "Not applicable (read-only)",
                    EmulatorTweakMechanism.SystemProperty => isUnset
                        ? $"adb shell setprop {def.Key} ''"
                        : $"adb shell setprop {def.Key} \"{valStr}\"",
                    _ => isUnset
                        ? $"adb shell settings delete {def.Namespace} {def.Key}"
                        : $"adb shell settings put {def.Namespace} {def.Key} \"{valStr}\""
                };

                if (eval.Category == EmulatorEligibilityCategory.ALREADY_OPTIMAL)
                {
                    resp.AlreadyOptimalCount++;
                    resp.AppliedCount++;
                }
                else if (eval.Category == EmulatorEligibilityCategory.ELIGIBLE)
                {
                    resp.EligibleCount++;
                    resp.NotAppliedCount++;
                    resp.RemainingCount++;
                    resp.CompatibleCount++;
                }
                else
                {
                    resp.IneligibleCount++;
                    switch (eval.Category)
                    {
                        case EmulatorEligibilityCategory.INELIGIBLE_ROOT_REQUIRED:
                            resp.RequiresPermissionCount++;
                            break;
                        case EmulatorEligibilityCategory.INELIGIBLE_PERMISSION_DENIED:
                            resp.RequiresPermissionCount++;
                            resp.PermissionDeniedCount++;
                            break;
                        case EmulatorEligibilityCategory.INELIGIBLE_UNSUPPORTED_ANDROID_VERSION:
                            resp.UnsupportedVersionCount++;
                            resp.UnsupportedCount++;
                            break;
                        case EmulatorEligibilityCategory.INELIGIBLE_SETTING_MISSING:
                            resp.SettingMissingCount++;
                            resp.UnsupportedCount++;
                            break;
                        default:
                            resp.DeviceUnsupportedCount++;
                            resp.UnsupportedCount++;
                            break;
                    }
                }
                if (eval.Category == EmulatorEligibilityCategory.ALREADY_OPTIMAL)
                    resp.CompatibleCount++;

                resp.Tweaks.Add(new EmulatorPerformanceTweakDto
                {
                    TweakId = def.TweakId,
                    OriginalOrder = def.OriginalOrder,
                    Key = def.Key,
                    RecommendedValue = def.RecommendedValue,
                    Mechanism = def.Mechanism,
                    Namespace = def.Namespace,
                    Category = def.Category,
                    Description = def.Description,
                    RequiresRestart = def.RequiresRestart,
                    Reversible = def.Reversible && eval.Compatible,
                    CompatibleWithGuest = eval.Compatible,
                    CompatibilityNote = eval.Reason,
                    RequiredPermission = requiredPerm,
                    OperationCommand = opCmd,
                    RollbackCommand = rbCmd,
                    CurrentValue = valStr,
                    IsUnset = isUnset,
                    MinAndroidSdk = def.MinAndroidSdk,
                    Status = eval.Status,
                    EligibilityCategory = eval.Category,
                    ClassificationLabel = eval.LegacyLabel,
                    StatusMessage = eval.Reason
                });
            }

            progress?.Invoke(100, $"Inspected all {catalog.Count} performance settings.");
            resp.Success = true;
            resp.Message = $"Inspected {resp.TotalCount} settings ({guestCap.RootStatusLabel}): {resp.EligibleCount} eligible, {resp.AlreadyOptimalCount} already optimal, {resp.IneligibleCount} ineligible ({resp.RequiresPermissionCount} root/perm, {resp.UnsupportedCount} unsupported).";
            return resp;
        }

        private sealed record EligibilityEval(
            EmulatorEligibilityCategory Category,
            EmulatorTweakStatus Status,
            string LegacyLabel,
            bool Compatible,
            string Reason);

        private static EligibilityEval EvaluateEligibility(
            EmulatorPerformanceTweakDefinition def,
            EmulatorGuestCapabilityDto cap,
            bool foundInTable,
            string curVal,
            bool isUnset,
            bool bulkTableLoaded)
        {
            if (!isUnset && PerformanceVerificationService.ValuesMatch(curVal, def.RecommendedValue))
            {
                return new(
                    EmulatorEligibilityCategory.ALREADY_OPTIMAL,
                    EmulatorTweakStatus.AlreadyOptimal,
                    "ALREADY_OPTIMAL",
                    true,
                    "Already matches recommended value on Android guest.");
            }

            if (def.Mechanism == EmulatorTweakMechanism.ReadOnlyProperty)
            {
                return new(
                    EmulatorEligibilityCategory.INELIGIBLE_DEVICE_UNSUPPORTED,
                    EmulatorTweakStatus.Unsupported,
                    "UNSUPPORTED",
                    false,
                    "INELIGIBLE — DEVICE UNSUPPORTED: Read-only `ro.*` Android boot property cannot be modified at runtime.");
            }

            if (def.Mechanism == EmulatorTweakMechanism.SystemProperty)
            {
                if (!string.IsNullOrEmpty(def.RequiredOemHint) &&
                    !string.IsNullOrEmpty(cap.DeviceManufacturer) &&
                    !cap.DeviceManufacturer.Contains(def.RequiredOemHint, StringComparison.OrdinalIgnoreCase) &&
                    isUnset)
                {
                    return new(
                        EmulatorEligibilityCategory.INELIGIBLE_DEVICE_UNSUPPORTED,
                        EmulatorTweakStatus.Unsupported,
                        "UNSUPPORTED",
                        false,
                        $"INELIGIBLE — DEVICE UNSUPPORTED: '{def.Key}' is OEM-specific ({def.RequiredOemHint}) and absent on {cap.DeviceManufacturer} {cap.DeviceModel}.");
                }

                if (!cap.RootAvailable)
                {
                    return new(
                        EmulatorEligibilityCategory.INELIGIBLE_ROOT_REQUIRED,
                        EmulatorTweakStatus.RequiresPermission,
                        "REQUIRES_PERMISSION",
                        false,
                        $"INELIGIBLE — ROOT REQUIRED: Requires uid=0 (`adb root` / `su`); non-root shell ({(string.IsNullOrWhiteSpace(cap.ShellIdentity) ? "uid=2000" : cap.ShellIdentity)}) cannot modify `{def.Key}`.");
                }

                return new(
                    EmulatorEligibilityCategory.ELIGIBLE,
                    EmulatorTweakStatus.NotApplied,
                    "ELIGIBLE",
                    true,
                    $"Eligible ({cap.RootMethod}): writable system property via setprop.");
            }

            // Android settings (global / system / secure)
            if (cap.AndroidSdkLevel > 0 && def.MinAndroidSdk > cap.AndroidSdkLevel && isUnset)
            {
                return new(
                    EmulatorEligibilityCategory.INELIGIBLE_UNSUPPORTED_ANDROID_VERSION,
                    EmulatorTweakStatus.Unsupported,
                    "UNSUPPORTED",
                    false,
                    $"INELIGIBLE — UNSUPPORTED ANDROID VERSION: `{def.Key}` requires Android API {def.MinAndroidSdk}+; guest runs Android {cap.AndroidVersion} (API {cap.AndroidSdkLevel}).");
            }

            if (def.VendorProprietaryKey && bulkTableLoaded && !foundInTable && isUnset)
            {
                return new(
                    EmulatorEligibilityCategory.INELIGIBLE_SETTING_MISSING,
                    EmulatorTweakStatus.Unsupported,
                    "UNSUPPORTED",
                    false,
                    $"INELIGIBLE — SETTING MISSING: Vendor/ROM key `{def.Key}` does not exist in guest `{def.Namespace}` settings table.");
            }

            return new(
                EmulatorEligibilityCategory.ELIGIBLE,
                EmulatorTweakStatus.NotApplied,
                "ELIGIBLE",
                true,
                $"Eligible: standard Android `{def.Namespace}` setting writable by ADB shell.");
        }

        private static string ResolveRequiredPermission(EmulatorPerformanceTweakDefinition def, EmulatorGuestCapabilityDto cap) => def.Mechanism switch
        {
            EmulatorTweakMechanism.ReadOnlyProperty => "Immutable at runtime (ro.* boot property)",
            EmulatorTweakMechanism.SystemProperty => cap.RootAvailable ? $"Root ({cap.RootMethod})" : "Root / Privileged ADB (uid=0)",
            EmulatorTweakMechanism.AndroidSettingsSecure => "ADB Shell (WRITE_SECURE_SETTINGS)",
            _ => "ADB Shell (WRITE_SETTINGS)"
        };

        public async Task<EmulatorPerformanceBatchResponse> ApplyTweaksAsync(
            EmulatorInstanceDto target,
            EmulatorPerformanceApplyRequest request,
            Action<int, string>? progress = null,
            CancellationToken ct = default)
        {
            var resp = new EmulatorPerformanceBatchResponse
            {
                InstanceId = target.InstanceId,
                DeviceSerial = target.DeviceSerial
            };

            var guest = await _conn.ProbeGuestReadinessAsync(target.AdbExecutablePath, target.DeviceSerial, ct).ConfigureAwait(false);
            if (!guest.IsGuestReady)
            {
                resp.AbortedDueToSafety = true;
                resp.AbortReason = guest.Message;
                resp.Message = $"Aborted: {guest.Message}";
                return resp;
            }

            var catalog = EmulatorPerformanceCatalog.All;
            if (request.TweakIds.Count > 0)
            {
                var set = new HashSet<string>(request.TweakIds, StringComparer.OrdinalIgnoreCase);
                catalog = catalog.Where(d => set.Contains(d.TweakId) || set.Contains(d.Key)).ToList();
            }

            resp.RequestedCount = catalog.Count;
            var guestCap = await _conn.ProbeGuestCapabilityAsync(target.AdbExecutablePath, target.DeviceSerial, target, ct).ConfigureAwait(false);
            resp.GuestCapability = guestCap;
            var (sysLoaded, sysMap) = await _verifier.TryReadNamespaceBulkAsync(target.AdbExecutablePath, target.DeviceSerial, "system", ct).ConfigureAwait(false);
            var (secLoaded, secMap) = await _verifier.TryReadNamespaceBulkAsync(target.AdbExecutablePath, target.DeviceSerial, "secure", ct).ConfigureAwait(false);
            var (glbLoaded, glbMap) = await _verifier.TryReadNamespaceBulkAsync(target.AdbExecutablePath, target.DeviceSerial, "global", ct).ConfigureAwait(false);
            var (propLoaded, propMap) = await _verifier.TryReadNamespaceBulkAsync(target.AdbExecutablePath, target.DeviceSerial, "prop", ct).ConfigureAwait(false);

            var historyEntries = new List<EmulatorPerformanceHistoryEntryDto>();

            for (int i = 0; i < catalog.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var def = catalog[i];
                int pct = 10 + (int)((i + 1) * 85.0 / Math.Max(1, catalog.Count));
                progress?.Invoke(pct, $"Evaluating/applying {def.Key} ({i + 1}/{catalog.Count})...");

                string reqPerm = ResolveRequiredPermission(def, guestCap);
                var (bulkLoaded, lookupMap) = def.Mechanism switch
                {
                    EmulatorTweakMechanism.AndroidSettingsSystem => (sysLoaded, sysMap),
                    EmulatorTweakMechanism.AndroidSettingsSecure => (secLoaded, secMap),
                    EmulatorTweakMechanism.SystemProperty or EmulatorTweakMechanism.ReadOnlyProperty => (propLoaded, propMap),
                    _ => (glbLoaded, glbMap)
                };

                // Capture live value on device
                var (_, prevVal, wasUnset) = await _verifier.ReadSettingAsync(target.AdbExecutablePath, target.DeviceSerial, def, ct).ConfigureAwait(false);
                bool foundBulk = lookupMap.ContainsKey(def.Key);
                var eval = EvaluateEligibility(def, guestCap, foundBulk, prevVal, wasUnset, bulkLoaded);
                string beforeStr = wasUnset ? "<unset>" : prevVal;

                if (eval.Category == EmulatorEligibilityCategory.ALREADY_OPTIMAL)
                {
                    resp.AlreadyOptimalCount++;
                    resp.VerifiedCount++;
                    resp.SucceededCount++;
                    resp.Results.Add(new EmulatorPerformanceTweakResultDto
                    {
                        TweakId = def.TweakId,
                        Key = def.Key,
                        BeforeState = beforeStr,
                        PreviousValue = prevVal,
                        TargetValue = def.RecommendedValue,
                        AfterState = beforeStr,
                        VerifiedValue = prevVal,
                        CommandResult = "Skipped (already matches target)",
                        VerificationResult = "VERIFIED_ALREADY_OPTIMAL",
                        Mechanism = def.Mechanism,
                        RequiredPermission = reqPerm,
                        Succeeded = true,
                        Verified = true,
                        Reversible = def.Reversible,
                        Status = EmulatorTweakStatus.AlreadyOptimal,
                        EligibilityCategory = EmulatorEligibilityCategory.ALREADY_OPTIMAL,
                        ClassificationLabel = "ALREADY_OPTIMAL",
                        Message = eval.Reason
                    });
                    continue;
                }

                // Strictly skip ALL INELIGIBLE operations without executing them
                if (eval.Category != EmulatorEligibilityCategory.ELIGIBLE)
                {
                    resp.IneligibleCount++;
                    resp.SkippedCount++;
                    bool isPerm = eval.Category is EmulatorEligibilityCategory.INELIGIBLE_ROOT_REQUIRED or EmulatorEligibilityCategory.INELIGIBLE_PERMISSION_DENIED;
                    if (isPerm) resp.RequiresPermissionCount++;
                    else resp.UnsupportedCount++;

                    resp.Results.Add(new EmulatorPerformanceTweakResultDto
                    {
                        TweakId = def.TweakId,
                        Key = def.Key,
                        BeforeState = beforeStr,
                        PreviousValue = prevVal,
                        TargetValue = def.RecommendedValue,
                        AfterState = beforeStr,
                        VerifiedValue = prevVal,
                        CommandResult = "Skipped by eligibility gate (not executed)",
                        VerificationResult = eval.Category.ToString(),
                        Mechanism = def.Mechanism,
                        RequiredPermission = reqPerm,
                        Unsupported = !isPerm,
                        RequiresPermission = isPerm,
                        Succeeded = false,
                        Verified = false,
                        Reversible = false,
                        Status = eval.Status,
                        EligibilityCategory = eval.Category,
                        ClassificationLabel = eval.LegacyLabel,
                        Message = eval.Reason
                    });
                    continue;
                }

                // Execute ONLY ELIGIBLE operation via verified ADB path
                string writeCmd = def.Mechanism == EmulatorTweakMechanism.SystemProperty
                    ? (guestCap.SuRootGranted && !guestCap.IsShellRoot
                        ? $"-s {target.DeviceSerial} shell su -c \"setprop {def.Key} \\\"{def.RecommendedValue}\\\"\""
                        : $"-s {target.DeviceSerial} shell setprop {def.Key} \"{def.RecommendedValue}\"")
                    : $"-s {target.DeviceSerial} shell settings put {def.Namespace} {def.Key} \"{def.RecommendedValue}\"";

                var writeRes = await _adb.RunAsync(target.AdbExecutablePath, writeCmd, TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);

                // Mandatory post-write readback verification
                var (readOk, afterVal, afterUnset) = await _verifier.ReadSettingAsync(target.AdbExecutablePath, target.DeviceSerial, def, ct).ConfigureAwait(false);
                string afterStr = afterUnset ? "<unset>" : afterVal;
                bool verified = writeRes.Succeeded &&
                                readOk &&
                                !afterUnset &&
                                PerformanceVerificationService.ValuesMatch(afterVal, def.RecommendedValue);

                bool permDenied = !verified &&
                                  (writeRes.CombinedOutput.Contains("SecurityException", StringComparison.OrdinalIgnoreCase) ||
                                   writeRes.CombinedOutput.Contains("Permission denial", StringComparison.OrdinalIgnoreCase) ||
                                   writeRes.CombinedOutput.Contains("not allowed", StringComparison.OrdinalIgnoreCase));

                if (permDenied)
                {
                    resp.RequiresPermissionCount++;
                    resp.IneligibleCount++;
                    resp.SkippedCount++;
                    resp.Results.Add(new EmulatorPerformanceTweakResultDto
                    {
                        TweakId = def.TweakId,
                        Key = def.Key,
                        BeforeState = beforeStr,
                        PreviousValue = prevVal,
                        TargetValue = def.RecommendedValue,
                        AfterState = afterStr,
                        VerifiedValue = afterVal,
                        CommandResult = writeRes.CombinedOutput,
                        VerificationResult = "INELIGIBLE_PERMISSION_DENIED",
                        Mechanism = def.Mechanism,
                        RequiredPermission = reqPerm,
                        RequiresPermission = true,
                        Succeeded = false,
                        Verified = false,
                        Reversible = false,
                        Status = EmulatorTweakStatus.RequiresPermission,
                        EligibilityCategory = EmulatorEligibilityCategory.INELIGIBLE_PERMISSION_DENIED,
                        ClassificationLabel = "REQUIRES_PERMISSION",
                        Message = $"INELIGIBLE — PERMISSION DENIED: Android guest rejected write for `{def.Key}` ({writeRes.CombinedOutput})."
                    });
                    continue;
                }

                if (verified && def.RequiresRestart) resp.RestartRequired = true;

                resp.Results.Add(new EmulatorPerformanceTweakResultDto
                {
                    TweakId = def.TweakId,
                    Key = def.Key,
                    BeforeState = beforeStr,
                    PreviousValue = prevVal,
                    TargetValue = def.RecommendedValue,
                    AfterState = afterStr,
                    VerifiedValue = afterVal,
                    CommandResult = writeRes.Succeeded ? "Exit 0" : writeRes.CombinedOutput,
                    VerificationResult = verified ? $"VERIFIED ({afterVal})" : $"READBACK_MISMATCH (got '{afterVal}')",
                    Mechanism = def.Mechanism,
                    RequiredPermission = reqPerm,
                    Succeeded = verified,
                    Verified = verified,
                    Reversible = def.Reversible,
                    Status = verified ? EmulatorTweakStatus.Applied : EmulatorTweakStatus.Failed,
                    EligibilityCategory = verified ? EmulatorEligibilityCategory.OPTIMIZED : EmulatorEligibilityCategory.FAILED,
                    ClassificationLabel = verified ? "OPTIMIZED" : "FAILED",
                    Message = verified
                        ? "Applied and verified via ADB readback."
                        : $"Write/readback verification failed (read='{afterVal}', err='{writeRes.CombinedOutput}')."
                });

                if (verified)
                {
                    resp.OptimizedCount++;
                    resp.SucceededCount++;
                    resp.VerifiedCount++;
                    historyEntries.Add(new EmulatorPerformanceHistoryEntryDto
                    {
                        BatchId = resp.BatchId,
                        InstanceId = target.InstanceId,
                        DeviceSerial = target.DeviceSerial,
                        TweakId = def.TweakId,
                        Key = def.Key,
                        Mechanism = def.Mechanism,
                        Namespace = def.Namespace,
                        PreviousValue = prevVal,
                        AppliedValue = afterVal,
                        WasUnset = wasUnset,
                        Verified = true,
                        Reversible = def.Reversible,
                        Message = "Applied & readback verified."
                    });
                }
                else
                {
                    resp.FailedCount++;
                }
            }

            if (historyEntries.Count > 0)
            {
                _backup.RecordPerformanceTransactions(historyEntries);
            }

            resp.Success = resp.FailedCount == 0;
            resp.Message = $"Optimized {resp.OptimizedCount}, Already Optimal {resp.AlreadyOptimalCount}, Ineligible {resp.IneligibleCount}, Failed {resp.FailedCount}.";
            return resp;
        }
    }
}
