#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.V4.Emulator;
using BiosOptimizer.IPC.Contracts;
using Xunit;

namespace BiosOptimizer.Core.Tests.V4
{
    public sealed class EmulatorDebloaterTests : IDisposable
    {
        private readonly string _tempDir;
        private readonly EmulatorBackupService _backup;

        public EmulatorDebloaterTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"eo_emu_tests_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
            _backup = new EmulatorBackupService(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, true);
            }
            catch
            {
                // best effort cleanup
            }
        }

        private sealed class FakePkgState
        {
            public string PackageId { get; init; } = string.Empty;
            public bool IsSystem { get; init; }
            public bool InstalledUser0 { get; set; } = true;
            public bool Enabled { get; set; } = true;
            public string CompilerFilter { get; set; } = "quicken";
            public string InstructionSet { get; set; } = "arm64";
            public string VersionName { get; set; } = "1.108.1";
            public string ApkPath { get; set; } = string.Empty;
            public bool HasArtProfile { get; set; } = true;
        }

        private sealed class FakeAdbExecutor : IAdbCommandExecutor
        {
            public bool DeviceConnected { get; set; } = true;
            public string DeviceState { get; set; } = "device"; // "device", "offline", "unauthorized"
            public string Serial { get; set; } = "127.0.0.1:5555";
            public bool RootForSetprop { get; set; }
            public bool SimulateTimeout { get; set; }
            public int TransientPmClosedRemaining { get; set; }
            public bool SimulatePersistentPmClosed { get; set; }
            public bool RecoverOfflineOnReconnect { get; set; }
            public bool FailApkInstall { get; set; }
            public bool CompileCommandUnavailable { get; set; }
            public bool CompilePermissionDenied { get; set; }
            public bool CompileReturnsFailure { get; set; }
            public CancellationTokenSource? CancelOnCompileCts { get; set; }
            public long FreeDataKb { get; set; } = 4L * 1024L * 1024L; // 4 GB free default
            public string? DisconnectOnCommandContaining { get; set; }
            public List<string> ExtraDeviceLines { get; } = new();

            public Dictionary<string, FakePkgState> Packages { get; } = new(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> Settings { get; } = new(StringComparer.OrdinalIgnoreCase); // "{ns}:{key}" -> val
            public Dictionary<string, string> Props { get; } = new(StringComparer.OrdinalIgnoreCase);
            public List<string> ExecutedCommands { get; } = new();

            public void SeedDefaultGuest()
            {
                AddPkg("android", isSystem: true);
                AddPkg("com.android.systemui", isSystem: true);
                AddPkg("com.android.settings", isSystem: true);
                AddPkg("com.android.vending", isSystem: true);
                AddPkg("com.google.android.gms", isSystem: true);
                AddPkg("com.bluestacks.home", isSystem: true);
                AddPkg("com.bluestacks.BstCommandProcessor", isSystem: true);
                AddPkg("com.uncube.launcher3", isSystem: true);

                // Safe bloatware
                AddPkg("com.bluestacks.gamecenter", isSystem: true);
                AddPkg("com.facebook.system", isSystem: true);
                AddPkg("com.LogiaGroup.LogiaDeck", isSystem: true);
                AddPkg("com.aura.oobe.samsung", isSystem: true);

                // User apps
                AddPkg("com.example.usergame", isSystem: false);
                AddPkg("com.user.important", isSystem: false);

                Props["ro.build.version.release"] = "11";
                Props["ro.product.model"] = "MSI App Player";
                Props["ro.product.manufacturer"] = "MSI";
                Props["ro.hardware.egl"] = "angle";

                Settings["global:animator_duration_scale"] = "1.0";
                Settings["global:window_animation_scale"] = "1.0";
            }

            private void AddPkg(string id, bool isSystem)
            {
                Packages[id] = new FakePkgState { PackageId = id, IsSystem = isSystem, InstalledUser0 = true, Enabled = true };
            }

            public Task<AdbCommandResult> RunAsync(
                string adbExecutablePath,
                string arguments,
                TimeSpan? timeout = null,
                CancellationToken ct = default)
            {
                ExecutedCommands.Add(arguments);

                if (SimulateTimeout)
                {
                    return Task.FromResult(new AdbCommandResult(true, -1, "", "Command timed out.", true, adbExecutablePath, arguments));
                }

                string args = arguments.Trim();
                if (ct.IsCancellationRequested)
                    return Task.FromCanceled<AdbCommandResult>(ct);

                if (!string.IsNullOrEmpty(DisconnectOnCommandContaining) &&
                    args.Contains(DisconnectOnCommandContaining, StringComparison.OrdinalIgnoreCase))
                {
                    DeviceConnected = false;
                    DeviceState = "offline";
                    return Task.FromResult(new AdbCommandResult(true, 1, "", "error: device offline", false, adbExecutablePath, arguments));
                }

                if (args.StartsWith("start-server", StringComparison.OrdinalIgnoreCase) ||
                    args.StartsWith("kill-server", StringComparison.OrdinalIgnoreCase) ||
                    args.StartsWith("disconnect", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new AdbCommandResult(true, 0, "ok", "", false, adbExecutablePath, arguments));
                }

                if (args.StartsWith("connect ", StringComparison.OrdinalIgnoreCase))
                {
                    string targetEp = args["connect ".Length..].Trim();
                    bool epMatches = AdbConnectionManager.EndpointMatchesSerial(Serial, targetEp);
                    if (RecoverOfflineOnReconnect && epMatches)
                    {
                        DeviceConnected = true;
                        DeviceState = "device";
                    }
                    string msg = (DeviceConnected && epMatches) ? $"connected to {Serial}" : $"cannot connect to {targetEp}: connection refused";
                    return Task.FromResult(new AdbCommandResult(true, (DeviceConnected && epMatches) ? 0 : 1, msg, "", false, adbExecutablePath, arguments));
                }

                if (args.StartsWith("devices", StringComparison.OrdinalIgnoreCase))
                {
                    var sb = new StringBuilder();
                    sb.AppendLine("List of devices attached");
                    if (DeviceConnected)
                        sb.AppendLine($"{Serial}\t{DeviceState} product:msi model:MSI_Player device:msi transport_id:1");
                    foreach (var extra in ExtraDeviceLines)
                        sb.AppendLine(extra);
                    return Task.FromResult(new AdbCommandResult(true, 0, sb.ToString(), "", false, adbExecutablePath, arguments));
                }

                // Target shell commands require device connected and "device" state
                if (!DeviceConnected || !string.Equals(DeviceState, "device", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new AdbCommandResult(true, 1, "", $"error: device {DeviceState}", false, adbExecutablePath, arguments));
                }

                // Handle non-shell `adb -s <serial> install ...` and `adb -s <serial> uninstall <pkg>`
                int shellIdx = args.IndexOf(" shell ", StringComparison.OrdinalIgnoreCase);
                if (shellIdx < 0)
                {
                    var tokens = args.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (Array.Exists(tokens, t => t.Equals("install", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (FailApkInstall)
                        {
                            return Task.FromResult(new AdbCommandResult(true, 1, "Failure [INSTALL_FAILED_INVALID_APK]", "", false, adbExecutablePath, arguments));
                        }
                        AddPkg("com.example.installedapk", isSystem: false);
                        return Task.FromResult(new AdbCommandResult(true, 0, "Performing Streamed Install\nSuccess", "", false, adbExecutablePath, arguments));
                    }
                    int uninstIdx = Array.FindIndex(tokens, t => t.Equals("uninstall", StringComparison.OrdinalIgnoreCase));
                    if (uninstIdx >= 0 && uninstIdx + 1 < tokens.Length)
                    {
                        string pkg = tokens[^1].Trim();
                        if (Packages.TryGetValue(pkg, out var st) && st.InstalledUser0)
                        {
                            st.InstalledUser0 = false;
                            st.Enabled = false;
                            return Task.FromResult(new AdbCommandResult(true, 0, "Success", "", false, adbExecutablePath, arguments));
                        }
                        return Task.FromResult(new AdbCommandResult(true, 1, "Failure [DELETE_FAILED_INTERNAL_ERROR]", "", false, adbExecutablePath, arguments));
                    }
                    return Task.FromResult(new AdbCommandResult(true, 0, "ok", "", false, adbExecutablePath, arguments));
                }

                string cmd = args[(shellIdx + 7)..].Trim();

                if (cmd.StartsWith("which su", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new AdbCommandResult(
                        true,
                        RootForSetprop ? 0 : 1,
                        RootForSetprop ? "/system/xbin/su" : "",
                        "",
                        false,
                        adbExecutablePath,
                        arguments));
                }

                if (cmd.StartsWith("su -c id", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new AdbCommandResult(
                        true,
                        RootForSetprop ? 0 : 127,
                        RootForSetprop ? "uid=0(root) gid=0(root)" : "",
                        RootForSetprop ? "" : "/system/bin/sh: su: not found",
                        false,
                        adbExecutablePath,
                        arguments));
                }

                if (cmd.StartsWith("su -c ", StringComparison.OrdinalIgnoreCase))
                {
                    if (!RootForSetprop)
                        return Task.FromResult(new AdbCommandResult(true, 127, "", "su: not found", false, adbExecutablePath, arguments));
                    cmd = cmd["su -c ".Length..].Trim().Trim('"');
                }

                if (cmd.Equals("id", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new AdbCommandResult(
                        true,
                        0,
                        RootForSetprop ? "uid=0(root) gid=0(root)" : "uid=2000(shell) gid=2000(shell)",
                        "",
                        false,
                        adbExecutablePath,
                        arguments));
                }

                if (cmd.Contains("ro.build.type", StringComparison.OrdinalIgnoreCase))
                {
                    string bt = Props.GetValueOrDefault("ro.build.type", "user");
                    string dbg = Props.GetValueOrDefault("ro.debuggable", "0");
                    string sec = Props.GetValueOrDefault("ro.secure", "1");
                    string adbRoot = Props.GetValueOrDefault("service.adb.root", "0");
                    string sdk = Props.GetValueOrDefault("ro.build.version.sdk", "28");
                    string rel = Props.GetValueOrDefault("ro.build.version.release", "9");
                    string mfr = Props.GetValueOrDefault("ro.product.manufacturer", "MSI");
                    string mod = Props.GetValueOrDefault("ro.product.model", "MSI App Player");
                    return Task.FromResult(new AdbCommandResult(
                        true,
                        0,
                        $"{bt} | {dbg} | {sec} | {adbRoot} | {sdk} | {rel} | {mfr} | {mod}",
                        "",
                        false,
                        adbExecutablePath,
                        arguments));
                }

                if (cmd.Contains("sys.boot_completed", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new AdbCommandResult(
                        true,
                        0,
                        $"1 | {Props.GetValueOrDefault("ro.build.version.release", "11")} | {Props.GetValueOrDefault("ro.product.model", "MSI App Player")} | {Props.GetValueOrDefault("ro.product.manufacturer", "MSI")}",
                        "",
                        false,
                        adbExecutablePath,
                        arguments));
                }

                if (cmd.Equals("echo eo_guest_ready", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new AdbCommandResult(true, 0, "eo_guest_ready", "", false, adbExecutablePath, arguments));

                if (cmd.Equals("pm path android", StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(new AdbCommandResult(true, 0, "package:/system/framework/framework-res.apk", "", false, adbExecutablePath, arguments));

                if (cmd.StartsWith("pm path ", StringComparison.OrdinalIgnoreCase))
                {
                    string targetPkg = cmd["pm path ".Length..].Trim();
                    if (Packages.TryGetValue(targetPkg, out var stPath) && stPath.InstalledUser0)
                    {
                        string apk = string.IsNullOrEmpty(stPath.ApkPath) ? $"/data/app/~~abc==/{stPath.PackageId}/base.apk" : stPath.ApkPath;
                        return Task.FromResult(new AdbCommandResult(true, 0, $"package:{apk}", "", false, adbExecutablePath, arguments));
                    }
                    return Task.FromResult(new AdbCommandResult(true, 1, "", $"Package {targetPkg} not found", false, adbExecutablePath, arguments));
                }

                if (cmd.StartsWith("df -k /data", StringComparison.OrdinalIgnoreCase))
                {
                    return Task.FromResult(new AdbCommandResult(
                        true,
                        0,
                        $"Filesystem 1K-blocks Used Available Use% Mounted on\n/dev/block/sda 10485760 2097152 {FreeDataKb} 20% /data",
                        "",
                        false,
                        adbExecutablePath,
                        arguments));
                }

                if (cmd.Contains("ro.build.version.sdk", StringComparison.OrdinalIgnoreCase) && !cmd.Contains("ro.build.type", StringComparison.OrdinalIgnoreCase))
                {
                    string sdk = Props.GetValueOrDefault("ro.build.version.sdk", "30");
                    string rel = Props.GetValueOrDefault("ro.build.version.release", "11");
                    return Task.FromResult(new AdbCommandResult(true, 0, $"{sdk} | {rel}", "", false, adbExecutablePath, arguments));
                }

                if (cmd.StartsWith("pm art dump-profiles ", StringComparison.OrdinalIgnoreCase) ||
                    cmd.StartsWith("cmd package dump-profiles ", StringComparison.OrdinalIgnoreCase))
                {
                    string targetPkg = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries).Last().Trim();
                    if (Packages.TryGetValue(targetPkg, out var profPkg) && profPkg.HasArtProfile)
                    {
                        return Task.FromResult(new AdbCommandResult(true, 0, "Success", "", false, adbExecutablePath, arguments));
                    }
                    return Task.FromResult(new AdbCommandResult(true, 1, "", "No profile available", false, adbExecutablePath, arguments));
                }

                if (cmd.Equals("cmd package", StringComparison.OrdinalIgnoreCase))
                {
                    if (CompileCommandUnavailable)
                        return Task.FromResult(new AdbCommandResult(true, 1, "", "cmd: not found", false, adbExecutablePath, arguments));
                    if (CompilePermissionDenied)
                        return Task.FromResult(new AdbCommandResult(true, 1, "", "SecurityException: Permission denied", false, adbExecutablePath, arguments));
                    return Task.FromResult(new AdbCommandResult(
                        true,
                        0,
                        "Package manager (package) commands:\n  compile [-m MODE] [-r REASON] [-f] [--reset] PACKAGE",
                        "",
                        false,
                        adbExecutablePath,
                        arguments));
                }

                if (cmd.Equals("cmd package compile", StringComparison.OrdinalIgnoreCase))
                {
                    if (CompileCommandUnavailable)
                        return Task.FromResult(new AdbCommandResult(true, 1, "", "Unknown command: compile", false, adbExecutablePath, arguments));
                    if (CompilePermissionDenied)
                        return Task.FromResult(new AdbCommandResult(true, 1, "", "SecurityException: Permission denied", false, adbExecutablePath, arguments));
                    return Task.FromResult(new AdbCommandResult(true, 1, "", "Error: No packages specified", false, adbExecutablePath, arguments));
                }

                if (cmd.StartsWith("cmd package compile", StringComparison.OrdinalIgnoreCase))
                {
                    if (CompileCommandUnavailable)
                        return Task.FromResult(new AdbCommandResult(true, 1, "", "Unknown command: compile", false, adbExecutablePath, arguments));
                    if (CompilePermissionDenied)
                        return Task.FromResult(new AdbCommandResult(true, 1, "", "SecurityException: Permission denied", false, adbExecutablePath, arguments));
                    if (cmd.Contains("--help", StringComparison.OrdinalIgnoreCase))
                        return Task.FromResult(new AdbCommandResult(true, 1, "", "Error: Unknown option: --help", false, adbExecutablePath, arguments));
                    if (CompileReturnsFailure)
                        return Task.FromResult(new AdbCommandResult(true, 1, "Failure", "", false, adbExecutablePath, arguments));

                    var toks = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (CancelOnCompileCts != null &&
                        (Array.Exists(toks, t => t == "speed-profile" || t == "speed" || t == "--reset")))
                    {
                        CancelOnCompileCts.Cancel();
                        return Task.FromCanceled<AdbCommandResult>(CancelOnCompileCts.Token);
                    }
                    string targetPkg = toks[^1].Trim();
                    if (!Packages.TryGetValue(targetPkg, out var cmpPkg) || !cmpPkg.InstalledUser0)
                        return Task.FromResult(new AdbCommandResult(true, 1, $"Failure: package {targetPkg} not found", "", false, adbExecutablePath, arguments));

                    if (Array.Exists(toks, t => string.Equals(t, "--reset", StringComparison.OrdinalIgnoreCase)))
                    {
                        cmpPkg.CompilerFilter = "verify";
                        return Task.FromResult(new AdbCommandResult(true, 0, "Success", "", false, adbExecutablePath, arguments));
                    }

                    int mIdx = Array.FindIndex(toks, t => t == "-m");
                    string reqMode = mIdx >= 0 && mIdx + 1 < toks.Length ? toks[mIdx + 1].Trim() : "speed-profile";
                    if (reqMode == "speed-profile")
                    {
                        cmpPkg.CompilerFilter = cmpPkg.HasArtProfile ? "speed-profile" : "verify";
                        return Task.FromResult(new AdbCommandResult(true, 0, "Success", "", false, adbExecutablePath, arguments));
                    }
                    if (reqMode == "speed")
                    {
                        cmpPkg.CompilerFilter = "speed";
                        return Task.FromResult(new AdbCommandResult(true, 0, "Success", "", false, adbExecutablePath, arguments));
                    }
                    return Task.FromResult(new AdbCommandResult(true, 1, "Failure", "", false, adbExecutablePath, arguments));
                }

                if (cmd.Equals("getprop", StringComparison.OrdinalIgnoreCase))
                {
                    var sbProp = new StringBuilder();
                    foreach (var kv in Props)
                        sbProp.AppendLine($"[{kv.Key}]: [{kv.Value}]");
                    return Task.FromResult(new AdbCommandResult(true, 0, sbProp.ToString(), "", false, adbExecutablePath, arguments));
                }

                if (cmd.StartsWith("getprop ", StringComparison.OrdinalIgnoreCase))
                {
                    string key = cmd["getprop ".Length..].Trim();
                    Props.TryGetValue(key, out string? v);
                    return Task.FromResult(new AdbCommandResult(true, 0, v ?? string.Empty, "", false, adbExecutablePath, arguments));
                }

                if (cmd.StartsWith("settings list ", StringComparison.OrdinalIgnoreCase))
                {
                    string scope = cmd["settings list ".Length..].Trim();
                    string prefix = scope + ":";
                    var sbSet = new StringBuilder();
                    foreach (var kv in Settings.Where(x => x.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                        sbSet.AppendLine($"{kv.Key[prefix.Length..]}={kv.Value}");
                    return Task.FromResult(new AdbCommandResult(true, 0, sbSet.ToString(), "", false, adbExecutablePath, arguments));
                }

                if (cmd.StartsWith("setprop ", StringComparison.OrdinalIgnoreCase))
                {
                    string rest = cmd["setprop ".Length..].Trim();
                    int sp = rest.IndexOf(' ');
                    string key = sp > 0 ? rest[..sp].Trim() : rest;
                    string val = sp > 0 ? rest[(sp + 1)..].Trim().Trim('"', '\'') : string.Empty;

                    if (key.StartsWith("ro.", StringComparison.OrdinalIgnoreCase) || !RootForSetprop)
                    {
                        return Task.FromResult(new AdbCommandResult(true, 1, "", $"Failed to set property '{key}' to '{val}'.", false, adbExecutablePath, arguments));
                    }

                    if (string.IsNullOrEmpty(val))
                        Props.Remove(key);
                    else
                        Props[key] = val;
                    return Task.FromResult(new AdbCommandResult(true, 0, "", "", false, adbExecutablePath, arguments));
                }

                if (cmd.StartsWith("settings get ", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 4)
                    {
                        string k = $"{parts[2]}:{parts[3]}";
                        string outVal = Settings.TryGetValue(k, out var val) ? val : "null";
                        return Task.FromResult(new AdbCommandResult(true, 0, outVal, "", false, adbExecutablePath, arguments));
                    }
                }

                if (cmd.StartsWith("settings put ", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = cmd.Split(' ', 5, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 5)
                    {
                        string k = $"{parts[2]}:{parts[3]}";
                        string val = parts[4].Trim().Trim('"');
                        Settings[k] = val;
                        return Task.FromResult(new AdbCommandResult(true, 0, "", "", false, adbExecutablePath, arguments));
                    }
                }

                if (cmd.StartsWith("settings delete ", StringComparison.OrdinalIgnoreCase))
                {
                    var parts = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 4)
                    {
                        Settings.Remove($"{parts[2]}:{parts[3]}");
                        return Task.FromResult(new AdbCommandResult(true, 0, "Deleted 1 rows", "", false, adbExecutablePath, arguments));
                    }
                }

                if (cmd.StartsWith("pm list packages", StringComparison.OrdinalIgnoreCase))
                {
                    if (SimulatePersistentPmClosed)
                    {
                        return Task.FromResult(new AdbCommandResult(true, 1, "", "error: closed", false, adbExecutablePath, arguments));
                    }
                    if (TransientPmClosedRemaining > 0)
                    {
                        TransientPmClosedRemaining--;
                        return Task.FromResult(new AdbCommandResult(true, 1, "", "error: closed", false, adbExecutablePath, arguments));
                    }
                    var parts = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    string? filter = parts.Length > 3 && !parts[^1].StartsWith('-') && parts[^1] != "0" ? parts[^1] : null;
                    bool includeUninstalled = parts.Contains("-u");
                    bool onlyEnabled = parts.Contains("-e");
                    bool onlyDisabled = parts.Contains("-d");
                    bool onlySystem = parts.Contains("-s");
                    bool user0 = parts.Contains("--user") && parts.Contains("0");

                    var lines = Packages.Values
                        .Where(p => filter == null || p.PackageId.Contains(filter, StringComparison.OrdinalIgnoreCase))
                        .Where(p => includeUninstalled || p.InstalledUser0)
                        .Where(p => !onlyEnabled || (p.InstalledUser0 && p.Enabled))
                        .Where(p => !onlyDisabled || (p.InstalledUser0 && !p.Enabled))
                        .Where(p => !onlySystem || p.IsSystem)
                        .Where(p => !user0 || p.InstalledUser0)
                        .Select(p => $"package:{p.PackageId}");

                    return Task.FromResult(new AdbCommandResult(true, 0, string.Join('\n', lines), "", false, adbExecutablePath, arguments));
                }

                if (cmd.StartsWith("pm disable-user --user 0 ", StringComparison.OrdinalIgnoreCase))
                {
                    string pkg = cmd["pm disable-user --user 0 ".Length..].Trim();
                    if (Packages.TryGetValue(pkg, out var st) && st.InstalledUser0)
                    {
                        st.Enabled = false;
                        return Task.FromResult(new AdbCommandResult(true, 0, $"Package {pkg} new state: disabled-user", "", false, adbExecutablePath, arguments));
                    }
                    return Task.FromResult(new AdbCommandResult(true, 1, "", $"Unknown package {pkg}", false, adbExecutablePath, arguments));
                }

                if (cmd.StartsWith("pm enable --user 0 ", StringComparison.OrdinalIgnoreCase))
                {
                    string pkg = cmd["pm enable --user 0 ".Length..].Trim();
                    if (Packages.TryGetValue(pkg, out var st) && st.InstalledUser0)
                    {
                        st.Enabled = true;
                        return Task.FromResult(new AdbCommandResult(true, 0, $"Package {pkg} new state: enabled", "", false, adbExecutablePath, arguments));
                    }
                    return Task.FromResult(new AdbCommandResult(true, 1, "", $"Unknown package {pkg}", false, adbExecutablePath, arguments));
                }

                if (cmd.StartsWith("pm uninstall --user 0 ", StringComparison.OrdinalIgnoreCase))
                {
                    string pkg = cmd["pm uninstall --user 0 ".Length..].Trim();
                    if (Packages.TryGetValue(pkg, out var st) && st.InstalledUser0)
                    {
                        st.InstalledUser0 = false;
                        st.Enabled = false;
                        return Task.FromResult(new AdbCommandResult(true, 0, "Success", "", false, adbExecutablePath, arguments));
                    }
                    return Task.FromResult(new AdbCommandResult(true, 1, "Failure [NOT_INSTALLED_FOR_USER]", "", false, adbExecutablePath, arguments));
                }

                if (cmd.StartsWith("dumpsys package ", StringComparison.OrdinalIgnoreCase))
                {
                    string pkg = cmd["dumpsys package ".Length..].Trim();
                    if (Packages.TryGetValue(pkg, out var st))
                    {
                        string apkDir = $"/data/app/~~abc==/{st.PackageId}";
                        string dumpText =
                            $"Package [{st.PackageId}] (system={st.IsSystem}, enabled={st.Enabled}, user0={st.InstalledUser0})\n" +
                            $"  versionCode=2019118000 minSdk=21 targetSdk=33\n" +
                            $"  versionName={st.VersionName}\n" +
                            $"  codePath={apkDir}\n" +
                            $"Dexopt state:\n" +
                            $"  [{st.PackageId}]\n" +
                            $"    path: {apkDir}/base.apk\n" +
                            $"      {st.InstructionSet}: [status={st.CompilerFilter}] [reason=cmdline]\n";
                        return Task.FromResult(new AdbCommandResult(
                            true,
                            0,
                            dumpText,
                            "",
                            false,
                            adbExecutablePath,
                            arguments));
                    }
                    return Task.FromResult(new AdbCommandResult(true, 0, $"Unable to find package: {pkg}", "", false, adbExecutablePath, arguments));
                }

                return Task.FromResult(new AdbCommandResult(true, 0, "ok", "", false, adbExecutablePath, arguments));
            }
        }

        private List<EmulatorInstanceDto> FakeInstances() => new()
        {
            new EmulatorInstanceDto
            {
                EmulatorKind = "MSIAppPlayer5",
                InstanceId = "msi-pie64",
                DisplayName = "MSI App Player 5",
                InstallDir = _tempDir,
                UserDataDir = _tempDir,
                AdbExecutablePath = Path.Combine(_tempDir, "HD-Adb.exe"),
                AdbEndpoint = "127.0.0.1:5555",
                AdbEnabledInConfig = true,
                IsRunning = true,
                ProcessId = 4242,
                StatusMessage = "Running"
            }
        };

        [Fact]
        public void PerformanceCatalog_HasExact83UniqueTweaks()
        {
            var all = EmulatorPerformanceCatalog.All;
            Assert.Equal(83, all.Count);
            Assert.Equal(83, all.Select(x => x.TweakId).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Contains(all, x => x.Mechanism == EmulatorTweakMechanism.ReadOnlyProperty);
            Assert.Contains(all, x => x.Mechanism == EmulatorTweakMechanism.AndroidSettingsGlobal);
        }

        [Fact]
        public void PackageClassifier_ProtectsCoreAndroid_PlayStore_Launcher_AndUserProtected()
        {
            var c = new PackageClassificationService();
            var userProtected = new[] { "com.bluestacks.gamecenter" };

            Assert.Equal(EmulatorSafetyTier.Protected, c.Classify("android", true).Tier);
            Assert.Equal(EmulatorSafetyTier.Protected, c.Classify("com.android.vending", true).Tier);
            Assert.Equal(EmulatorSafetyTier.Protected, c.Classify("com.bluestacks.home", true).Tier);
            Assert.Equal(EmulatorSafetyTier.Protected, c.Classify("com.bluestacks.gamecenter", true, userProtected).Tier);
            Assert.Equal(EmulatorSafetyTier.SafeToDisable, c.Classify("com.bluestacks.gamecenter", true).Tier);
            Assert.Equal(EmulatorSafetyTier.SafeToDisable, c.Classify("com.facebook.system", true).Tier);
        }

        [Fact]
        public async Task ConnectAndScan_PopulatesAll5ReadinessFlags_AndEnumeratesPackages()
        {
            var fake = new FakeAdbExecutor();
            fake.SeedDefaultGuest();
            var svc = new EmulatorDebloaterService(fake, _backup, FakeInstances);

            var scan = await svc.ConnectAndScanAsync("msi-pie64");

            Assert.True(scan.EmulatorInstalled);
            Assert.True(scan.EmulatorRunning);
            Assert.True(scan.AdbServerRunning);
            Assert.True(scan.DeviceConnected);
            Assert.True(scan.AndroidGuestReady);
            Assert.Equal(fake.Packages.Count, scan.TotalCount);
            Assert.Equal(2, scan.UserInstalledCount);
            Assert.True(scan.SafeToDisableCount >= 3);
            Assert.True(scan.ProtectedCount >= 6);
        }

        [Fact]
        public async Task OfflineOrDisconnectedDevice_AbortsDebloatUninstallAndPerfSafely()
        {
            var fake = new FakeAdbExecutor { DeviceConnected = false };
            fake.SeedDefaultGuest();
            var svc = new EmulatorDebloaterService(fake, _backup, FakeInstances);
            var perfSvc = new EmulatorPerformanceService(fake, _backup, FakeInstances);

            var scan = await svc.ConnectAndScanAsync("msi-pie64");
            Assert.True(scan.EmulatorInstalled);
            Assert.False(scan.DeviceConnected);
            Assert.False(scan.AndroidGuestReady);

            var debloat = await svc.ExecuteSafeDebloatAsync("msi-pie64", "127.0.0.1:5555");
            Assert.True(debloat.AbortedDueToSafety);

            var uninstall = await svc.ExecuteAdvancedUninstallAsync(new EmulatorOperationRequest
            {
                InstanceId = "msi-pie64",
                PackageIds = new List<string> { "com.example.usergame" },
                Confirmed = true
            });
            Assert.True(uninstall.AbortedDueToSafety);

            var perf = await perfSvc.ApplyTweaksAsync(new EmulatorPerformanceApplyRequest { InstanceId = "msi-pie64" });
            Assert.True(perf.AbortedDueToSafety);
        }

        [Fact]
        public async Task SafeBulkDisable_OnlyDisablesSafeBloat_RespectsUserProtected_AndReadsBack()
        {
            var fake = new FakeAdbExecutor();
            fake.SeedDefaultGuest();
            var svc = new EmulatorDebloaterService(fake, _backup, FakeInstances);

            // Protect one bloatware item explicitly by user choice
            var res = await svc.ExecuteSafeDebloatAsync(
                "msi-pie64",
                "127.0.0.1:5555",
                userProtectedPackages: new[] { "com.LogiaGroup.LogiaDeck" });

            Assert.True(res.Success);
            Assert.True(res.SucceededCount >= 3);
            Assert.False(fake.Packages["com.bluestacks.gamecenter"].Enabled);
            Assert.False(fake.Packages["com.facebook.system"].Enabled);
            Assert.True(fake.Packages["com.LogiaGroup.LogiaDeck"].Enabled);
            Assert.True(fake.Packages["com.android.vending"].Enabled);
            Assert.True(fake.Packages["com.bluestacks.home"].Enabled);
            Assert.True(fake.Packages["com.example.usergame"].Enabled);
        }

        [Fact]
        public async Task BulkUninstall_ReadsBackRemoval_ProtectsCoreApps_AndBuildsBackupExportAndRecoveryGuide()
        {
            var fake = new FakeAdbExecutor();
            fake.SeedDefaultGuest();
            var svc = new EmulatorDebloaterService(fake, _backup, FakeInstances);

            var res = await svc.ExecuteAdvancedUninstallAsync(new EmulatorOperationRequest
            {
                InstanceId = "msi-pie64",
                ExpectedDeviceSerial = "127.0.0.1:5555",
                PackageIds = new List<string> { "com.example.usergame", "com.android.vending", "com.user.important" },
                UserProtectedPackages = new List<string> { "com.user.important" },
                Operation = EmulatorPackageOperation.UninstallUser0,
                Confirmed = true
            });

            Assert.False(fake.Packages["com.example.usergame"].InstalledUser0);
            Assert.True(fake.Packages["com.android.vending"].InstalledUser0);
            Assert.True(fake.Packages["com.user.important"].InstalledUser0);
            Assert.Equal(1, res.SucceededCount);
            Assert.Equal(2, res.RejectedProtectedCount);
            Assert.Contains("com.example.usergame", res.BackupExportJson);
            Assert.Contains("Recovery Guide", res.RecoveryGuideText, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task RestoreDisabledPackages_ReEnablesAndVerifiesViaReadback()
        {
            var fake = new FakeAdbExecutor();
            fake.SeedDefaultGuest();
            var svc = new EmulatorDebloaterService(fake, _backup, FakeInstances);

            var disableRes = await svc.ExecuteSafeDebloatAsync("msi-pie64", "127.0.0.1:5555");
            Assert.True(disableRes.SucceededCount > 0);
            Assert.False(fake.Packages["com.bluestacks.gamecenter"].Enabled);

            var restoreRes = await svc.RestoreAsync(new EmulatorRestoreRequest
            {
                InstanceId = "msi-pie64",
                RestoreAllSupported = true
            });

            Assert.True(restoreRes.Success);
            Assert.True(restoreRes.SucceededCount >= 3);
            Assert.True(fake.Packages["com.bluestacks.gamecenter"].Enabled);
        }

        [Fact]
        public async Task InspectPackage_ReturnsDumpsysOutput_AndRejectsInvalidInput()
        {
            var fake = new FakeAdbExecutor();
            fake.SeedDefaultGuest();
            var svc = new EmulatorDebloaterService(fake, _backup, FakeInstances);

            var invalid = await svc.InspectPackageAsync(new EmulatorPackageInspectRequest
            {
                InstanceId = "msi-pie64",
                PackageId = "com.bad;rm -rf"
            });
            Assert.False(invalid.Success);

            var ok = await svc.InspectPackageAsync(new EmulatorPackageInspectRequest
            {
                InstanceId = "msi-pie64",
                PackageId = "com.example.usergame"
            });
            Assert.True(ok.Success);
            Assert.Contains("com.example.usergame", ok.DumpsysOutput);
        }

        [Fact]
        public async Task AdbEndpointValidation_And_CommandTimeout_HandleErrorsCleanly()
        {
            Assert.True(EmulatorDiscoveryService.IsValidEndpoint("127.0.0.1:5555"));
            Assert.True(EmulatorDiscoveryService.IsValidEndpoint("emulator-5554"));
            Assert.False(EmulatorDiscoveryService.IsValidEndpoint("127.0.0.1;whoami"));
            Assert.False(EmulatorDiscoveryService.IsValidEndpoint("127.0.0.1:99999"));

            var fake = new FakeAdbExecutor { SimulateTimeout = true };
            var svc = new EmulatorDebloaterService(fake, _backup, FakeInstances);
            var res = await svc.ConnectCustomAndScanAsync(new EmulatorConnectRequest { AdbEndpoint = "127.0.0.1:5555" });
            Assert.False(res.AndroidGuestReady);
        }

        [Fact]
        public async Task ConnectCustomAndScanAsync_WithoutManualEndpoint_UsesAutomaticDiscovery()
        {
            var fake = new FakeAdbExecutor { SimulateTimeout = false };
            var svc = new EmulatorDebloaterService(fake, _backup, FakeInstances);
            var res = await svc.ConnectCustomAndScanAsync(new EmulatorConnectRequest());
            Assert.True(res.Success);
            Assert.True(res.DeviceConnected);
            Assert.NotNull(res.ActiveInstance);
        }

        [Fact]
        public async Task PerformanceEngine_Applies83Tweaks_NeverFalselyModifiesReadOnly_AndVerifiesWritable()
        {
            var fake = new FakeAdbExecutor { RootForSetprop = false };
            fake.SeedDefaultGuest();
            var perfSvc = new EmulatorPerformanceService(fake, _backup, FakeInstances);

            var inspect = await perfSvc.InspectAllAsync("msi-pie64", "127.0.0.1:5555");
            Assert.Equal(83, inspect.TotalCount);
            Assert.True(inspect.UnsupportedCount > 0); // ro.* + setprop unsupported without root

            var apply = await perfSvc.ApplyTweaksAsync(new EmulatorPerformanceApplyRequest
            {
                InstanceId = "msi-pie64",
                ExpectedDeviceSerial = "127.0.0.1:5555",
                OnlyCompatible = true
            });

            Assert.True(apply.SucceededCount > 0);
            Assert.True(apply.VerifiedCount == apply.SucceededCount);
            Assert.True(apply.UnsupportedCount > 0);
            Assert.Equal(0, apply.FailedCount);
            Assert.All(
                apply.Results.Where(r => r.Mechanism == EmulatorTweakMechanism.ReadOnlyProperty),
                r =>
                {
                    Assert.True(r.Unsupported);
                    Assert.False(r.Succeeded);
                });

            // Re-run: previously applied settings are now detected as AlreadyOptimal
            var secondApply = await perfSvc.ApplyTweaksAsync(new EmulatorPerformanceApplyRequest
            {
                InstanceId = "msi-pie64",
                ExpectedDeviceSerial = "127.0.0.1:5555",
                OnlyCompatible = true
            });
            Assert.True(secondApply.AlreadyOptimalCount > 0);
        }

        [Fact]
        public async Task PerformanceRollback_RestoresPreviousValue_AndDeletesPreviouslyUnsetSettings()
        {
            var fake = new FakeAdbExecutor { RootForSetprop = false };
            fake.SeedDefaultGuest();

            var animWin = EmulatorPerformanceCatalog.All.First(t => t.Key == "window_animation_scale");
            var animTrans = EmulatorPerformanceCatalog.All.First(t => t.Key == "transition_animation_scale");
            string winKey = $"{animWin.Namespace}:{animWin.Key}";
            string transKey = $"{animTrans.Namespace}:{animTrans.Key}";

            // Give animWin a previous value "1.0"; ensure animTrans is unset
            fake.Settings[winKey] = "1.0";
            fake.Settings.Remove(transKey);

            var perfSvc = new EmulatorPerformanceService(fake, _backup, FakeInstances);

            var apply = await perfSvc.ApplyTweaksAsync(new EmulatorPerformanceApplyRequest
            {
                InstanceId = "msi-pie64",
                ExpectedDeviceSerial = "127.0.0.1:5555",
                TweakIds = new List<string> { animWin.TweakId, animTrans.TweakId }
            });
            Assert.Equal(2, apply.VerifiedCount);
            Assert.Equal(animWin.RecommendedValue, fake.Settings[winKey]);
            Assert.Equal(animTrans.RecommendedValue, fake.Settings[transKey]);

            var rb = await perfSvc.RollbackAsync(new EmulatorPerformanceRollbackRequest
            {
                InstanceId = "msi-pie64",
                ExpectedDeviceSerial = "127.0.0.1:5555",
                BatchId = apply.BatchId
            });

            Assert.True(rb.Success);
            Assert.Equal(2, rb.SucceededCount);
            Assert.Equal("1.0", fake.Settings[winKey]);
            Assert.False(fake.Settings.ContainsKey(transKey));
        }

        [Fact]
        public async Task RealHost_MsiAppPlayer5_Discovery_And_LiveAdbStatus_MatchesActualWindowsHost()
        {
            // Real filesystem & process inspection + real HD-Adb.exe invocation (non-destructive)
            var svc = new EmulatorDebloaterService(new AdbCommandExecutor(), _backup);
            var detect = await svc.DetectEmulatorsAsync();

            bool msiDirExists = Directory.Exists(@"C:\Program Files\BlueStacks_msi5") &&
                                Directory.Exists(@"C:\ProgramData\BlueStacks_msi5");

            if (msiDirExists)
            {
                Assert.True(detect.EmulatorInstalled);
                Assert.Contains(detect.DetectedEmulators, e => e.EmulatorKind.Contains("MSI", StringComparison.OrdinalIgnoreCase));
                Assert.True(File.Exists(detect.AdbResolvedPath));

                var devices = await svc.ListConnectedDevicesAsync();
                // Must NEVER report AndroidGuestReady unless an actual online device responded in `adb devices -l`
                bool anyOnline = devices.Devices.Any(d => d.IsOnline);
                if (!anyOnline)
                {
                    Assert.False(detect.DeviceConnected);
                    Assert.False(detect.AndroidGuestReady);
                }
            }
            else
            {
                // If not installed in another environment, discovery should still succeed cleanly without crashing
                Assert.True(detect.Success);
            }
        }

        [Fact]
        public void ParseBlueStacksConf_SupportsEnableAdbAccess_AndStatusAdbPort()
        {
            const string confEnabled = """
                bst.enable_adb_access="1"
                bst.instance.Pie64.display_name="MSI App Player"
                bst.instance.Pie64.adb_port="5555"
                bst.instance.Pie64.status.adb_port="5565"
                """;
            var enabled = EmulatorDiscoveryService.ParseBlueStacksConf(confEnabled, "MSI App Player 5", "C:\\inst", "C:\\data", "adb.exe");
            var inst = Assert.Single(enabled);
            Assert.True(inst.AdbEnabledInConfig);
            Assert.Equal("127.0.0.1:5565", inst.AdbEndpoint);

            const string confDisabled = """
                bst.enable_adb_access="0"
                bst.instance.Pie64.adb_port="5555"
                """;
            var disabled = EmulatorDiscoveryService.ParseBlueStacksConf(confDisabled, "MSI App Player 5", "C:\\inst", "C:\\data", "adb.exe");
            Assert.False(Assert.Single(disabled).AdbEnabledInConfig);
        }

        [Fact]
        public void PackageClassifier_IncludesExpandedReferenceBloat_AndProtectsCoreServices()
        {
            var c = new PackageClassificationService();

            // Newly mapped safe bloat from reference catalog + MSI bluestacks.conf ads package
            Assert.Equal(EmulatorSafetyTier.SafeToDisable, c.Classify("gg.now.accounts", true).Tier);
            Assert.Equal(EmulatorSafetyTier.SafeToDisable, c.Classify("gg.now.billing.interceptor", true).Tier);
            Assert.Equal(EmulatorSafetyTier.SafeToDisable, c.Classify("gg.now.billing.service", true).Tier);
            Assert.Equal(EmulatorSafetyTier.SafeToDisable, c.Classify("com.uncube.gamevantage", true).Tier);
            Assert.Equal(EmulatorSafetyTier.SafeToDisable, c.Classify("com.android.traceur", true).Tier);
            Assert.Equal(EmulatorSafetyTier.SafeToDisable, c.Classify("com.android.cts.ctsshim", true).Tier);
            Assert.Equal(EmulatorSafetyTier.SafeToDisable, c.Classify("com.android.internal.display.cutout.emulation.corner", true).Tier);
            Assert.Equal(EmulatorSafetyTier.SafeToDisable, c.Classify("com.google.android.partnersetup", true).Tier);
            Assert.Equal(EmulatorSafetyTier.SafeToDisable, c.Classify("com.google.android.syncadapters.calendar", true).Tier);

            // Startup/Play Store/Extension protections remain strictly Protected
            Assert.Equal(EmulatorSafetyTier.Protected, c.Classify("com.android.vending", true).Tier);
            Assert.Equal(EmulatorSafetyTier.Protected, c.Classify("com.bluestacks.home", true).Tier);
            Assert.Equal(EmulatorSafetyTier.Protected, c.Classify("android.ext.services", true).Tier);

            // Documented ReviewRequired optional packages
            Assert.Equal(EmulatorSafetyTier.ReviewRequired, c.Classify("com.google.android.play.games", true).Tier);
            Assert.Equal(EmulatorSafetyTier.ReviewRequired, c.Classify("com.android.vpndialogs", true).Tier);
        }

        [Fact]
        public async Task PerformanceEngine_NonRoot_VerifiesFloatEquivalence_AndSkipsDeniedPropsAsUnsupported()
        {
            var fake = new FakeAdbExecutor { RootForSetprop = false };
            fake.SeedDefaultGuest();
            fake.Settings["global:window_animation_scale"] = "0.0";

            var perfSvc = new EmulatorPerformanceService(fake, _backup, FakeInstances);
            var scan = await perfSvc.InspectAllAsync("msi-pie64", "127.0.0.1:5555");
            var animWin = scan.Tweaks.First(t => t.Key == "window_animation_scale");
            Assert.Equal(EmulatorTweakStatus.AlreadyOptimal, animWin.Status);
            Assert.Equal("ALREADY_OPTIMAL", animWin.ClassificationLabel);

            var sysProp = scan.Tweaks.First(t => t.Key == "windowsmgr.max_events_per_sec");
            Assert.Equal(EmulatorTweakStatus.RequiresPermission, sysProp.Status);
            Assert.Equal("REQUIRES_PERMISSION", sysProp.ClassificationLabel);

            var roProp = scan.Tweaks.First(t => t.Key == "ro.max.fling_velocity");
            Assert.Equal(EmulatorTweakStatus.Unsupported, roProp.Status);
            Assert.Equal("UNSUPPORTED", roProp.ClassificationLabel);

            var apply = await perfSvc.ApplyTweaksAsync(new EmulatorPerformanceApplyRequest
            {
                InstanceId = "msi-pie64",
                ExpectedDeviceSerial = "127.0.0.1:5555",
                TweakIds = new List<string> { "tweak_01_window_animation_scale", "tweak_04_windowsmgr.max_events_per_sec", "tweak_05_ro.max.fling_velocity" }
            });

            Assert.Equal(1, apply.AlreadyOptimalCount);
            Assert.Equal(1, apply.RequiresPermissionCount);
            Assert.Equal(1, apply.UnsupportedCount);
            Assert.Equal(0, apply.FailedCount);
        }

        [Fact]
        public async Task PackageInventory_TransientErrorClosed_RecoversViaSingleRetry_WithoutFakingState()
        {
            var fake = new FakeAdbExecutor { TransientPmClosedRemaining = 1 };
            fake.SeedDefaultGuest();
            var svc = new EmulatorDebloaterService(fake, _backup, FakeInstances);

            var scan = await svc.ConnectAndScanAsync("msi-pie64");

            Assert.True(scan.AndroidGuestReady);
            Assert.True(scan.DeviceConnected);
            Assert.True(scan.TotalCount > 0);
            Assert.NotEmpty(scan.Packages);
            Assert.Contains(fake.ExecutedCommands, c => c.Contains("reconnect", StringComparison.OrdinalIgnoreCase) || c.StartsWith("connect ", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task PackageInventory_PersistentErrorClosed_ReportsGuestNotReady_AndDoesNotFakeCounts()
        {
            var fake = new FakeAdbExecutor { SimulatePersistentPmClosed = true };
            fake.SeedDefaultGuest();
            var svc = new EmulatorDebloaterService(fake, _backup, FakeInstances);

            var scan = await svc.ConnectAndScanAsync("msi-pie64");

            Assert.False(scan.AndroidGuestReady);
            Assert.Equal(EmulatorConnectionState.AdbConnectedGuestInventoryUnavailable, scan.ConnectionState);
            Assert.Equal(0, scan.TotalCount);
            Assert.Empty(scan.Packages);
            Assert.NotNull(scan.ActiveInstance);
            Assert.False(scan.ActiveInstance!.IdentityVerified);
            Assert.Contains("closed", scan.ConnectionMessage, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task BulkUninstall_WhenPackageIdsEmpty_OnlyRemovesSafeBloatware_PreservesUserApps()
        {
            var fake = new FakeAdbExecutor();
            fake.SeedDefaultGuest();
            var svc = new EmulatorDebloaterService(fake, _backup, FakeInstances);

            var res = await svc.ExecuteAdvancedUninstallAsync(new EmulatorOperationRequest
            {
                InstanceId = "msi-pie64",
                ExpectedDeviceSerial = "127.0.0.1:5555",
                PackageIds = new List<string>(),
                Confirmed = true
            });

            Assert.True(res.Success);
            Assert.False(res.AbortedDueToSafety);
            // Safe bloatware removed for user 0
            Assert.False(fake.Packages["com.bluestacks.gamecenter"].InstalledUser0);
            Assert.False(fake.Packages["com.facebook.system"].InstalledUser0);
            // User-installed apps and Protected core components strictly preserved
            Assert.True(fake.Packages["com.example.usergame"].InstalledUser0);
            Assert.True(fake.Packages["com.user.important"].InstalledUser0);
            Assert.True(fake.Packages["com.android.vending"].InstalledUser0);
            Assert.True(fake.Packages["com.bluestacks.home"].InstalledUser0);
            Assert.True(fake.Packages["android"].InstalledUser0);
        }

        [Fact]
        public async Task ConfigExportService_ExportsStructuredZip_WithManifestAndRedactedSecrets_WithoutModifyingSource()
        {
            string dataDir = Path.Combine(_tempDir, "BlueStacks_msi5");
            string pieDir = Path.Combine(dataDir, "Engine", "Pie64");
            string mgrDir = Path.Combine(dataDir, "Engine", "Manager");
            Directory.CreateDirectory(pieDir);
            Directory.CreateDirectory(mgrDir);

            string confPath = Path.Combine(dataDir, "bluestacks.conf");
            string confContent = """
                bst.enable_adb_access="1"
                bst.bluestacks_account_id="acct-secret-9988"
                bst.auth_token="tok_live_123456"
                bst.instance.Pie64.adb_port="5555"
                """;
            await File.WriteAllTextAsync(confPath, confContent);
            await File.WriteAllTextAsync(Path.Combine(mgrDir, "BstkGlobal.xml"), "<VirtualBox><Global token=\"abc123\"/></VirtualBox>");
            await File.WriteAllTextAsync(Path.Combine(pieDir, "Pie64.bstk"), "<Machine name=\"Pie64\" password=\"hunter2\"/>");
            await File.WriteAllTextAsync(Path.Combine(dataDir, "Engine", "Oem.cfg"), "feature=enabled\napi_key=super_secret_key");

            string beforeRaw = await File.ReadAllTextAsync(confPath);

            var target = new EmulatorInstanceDto
            {
                EmulatorKind = "MSIAppPlayer5",
                InstanceId = "msi-pie64",
                DisplayName = "MSI App Player 5",
                InstallDir = _tempDir,
                UserDataDir = dataDir
            };

            string zipPath = Path.Combine(_tempDir, "ERROR_OPTIMIZER_Emulator_Config_test.zip");
            var exporter = new EmulatorConfigExportService();
            var res = await exporter.ExportConfigAsync(target, zipPath);

            Assert.True(res.Success);
            Assert.True(res.IsCompleteBackup);
            Assert.Equal(4, res.ExportedFilesCount);
            Assert.Equal(0, res.SkippedFilesCount);
            Assert.True(res.RedactedSecretsCount >= 2);
            Assert.True(File.Exists(zipPath));

            // Source file untouched
            Assert.Equal(beforeRaw, await File.ReadAllTextAsync(confPath));

            using var archive = ZipFile.OpenRead(zipPath);
            var manifestEntry = archive.GetEntry("manifest.json");
            Assert.NotNull(manifestEntry);

            var confEntry = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("bluestacks.conf", StringComparison.OrdinalIgnoreCase));
            Assert.NotNull(confEntry);
            using var reader = new StreamReader(confEntry!.Open());
            string exportedConf = await reader.ReadToEndAsync();
            Assert.DoesNotContain("acct-secret-9988", exportedConf);
            Assert.DoesNotContain("tok_live_123456", exportedConf);
            Assert.Contains("[REDACTED]", exportedConf);
            Assert.Contains("bst.enable_adb_access=\"1\"", exportedConf);

            // Verify locked file causes partial backup status instead of silent claim
            string lockedZip = Path.Combine(_tempDir, "ERROR_OPTIMIZER_Emulator_Config_locked.zip");
            using (var lockStream = new FileStream(Path.Combine(dataDir, "Engine", "Oem.cfg"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var partial = await exporter.ExportConfigAsync(target, lockedZip);
                Assert.True(partial.Success);
                Assert.False(partial.IsCompleteBackup);
                Assert.Equal(3, partial.ExportedFilesCount);
                Assert.Equal(1, partial.SkippedFilesCount);
                Assert.Single(partial.SkippedFiles);
            }
        }

        [Fact]
        public async Task Android9_Strict10StateEligibility_DistinguishesRootVersionMissingDeviceAndAppliesOnlyEligible()
        {
            var fake = new FakeAdbExecutor { RootForSetprop = false };
            fake.SeedDefaultGuest();
            fake.Props["ro.build.version.release"] = "9";
            fake.Props["ro.build.version.sdk"] = "28";
            fake.Props["ro.build.type"] = "user";
            fake.Props["ro.debuggable"] = "0";
            fake.Props["ro.product.manufacturer"] = "MSI";
            fake.Settings["global:window_animation_scale"] = "0"; // already optimal
            fake.Settings["global:animator_duration_scale"] = "1.0"; // eligible
            fake.Settings.Remove("global:transition_animation_scale"); // eligible standard AOSP key (unset)

            var perfSvc = new EmulatorPerformanceService(fake, _backup, FakeInstances);
            var scan = await perfSvc.InspectAllAsync("msi-pie64", "127.0.0.1:5555");

            Assert.True(scan.Success);
            Assert.True(scan.GuestCapability.Probed);
            Assert.False(scan.GuestCapability.RootAvailable);
            Assert.Equal("Root Unavailable", scan.GuestCapability.RootStatusLabel);
            Assert.Equal(28, scan.GuestCapability.AndroidSdkLevel);
            Assert.Equal(83, scan.TotalCount);

            // Exact eligibility categories on Android 9 non-root guest
            Assert.Equal(EmulatorEligibilityCategory.ALREADY_OPTIMAL,
                scan.Tweaks.First(t => t.Key == "window_animation_scale").EligibilityCategory);
            Assert.Equal(EmulatorEligibilityCategory.ELIGIBLE,
                scan.Tweaks.First(t => t.Key == "animator_duration_scale").EligibilityCategory);
            Assert.Equal(EmulatorEligibilityCategory.ELIGIBLE,
                scan.Tweaks.First(t => t.Key == "transition_animation_scale").EligibilityCategory);
            Assert.Equal(EmulatorEligibilityCategory.INELIGIBLE_ROOT_REQUIRED,
                scan.Tweaks.First(t => t.Key == "debug.sf.hw").EligibilityCategory);
            Assert.Equal(EmulatorEligibilityCategory.INELIGIBLE_DEVICE_UNSUPPORTED,
                scan.Tweaks.First(t => t.Key == "ro.max.fling_velocity").EligibilityCategory);
            Assert.Equal(EmulatorEligibilityCategory.INELIGIBLE_UNSUPPORTED_ANDROID_VERSION,
                scan.Tweaks.First(t => t.Key == "game_mode_enabled").EligibilityCategory);
            Assert.Equal(EmulatorEligibilityCategory.INELIGIBLE_UNSUPPORTED_ANDROID_VERSION,
                scan.Tweaks.First(t => t.Key == "peak_refresh_rate").EligibilityCategory);
            Assert.Equal(EmulatorEligibilityCategory.INELIGIBLE_SETTING_MISSING,
                scan.Tweaks.First(t => t.Key == "gamemode_fps").EligibilityCategory);

            // Execute all -> applies ONLY the 2 eligible animation tweaks, skips all ineligible cleanly
            var apply = await perfSvc.ApplyTweaksAsync(new EmulatorPerformanceApplyRequest
            {
                InstanceId = "msi-pie64",
                ExpectedDeviceSerial = "127.0.0.1:5555",
                OnlyCompatible = true
            });

            Assert.Equal(2, apply.OptimizedCount);
            Assert.Equal(1, apply.AlreadyOptimalCount);
            Assert.Equal(80, apply.IneligibleCount);
            Assert.Equal(0, apply.FailedCount);
            Assert.Equal(0, apply.RemainingCount);

            var animRes = apply.Results.First(r => r.Key == "animator_duration_scale");
            Assert.Equal(EmulatorEligibilityCategory.OPTIMIZED, animRes.EligibilityCategory);
            Assert.Equal("1.0", animRes.BeforeState);
            Assert.Equal("0", animRes.AfterState);

            // Second scan must report all applied settings as ALREADY_OPTIMAL with 0 remaining
            var secondScan = await perfSvc.InspectAllAsync("msi-pie64", "127.0.0.1:5555");
            Assert.Equal(3, secondScan.AlreadyOptimalCount);
            Assert.Equal(0, secondScan.EligibleCount);

            // Rollback restores previous value and marks RESTORED
            var rb = await perfSvc.RollbackAsync(new EmulatorPerformanceRollbackRequest
            {
                InstanceId = "msi-pie64",
                ExpectedDeviceSerial = "127.0.0.1:5555",
                BatchId = apply.BatchId
            });
            Assert.True(rb.Success);
            Assert.Equal(2, rb.SucceededCount);
            Assert.All(rb.Results, r => Assert.Equal(EmulatorEligibilityCategory.RESTORED, r.EligibilityCategory));
            Assert.Equal("1.0", fake.Settings["global:animator_duration_scale"]);
        }

        [Fact]
        public void ReferenceCatalogParity_Reconciles51Entries50UniquePackages_And83TweaksMechanismSplit()
        {
            Assert.Equal(51, PackageClassificationService.ReferenceBloatwareEntries.Count);
            Assert.Equal(50, PackageClassificationService.ReferenceUniquePackages.Count);

            var classifier = new PackageClassificationService();
            foreach (var pkg in PackageClassificationService.ReferenceUniquePackages)
            {
                var cls = classifier.Classify(pkg, isSystemApp: true);
                Assert.True(
                    cls.Tier is EmulatorSafetyTier.SafeToDisable or EmulatorSafetyTier.ReviewRequired or EmulatorSafetyTier.Protected,
                    $"Unmapped reference package: {pkg}");
            }

            var tweaks = EmulatorPerformanceCatalog.All;
            Assert.Equal(83, tweaks.Count);
            Assert.Equal(15, tweaks.Count(t => t.Mechanism is EmulatorTweakMechanism.AndroidSettingsGlobal or EmulatorTweakMechanism.AndroidSettingsSystem or EmulatorTweakMechanism.AndroidSettingsSecure));
            Assert.Equal(50, tweaks.Count(t => t.Mechanism == EmulatorTweakMechanism.SystemProperty));
            Assert.Equal(18, tweaks.Count(t => t.Mechanism == EmulatorTweakMechanism.ReadOnlyProperty));
        }

        [Fact]
        public void AdbDeviceIsolation_RejectsPhysicalUsbPhoneWhenConnectingEmulatorEndpoint()
        {
            Assert.True(AdbConnectionManager.IsEmulatorTransportSerial("127.0.0.1:5555"));
            Assert.True(AdbConnectionManager.IsEmulatorTransportSerial("localhost:5555"));
            Assert.True(AdbConnectionManager.IsEmulatorTransportSerial("emulator-5554"));
            Assert.False(AdbConnectionManager.IsEmulatorTransportSerial("R5CR801234X"));

            Assert.True(AdbConnectionManager.EndpointMatchesSerial("127.0.0.1:5555", "localhost:5555"));
            Assert.False(AdbConnectionManager.EndpointMatchesSerial("R5CR801234X", "127.0.0.1:5555"));
        }

        [Fact]
        public async Task InstallApk_TrimsQuotes_UsesReplaceFlag_AndVerifiesPackageReadback()
        {
            string apkFile = Path.Combine(_tempDir, "sample.apk");
            await File.WriteAllTextAsync(apkFile, "dummy-apk-payload");

            var fake = new FakeAdbExecutor();
            fake.SeedDefaultGuest();
            var svc = new EmulatorDebloaterService(fake, _backup, FakeInstances);

            var res = await svc.InstallApkAsync(new EmulatorInstallApkRequest
            {
                InstanceId = "msi-pie64",
                ExpectedDeviceSerial = "127.0.0.1:5555",
                ApkPath = $"  \"{apkFile}\"  ",
                ReplaceExisting = true
            });

            Assert.True(res.Success);
            Assert.True(res.Verified);
            Assert.Contains("com.example.installedapk", res.Message);
            Assert.Contains(fake.ExecutedCommands, c => c.Contains("install -r") && c.Contains("sample.apk"));
            Assert.True(fake.Packages.ContainsKey("com.example.installedapk"));
        }

        [Fact]
        public async Task ExplicitSingleUninstall_AllowsKnownReviewOptionalPackage_WhileBulkUninstallSkipsIt()
        {
            var fake = new FakeAdbExecutor();
            fake.SeedDefaultGuest();
            fake.Packages["com.google.android.play.games"] = new FakePkgState
            {
                PackageId = "com.google.android.play.games",
                IsSystem = true,
                InstalledUser0 = true,
                Enabled = true
            };
            var svc = new EmulatorDebloaterService(fake, _backup, FakeInstances);

            // Auto bulk uninstall (empty PackageIds) must NOT remove ReviewRequired packages
            var bulk = await svc.ExecuteAdvancedUninstallAsync(new EmulatorOperationRequest
            {
                InstanceId = "msi-pie64",
                ExpectedDeviceSerial = "127.0.0.1:5555",
                PackageIds = new List<string>(),
                Confirmed = true
            });
            Assert.True(bulk.Success);
            Assert.True(fake.Packages["com.google.android.play.games"].InstalledUser0);

            // Explicit single-package uninstall with confirmation removes it cleanly via `shell pm uninstall --user 0`
            var single = await svc.ExecuteCustomActionAsync(new EmulatorOperationRequest
            {
                InstanceId = "msi-pie64",
                ExpectedDeviceSerial = "127.0.0.1:5555",
                PackageIds = new List<string> { "com.google.android.play.games" },
                Operation = EmulatorPackageOperation.UninstallUser0,
                Confirmed = true
            });
            Assert.True(single.Success);
            Assert.Equal(1, single.SucceededCount);
            Assert.False(fake.Packages["com.google.android.play.games"].InstalledUser0);
            Assert.Contains(fake.ExecutedCommands, c => c.Contains("shell pm uninstall --user 0 com.google.android.play.games"));
        }

        [Fact]
        public async Task DeviceIsolation_Scenarios_B_C_D_F_G_EnforceStrictEmulatorTargeting()
        {
            // Scenario B: Physical USB phone ONLY connected while emulator stopped -> must NOT connect to phone
            var phoneOnlyFake = new FakeAdbExecutor { DeviceConnected = false };
            phoneOnlyFake.ExtraDeviceLines.Add("R5CR801234X\tdevice usb:1-1 product:dm1q model:SM_S911B device:dm1q transport_id:7");
            var phoneOnlySvc = new EmulatorDebloaterService(phoneOnlyFake, _backup, FakeInstances);
            var phoneScan = await phoneOnlySvc.ConnectAndScanAsync("msi-pie64");
            Assert.False(phoneScan.DeviceConnected);
            Assert.False(phoneScan.AndroidGuestReady);
            Assert.NotEqual("R5CR801234X", phoneScan.ActiveInstance?.DeviceSerial);

            // ConnectEndpointAsync must also reject connecting to 127.0.0.1:5555 when only physical USB phone is attached
            var connMgr = new AdbConnectionManager(phoneOnlyFake);
            var (connOk, connSerial, _, _) = await connMgr.ConnectEndpointAsync(Path.Combine(_tempDir, "HD-Adb.exe"), "127.0.0.1:5555");
            Assert.False(connOk);
            Assert.Equal(string.Empty, connSerial);

            // Scenario C: Emulator + physical USB phone simultaneously -> targets 127.0.0.1:5555 only
            var dualFake = new FakeAdbExecutor { DeviceConnected = true, Serial = "127.0.0.1:5555" };
            dualFake.SeedDefaultGuest();
            dualFake.ExtraDeviceLines.Add("R5CR801234X\tdevice usb:1-1 product:dm1q model:SM_S911B device:dm1q transport_id:7");
            var dualSvc = new EmulatorDebloaterService(dualFake, _backup, FakeInstances);
            var dualScan = await dualSvc.ConnectAndScanAsync("msi-pie64");
            Assert.True(dualScan.DeviceConnected);
            Assert.True(dualScan.AndroidGuestReady);
            Assert.Equal("127.0.0.1:5555", dualScan.ActiveInstance?.DeviceSerial);
            Assert.DoesNotContain(dualFake.ExecutedCommands, c => c.Contains("-s R5CR801234X", StringComparison.OrdinalIgnoreCase));

            // Scenario D: Emulator starts offline -> auto-connect disconnects offline handle & recovers cleanly
            var offlineFake = new FakeAdbExecutor { DeviceConnected = true, DeviceState = "offline", Serial = "127.0.0.1:5555", RecoverOfflineOnReconnect = true };
            offlineFake.SeedDefaultGuest();
            var offlineSvc = new EmulatorDebloaterService(offlineFake, _backup, FakeInstances);
            var recovered = await offlineSvc.ConnectAndScanAsync("msi-pie64");
            Assert.True(recovered.DeviceConnected);
            Assert.True(recovered.AndroidGuestReady);
            Assert.Contains(offlineFake.ExecutedCommands, c => c.Contains("disconnect 127.0.0.1:5555"));
            Assert.Contains(offlineFake.ExecutedCommands, c => c.Contains("connect 127.0.0.1:5555"));

            // Scenario F: Emulator restarts/disconnects mid-operation -> command reports verified=false, failedCount>0 (never false success)
            var midRestartFake = new FakeAdbExecutor { DeviceConnected = true, Serial = "127.0.0.1:5555", DisconnectOnCommandContaining = "pm disable-user" };
            midRestartFake.SeedDefaultGuest();
            var midSvc = new EmulatorDebloaterService(midRestartFake, _backup, FakeInstances);
            var midRes = await midSvc.ExecuteSafeDebloatAsync("msi-pie64", "127.0.0.1:5555");
            Assert.False(midRes.Success);
            Assert.True(midRes.FailedCount > 0);
            Assert.All(midRes.Results.Where(r => r.SafetyTier != EmulatorSafetyTier.Protected), r => Assert.False(r.Verified));

            // Scenario G: Multiple emulator endpoints exist -> routes strictly to requested instance endpoint
            List<EmulatorInstanceDto> MultiInstances() => new()
            {
                new EmulatorInstanceDto { EmulatorKind = "MSIAppPlayer5", InstanceId = "msi-pie64", DisplayName = "Pie64", InstallDir = _tempDir, AdbExecutablePath = Path.Combine(_tempDir, "HD-Adb.exe"), AdbEndpoint = "127.0.0.1:5555", IsRunning = true },
                new EmulatorInstanceDto { EmulatorKind = "BlueStacks5", InstanceId = "bst-nougat", DisplayName = "Nougat", InstallDir = _tempDir, AdbExecutablePath = Path.Combine(_tempDir, "HD-Adb.exe"), AdbEndpoint = "127.0.0.1:5565", IsRunning = true }
            };
            var multiFake = new FakeAdbExecutor { DeviceConnected = true, Serial = "127.0.0.1:5555" };
            multiFake.SeedDefaultGuest();
            multiFake.ExtraDeviceLines.Add("127.0.0.1:5565\tdevice product:bst model:BlueStacks device:bst transport_id:2");
            var multiSvc = new EmulatorDebloaterService(multiFake, _backup, MultiInstances);
            var wrongSerial = await multiSvc.ExecuteSafeDebloatAsync("msi-pie64", expectedDeviceSerial: "127.0.0.1:5565");
            Assert.True(wrongSerial.AbortedDueToSafety);
            Assert.Contains("mismatch", wrongSerial.AbortReason ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task InstallApk_FailureAndMissingFile_NeverReportVerifiedSuccess()
        {
            string apkFile = Path.Combine(_tempDir, "bad.apk");
            await File.WriteAllTextAsync(apkFile, "corrupt");

            var fake = new FakeAdbExecutor { FailApkInstall = true };
            fake.SeedDefaultGuest();
            var svc = new EmulatorDebloaterService(fake, _backup, FakeInstances);

            var failRes = await svc.InstallApkAsync(new EmulatorInstallApkRequest
            {
                InstanceId = "msi-pie64",
                ExpectedDeviceSerial = "127.0.0.1:5555",
                ApkPath = apkFile,
                ReplaceExisting = true
            });
            Assert.False(failRes.Success);
            Assert.False(failRes.Verified);
            Assert.False(fake.Packages.ContainsKey("com.example.installedapk"));

            var missingRes = await svc.InstallApkAsync(new EmulatorInstallApkRequest
            {
                InstanceId = "msi-pie64",
                ExpectedDeviceSerial = "127.0.0.1:5555",
                ApkPath = Path.Combine(_tempDir, "does_not_exist.apk"),
                ReplaceExisting = true
            });
            Assert.False(missingRes.Success);
            Assert.False(missingRes.Verified);
        }

        [Fact]
        public void FreeFireFpsBoost_ResolvesEmbeddedBatResource_AndReplacesDestWithoutPause()
        {
            var backup = new EmulatorBackupService(_tempDir);
            var svc = new FreeFireFpsBoostService(
                new FakeAdbExecutor(),
                new AdbConnectionManager(new FakeAdbExecutor()),
                new EmulatorDiscoveryService(new FakeAdbExecutor()),
                backup);

            var (content, source, err) = svc.ResolveAuthoritativeBatScript();
            Assert.True(string.IsNullOrWhiteSpace(err), err);
            Assert.False(string.IsNullOrWhiteSpace(content));
            Assert.False(string.IsNullOrWhiteSpace(source));
            Assert.True(FreeFireFpsBoostService.ValidateBatTemplate(content));

            string bs5Dir = Path.Combine(_tempDir, "CustomDrive", "BlueStacks_nxt");
            Directory.CreateDirectory(bs5Dir);
            string prepared = FreeFireFpsBoostService.PrepareTargetBatContent(content!, bs5Dir);
            Assert.Contains($"set \"DEST={bs5Dir}\"", prepared);
            Assert.DoesNotContain("BlueStacks_msi5", prepared);
            Assert.DoesNotContain("\npause", prepared, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("certutil -f -decode", prepared);
        }

        [Fact]
        public async Task FreeFireFpsBoost_RealBatDeploysAndVerifiesPeDll_ToBothMsiAndBlueStacks5CustomPaths()
        {
            string msiDir = Path.Combine(_tempDir, "Games", "CustomMsi5");
            string bs5Dir = Path.Combine(_tempDir, "Emulators", "CustomBS5");
            string msiData = Path.Combine(_tempDir, "DataMsi");
            string bs5Data = Path.Combine(_tempDir, "DataBs5");
            Directory.CreateDirectory(msiDir);
            Directory.CreateDirectory(bs5Dir);
            Directory.CreateDirectory(msiData);
            Directory.CreateDirectory(bs5Data);
            File.WriteAllBytes(Path.Combine(msiDir, "HD-Player.exe"), new byte[] { 0x4D, 0x5A });
            File.WriteAllBytes(Path.Combine(msiDir, "HD-Adb.exe"), new byte[] { 0x4D, 0x5A });
            File.WriteAllBytes(Path.Combine(bs5Dir, "HD-Player.exe"), new byte[] { 0x4D, 0x5A });
            File.WriteAllBytes(Path.Combine(bs5Dir, "HD-Adb.exe"), new byte[] { 0x4D, 0x5A });
            File.WriteAllText(Path.Combine(msiData, "bluestacks.conf"), "bst.feature.adb_access=\"1\"\n");
            File.WriteAllText(Path.Combine(bs5Data, "bluestacks.conf"), "bst.feature.adb_access=\"1\"\n");
            // Seed pre-existing version.dll in BS5 to verify backup creation
            File.WriteAllBytes(Path.Combine(bs5Dir, "version.dll"), new byte[] { 1, 2, 3, 4 });

            var instances = new List<EmulatorInstanceDto>
            {
                new()
                {
                    EmulatorKind = "MSI App Player 5",
                    InstanceId = "MSI App Player 5:Pie64",
                    DisplayName = "MSI App Player",
                    InstallDir = msiDir,
                    UserDataDir = msiData,
                    AdbExecutablePath = Path.Combine(msiDir, "HD-Adb.exe"),
                    AdbEndpoint = "127.0.0.1:5555",
                    AdbEnabledInConfig = true
                },
                new()
                {
                    EmulatorKind = "BlueStacks 5",
                    InstanceId = "BlueStacks 5:Pie64",
                    DisplayName = "BlueStacks 5",
                    InstallDir = bs5Dir,
                    UserDataDir = bs5Data,
                    AdbExecutablePath = Path.Combine(bs5Dir, "HD-Adb.exe"),
                    AdbEndpoint = "127.0.0.1:5565",
                    AdbEnabledInConfig = true
                }
            };

            var fakeAdb = new FakeAdbExecutor();
            var backup = new EmulatorBackupService(_tempDir);
            var svc = new EmulatorDebloaterService(fakeAdb, backup, () => instances);

            var inspect = await svc.InspectFpsBoostAsync();
            Assert.True(inspect.Success);
            Assert.True(inspect.ScriptAvailable);
            Assert.Equal(2, inspect.Targets.Count);
            Assert.All(inspect.Targets, t => Assert.True(t.IsInstalled));

            // 1. Deploy to MSI App Player 5 custom path using the real deploy-version-x3.bat
            var msiRes = await svc.ApplyFpsBoostAsync(new FreeFireFpsBoostApplyRequest
            {
                Target = FpsBoostEmulatorTarget.MsiAppPlayer5,
                TargetName = "MsiAppPlayer5",
                Confirmed = true
            });
            Assert.True(msiRes.Success, msiRes.Message);
            Assert.True(msiRes.Verified);
            Assert.Equal(Path.Combine(msiDir, "version.dll"), msiRes.DeployedDllPath);
            Assert.True(File.Exists(msiRes.DeployedDllPath));
            Assert.True(msiRes.DeployedDllBytes > 10000);
            Assert.False(string.IsNullOrWhiteSpace(msiRes.DeployedDllSha256));

            // 2. Deploy to BlueStacks 5 custom path using the real deploy-version-x3.bat (with backup of prior DLL)
            var bs5Res = await svc.ApplyFpsBoostAsync(new FreeFireFpsBoostApplyRequest
            {
                Target = FpsBoostEmulatorTarget.BlueStacks5,
                TargetName = "BlueStacks5",
                Confirmed = true
            });
            Assert.True(bs5Res.Success, bs5Res.Message);
            Assert.True(bs5Res.Verified);
            Assert.True(bs5Res.HadExistingBackup);
            Assert.True(File.Exists(bs5Res.BackupPath));
            Assert.Equal(Path.Combine(bs5Dir, "version.dll"), bs5Res.DeployedDllPath);
            Assert.Equal(msiRes.DeployedDllSha256, bs5Res.DeployedDllSha256);
            Assert.Equal("127.0.0.1:5565", bs5Res.AdbEndpoint);
            Assert.DoesNotContain(msiDir, msiRes.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(bs5Dir, bs5Res.Message, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("version.dll", msiRes.Message, StringComparison.OrdinalIgnoreCase);
            Assert.All(inspect.Targets, t => Assert.DoesNotContain(t.InstallDir, t.AvailabilityMessage, StringComparison.OrdinalIgnoreCase));

            // 3. Remove FPS Boost from BlueStacks 5 and verify DLL removal & inspect refresh
            var remRes = await svc.RemoveFpsBoostAsync(new FreeFireFpsBoostApplyRequest
            {
                Target = FpsBoostEmulatorTarget.BlueStacks5,
                TargetName = "BlueStacks5",
                Confirmed = true
            });
            Assert.True(remRes.Success, remRes.Message);
            Assert.True(remRes.Verified);
            Assert.False(File.Exists(Path.Combine(bs5Dir, "version.dll")));
            Assert.DoesNotContain(bs5Dir, remRes.Message, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(remRes.UpdatedInspect);
            Assert.False(remRes.UpdatedInspect!.Targets.First(t => t.Target == FpsBoostEmulatorTarget.BlueStacks5).VersionDllDeployed);
        }

        [Fact]
        public async Task FreeFireFpsBoost_EnforcesConfirmation_MissingTarget_PathSafety_AndSingleRunGate()
        {
            var fakeAdb = new FakeAdbExecutor();
            var backup = new EmulatorBackupService(_tempDir);
            string bs5Dir = Path.Combine(_tempDir, "BlueStacks_nxt");
            Directory.CreateDirectory(bs5Dir);
            File.WriteAllBytes(Path.Combine(bs5Dir, "HD-Player.exe"), new byte[] { 0x4D, 0x5A });

            var instances = new List<EmulatorInstanceDto>
            {
                new()
                {
                    EmulatorKind = "BlueStacks 5",
                    InstanceId = "BlueStacks 5:Pie64",
                    DisplayName = "BlueStacks 5",
                    InstallDir = bs5Dir
                }
            };

            // Slow fake BAT runner to test single-execution lock
            var entered = new TaskCompletionSource<bool>();
            var release = new TaskCompletionSource<bool>();
            var slowRunner = new SlowFakeBatRunner(entered, release);
            var svc = new EmulatorDebloaterService(fakeAdb, backup, () => instances, slowRunner);

            // Unconfirmed request rejected
            var unconfirmed = await svc.ApplyFpsBoostAsync(new FreeFireFpsBoostApplyRequest
            {
                Target = FpsBoostEmulatorTarget.BlueStacks5,
                Confirmed = false
            });
            Assert.False(unconfirmed.Success);
            Assert.True(unconfirmed.RequiresConfirmation);

            // Missing MSI App Player 5 rejected cleanly (does not fall back to BlueStacks 5)
            var missingMsi = await svc.ApplyFpsBoostAsync(new FreeFireFpsBoostApplyRequest
            {
                Target = FpsBoostEmulatorTarget.MsiAppPlayer5,
                Confirmed = true
            });
            Assert.False(missingMsi.Success);
            Assert.Contains("not detected", missingMsi.Message, StringComparison.OrdinalIgnoreCase);

            // Protected Windows system directory rejected
            Assert.False(FreeFireFpsBoostService.IsSafeEmulatorInstallDir(Environment.GetFolderPath(Environment.SpecialFolder.System)));
            Assert.False(FreeFireFpsBoostService.IsSafeEmulatorInstallDir(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)));

            // Concurrent duplicate execution blocked
            var firstTask = svc.ApplyFpsBoostAsync(new FreeFireFpsBoostApplyRequest
            {
                Target = FpsBoostEmulatorTarget.BlueStacks5,
                Confirmed = true
            });
            await entered.Task;
            var secondRes = await svc.ApplyFpsBoostAsync(new FreeFireFpsBoostApplyRequest
            {
                Target = FpsBoostEmulatorTarget.BlueStacks5,
                Confirmed = true
            });
            Assert.False(secondRes.Success);
            Assert.True(secondRes.AlreadyRunning);

            release.SetResult(true);
            var firstRes = await firstTask;
            Assert.False(firstRes.Verified); // slow fake runner did not emit DLL
        }

        private sealed class SlowFakeBatRunner : IBatScriptRunner
        {
            private readonly TaskCompletionSource<bool> _entered;
            private readonly TaskCompletionSource<bool> _release;
            public SlowFakeBatRunner(TaskCompletionSource<bool> entered, TaskCompletionSource<bool> release)
            {
                _entered = entered;
                _release = release;
            }
            public async Task<(int ExitCode, string Output)> RunBatAsync(string batFilePath, TimeSpan timeout, CancellationToken ct = default)
            {
                _entered.TrySetResult(true);
                await _release.Task;
                return (0, "ok");
            }
        }
    }
}
