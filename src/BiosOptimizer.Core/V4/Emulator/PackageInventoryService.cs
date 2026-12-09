#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.Emulator
{
    /// <summary>
    /// Queries live installed Android packages for User 0 across enabled, disabled, system,
    /// and user-installed scopes using ADB.
    /// </summary>
    public sealed class PackageInventoryService
    {
        private readonly IAdbCommandExecutor _adb;
        private readonly PackageClassificationService _classifier;

        public PackageInventoryService(
            IAdbCommandExecutor adb,
            PackageClassificationService classifier)
        {
            _adb = adb;
            _classifier = classifier;
        }

        public async Task<(bool Success, List<EmulatorPackageDto> Packages, string Message)> GetInstalledPackagesAsync(
            string adbPath,
            string deviceSerial,
            IReadOnlyCollection<string>? userProtectedPackages = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(adbPath) || string.IsNullOrWhiteSpace(deviceSerial))
                return (false, new List<EmulatorPackageDto>(), "Missing ADB path or device serial for package retrieval.");

            // Execute sequentially with one `error: closed` reconnect retry so legacy ADB 1.0.36
            // (`HD-Adb.exe`) never drops streams due to concurrent `pm` socket multiplexing.
            async Task<AdbCommandResult> RunWithClosedRetryAsync(string args)
            {
                var res = await _adb.RunAsync(adbPath, args, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                if (!res.Succeeded && IsTransientStreamClosure(res))
                {
                    await TryRecoverTransportAsync(adbPath, deviceSerial, ct).ConfigureAwait(false);
                    res = await _adb.RunAsync(adbPath, args, TimeSpan.FromSeconds(20), ct).ConfigureAwait(false);
                }
                return res;
            }

            var allRes = await RunWithClosedRetryAsync($"-s {deviceSerial} shell pm list packages -u").ConfigureAwait(false);
            if (!allRes.Succeeded)
            {
                string detail = string.IsNullOrWhiteSpace(allRes.CombinedOutput)
                    ? $"ADB exit code {allRes.ExitCode}"
                    : allRes.CombinedOutput;
                return (false, new List<EmulatorPackageDto>(), $"Failed to retrieve installed packages: {detail}");
            }

            var enabledRes = await RunWithClosedRetryAsync($"-s {deviceSerial} shell pm list packages -e").ConfigureAwait(false);
            if (!enabledRes.Succeeded)
            {
                return (false, new List<EmulatorPackageDto>(), $"Failed to retrieve enabled packages: {enabledRes.CombinedOutput}");
            }

            var disabledRes = await RunWithClosedRetryAsync($"-s {deviceSerial} shell pm list packages -d").ConfigureAwait(false);
            if (!disabledRes.Succeeded)
            {
                return (false, new List<EmulatorPackageDto>(), $"Failed to retrieve disabled packages: {disabledRes.CombinedOutput}");
            }

            var systemRes = await RunWithClosedRetryAsync($"-s {deviceSerial} shell pm list packages -s -u").ConfigureAwait(false);
            if (!systemRes.Succeeded)
            {
                return (false, new List<EmulatorPackageDto>(), $"Failed to retrieve system packages: {systemRes.CombinedOutput}");
            }

            var user0Res = await RunWithClosedRetryAsync($"-s {deviceSerial} shell pm list packages --user 0").ConfigureAwait(false);
            if (!user0Res.Succeeded)
            {
                return (false, new List<EmulatorPackageDto>(), $"Failed to retrieve User 0 packages: {user0Res.CombinedOutput}");
            }

            var allSet = ParsePackageLines(allRes.StdOut);
            var enabledSet = ParsePackageLines(enabledRes.StdOut);
            var disabledSet = ParsePackageLines(disabledRes.StdOut);
            var systemSet = ParsePackageLines(systemRes.StdOut);
            var user0Set = ParsePackageLines(user0Res.StdOut);

            var packages = new List<EmulatorPackageDto>(allSet.Count);
            foreach (string pkgId in allSet.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                bool isSys = systemSet.Contains(pkgId);
                bool installedForUser0 = user0Set.Count == 0 || user0Set.Contains(pkgId);
                bool isDisabled = disabledSet.Contains(pkgId);
                bool isEnabled = installedForUser0 && !isDisabled && (enabledSet.Count == 0 || enabledSet.Contains(pkgId));

                string curState = !installedForUser0
                    ? "UNINSTALLED_USER0"
                    : isEnabled ? "ENABLED" : "DISABLED";

                var cls = _classifier.Classify(pkgId, isSys, userProtectedPackages);

                packages.Add(new EmulatorPackageDto
                {
                    PackageId = pkgId,
                    ApplicationName = cls.DisplayName,
                    SafetyTier = cls.Tier,
                    ClassificationReason = cls.Reason,
                    Category = cls.Category,
                    IsEnabled = isEnabled,
                    IsSystemApp = isSys,
                    IsInstalledForUser0 = installedForUser0,
                    OriginalState = curState,
                    CurrentState = curState,
                    RestorationSupported = isSys || !isEnabled,
                    RestorationNote = !installedForUser0
                        ? "Restorable if system APK remains (`cmd package install-existing --user 0`)."
                        : isDisabled ? "Reversible via `pm enable --user 0`." : "Reversible via `pm disable-user --user 0` / `pm enable`.",
                    LastVerifiedUtc = DateTime.UtcNow
                });
            }

            return (true, packages, $"Retrieved {packages.Count} package(s) from '{deviceSerial}'.");
        }

        private static bool IsTransientStreamClosure(AdbCommandResult res)
        {
            string combined = res.CombinedOutput;
            return combined.Contains("closed", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("device offline", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("protocol fault", StringComparison.OrdinalIgnoreCase) ||
                   combined.Contains("not found", StringComparison.OrdinalIgnoreCase);
        }

        private async Task TryRecoverTransportAsync(string adbPath, string deviceSerial, CancellationToken ct)
        {
            try
            {
                if (deviceSerial.Contains(':'))
                {
                    await _adb.RunAsync(adbPath, $"disconnect {deviceSerial}", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    await _adb.RunAsync(adbPath, $"connect {deviceSerial}", TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
                }
                else
                {
                    await _adb.RunAsync(adbPath, $"-s {deviceSerial} reconnect", TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
                }
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
            catch { }
        }

        public async Task<string> InspectSinglePackageAsync(
            string adbPath,
            string deviceSerial,
            string packageId,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(packageId)) return string.Empty;
            var res = await _adb.RunAsync(adbPath, $"-s {deviceSerial} shell dumpsys package {packageId}", TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
            return res.CombinedOutput;
        }

        public static HashSet<string> ParsePackageLines(string stdout)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(stdout)) return set;

            foreach (var raw in stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.StartsWith("package:", StringComparison.OrdinalIgnoreCase))
                {
                    string id = line["package:".Length..].Trim();
                    // Handle format `package:/path/base.apk=com.foo.bar` if -f was present
                    int eq = id.LastIndexOf('=');
                    if (eq > 0 && id.Contains('/')) id = id[(eq + 1)..].Trim();
                    if (!string.IsNullOrWhiteSpace(id)) set.Add(id);
                }
            }
            return set;
        }
    }
}
