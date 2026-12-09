#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.Emulator
{
    public sealed record GuestReadinessInfo(
        bool IsGuestReady,
        bool BootCompleted,
        string AndroidVersion,
        string DeviceModel,
        string DeviceManufacturer,
        string Message);

    /// <summary>
    /// Manages ADB server lifecycle, endpoint connectivity, disconnection, `adb devices -l`
    /// state inspection, and Android guest boot-readiness probing.
    /// Never fabricates a connection or ignores offline/unauthorized states.
    /// </summary>
    public sealed class AdbConnectionManager
    {
        private readonly IAdbCommandExecutor _adb;
        private readonly SemaphoreSlim _serverStartLock = new(1, 1);

        public AdbConnectionManager(IAdbCommandExecutor adb)
        {
            _adb = adb;
        }

        public static bool IsAdbServerPortListening()
        {
            try
            {
                using var tcp = new TcpClient();
                var ar = tcp.BeginConnect("127.0.0.1", 5037, null, null);
                bool ok = ar.AsyncWaitHandle.WaitOne(TimeSpan.FromMilliseconds(200));
                if (ok && tcp.Connected)
                {
                    tcp.EndConnect(ar);
                    return true;
                }
            }
            catch { }

            try
            {
                return Process.GetProcessesByName("HD-Adb").Length > 0 ||
                       Process.GetProcessesByName("adb").Length > 0;
            }
            catch { return false; }
        }

        public async Task<bool> EnsureAdbServerStartedAsync(string adbPath, CancellationToken ct = default)
        {
            if (IsAdbServerPortListening())
                return true;

            await _serverStartLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (IsAdbServerPortListening())
                    return true;

                var res = await _adb.RunAsync(adbPath, "start-server", TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
                return res.Succeeded || IsAdbServerPortListening();
            }
            finally
            {
                _serverStartLock.Release();
            }
        }

        public async Task<EmulatorDevicesResponse> ListDevicesAsync(string adbPath, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(adbPath))
            {
                return new EmulatorDevicesResponse
                {
                    Success = false,
                    Message = "No ADB / HD-Adb executable located."
                };
            }

            await EnsureAdbServerStartedAsync(adbPath, ct).ConfigureAwait(false);
            var res = await _adb.RunAsync(adbPath, "devices -l", TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            if (!res.Succeeded)
            {
                return new EmulatorDevicesResponse
                {
                    Success = false,
                    AdbExecutablePath = adbPath,
                    Message = string.IsNullOrWhiteSpace(res.StdErr) ? "Failed to execute 'adb devices -l'." : res.StdErr
                };
            }

            var devices = ParseDevicesOutput(res.StdOut);
            return new EmulatorDevicesResponse
            {
                Success = true,
                AdbExecutablePath = adbPath,
                Devices = devices,
                Message = devices.Count == 0
                    ? "ADB server active, zero Android devices attached."
                    : $"{devices.Count(d => d.IsOnline)} online device(s), {devices.Count} total listed."
            };
        }

        public static bool IsEmulatorTransportSerial(string? serial)
        {
            if (string.IsNullOrWhiteSpace(serial)) return false;
            string s = serial.Trim();
            if (s.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase))
                return true;
            return s.StartsWith("127.0.0.1:", StringComparison.OrdinalIgnoreCase) ||
                   s.StartsWith("localhost:", StringComparison.OrdinalIgnoreCase) ||
                   s.StartsWith("[::1]:", StringComparison.OrdinalIgnoreCase);
        }

        public static bool EndpointMatchesSerial(string? serial, string? endpoint)
        {
            if (string.IsNullOrWhiteSpace(serial) || string.IsNullOrWhiteSpace(endpoint))
                return false;

            string s = serial.Trim();
            string e = endpoint.Trim();
            if (s.Equals(e, StringComparison.OrdinalIgnoreCase))
                return true;

            string Norm(string val) =>
                val.StartsWith("localhost:", StringComparison.OrdinalIgnoreCase)
                    ? "127.0.0.1:" + val["localhost:".Length..]
                    : val;

            return Norm(s).Equals(Norm(e), StringComparison.OrdinalIgnoreCase);
        }

        public async Task<(bool ConnectedOnline, string Serial, EmulatorConnectedDeviceDto? Device, string Message)> ConnectEndpointAsync(
            string adbPath,
            string endpoint,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(adbPath))
                return (false, string.Empty, null, "ADB executable not available.");
            if (string.IsNullOrWhiteSpace(endpoint))
                return (false, string.Empty, null, "ADB endpoint is empty.");

            await EnsureAdbServerStartedAsync(adbPath, ct).ConfigureAwait(false);
            var connRes = await _adb.RunAsync(adbPath, $"connect {endpoint}", TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            var listRes = await ListDevicesAsync(adbPath, ct).ConfigureAwait(false);

            var matched = listRes.Devices.FirstOrDefault(d => EndpointMatchesSerial(d.Serial, endpoint));

            if (matched != null && matched.IsOnline)
            {
                return (true, matched.Serial, matched, $"Connected online to '{matched.Serial}'.");
            }

            if (matched != null)
            {
                return (false, matched.Serial, matched, $"Device '{matched.Serial}' state is '{matched.State}' (not online).");
            }

            string err = !string.IsNullOrWhiteSpace(connRes.CombinedOutput)
                ? connRes.CombinedOutput
                : "Unable to establish an online ADB device connection.";
            return (false, string.Empty, null, err);
        }

        public async Task<EmulatorDevicesResponse> DisconnectDeviceAsync(
            string adbPath,
            string? serial = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(adbPath))
                return new EmulatorDevicesResponse { Success = false, Message = "ADB executable not available." };

            string arg = string.IsNullOrWhiteSpace(serial) ? "disconnect" : $"disconnect {serial.Trim()}";
            var res = await _adb.RunAsync(adbPath, arg, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
            var after = await ListDevicesAsync(adbPath, ct).ConfigureAwait(false);
            after.Success = res.Succeeded;
            after.Message = string.IsNullOrWhiteSpace(res.CombinedOutput)
                ? $"Disconnected {(string.IsNullOrWhiteSpace(serial) ? "all TCP devices" : serial)}."
                : res.CombinedOutput;
            return after;
        }

        public async Task<EmulatorRestartAdbResponse> RestartAdbServerAsync(string adbPath, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(adbPath))
            {
                return new EmulatorRestartAdbResponse
                {
                    Success = false,
                    Message = "No ADB executable found on disk."
                };
            }

            await _adb.RunAsync(adbPath, "kill-server", TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            await Task.Delay(300, ct).ConfigureAwait(false);
            var startRes = await _adb.RunAsync(adbPath, "start-server", TimeSpan.FromSeconds(12), ct).ConfigureAwait(false);
            var listRes = await ListDevicesAsync(adbPath, ct).ConfigureAwait(false);

            return new EmulatorRestartAdbResponse
            {
                Success = startRes.Succeeded || listRes.Success,
                AdbExecutablePath = adbPath,
                Devices = listRes.Devices,
                Message = startRes.Succeeded
                    ? $"ADB server restarted. {listRes.Message}"
                    : $"ADB restart issue: {startRes.CombinedOutput}"
            };
        }

        public async Task<GuestReadinessInfo> ProbeGuestReadinessAsync(string adbPath, string serial, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(adbPath) || string.IsNullOrWhiteSpace(serial))
                return new GuestReadinessInfo(false, false, "", "", "", "Missing ADB path or device serial.");

            // Check online state in `adb devices -l` strictly first
            var devs = await ListDevicesAsync(adbPath, ct).ConfigureAwait(false);
            var match = devs.Devices.FirstOrDefault(d => d.Serial.Equals(serial, StringComparison.OrdinalIgnoreCase));
            if (match == null)
                return new GuestReadinessInfo(false, false, "", "", "", $"Device '{serial}' is not attached.");
            if (!match.IsOnline)
                return new GuestReadinessInfo(false, false, "", match.Model, "", $"Device '{serial}' is in '{match.State}' state (must be 'device').");

            var propCmd = await _adb.RunAsync(
                adbPath,
                $"-s {serial} shell \"getprop sys.boot_completed; echo '|'; getprop ro.build.version.release; echo '|'; getprop ro.product.model; echo '|'; getprop ro.product.manufacturer\"",
                TimeSpan.FromSeconds(8),
                ct).ConfigureAwait(false);

            if (!propCmd.Succeeded)
            {
                return new GuestReadinessInfo(false, false, "", match.Model, "", $"Guest shell unresponsive: {propCmd.CombinedOutput}");
            }

            string[] parts = propCmd.StdOut.Split('|', StringSplitOptions.TrimEntries);
            bool bootDone = parts.Length > 0 && parts[0].Trim() == "1";
            string ver = parts.Length > 1 ? parts[1].Trim() : string.Empty;
            string model = parts.Length > 2 && !string.IsNullOrEmpty(parts[2].Trim()) ? parts[2].Trim() : match.Model;
            string mfr = parts.Length > 3 ? parts[3].Trim() : string.Empty;

            if (!bootDone)
            {
                return new GuestReadinessInfo(
                    IsGuestReady: false,
                    BootCompleted: false,
                    AndroidVersion: ver,
                    DeviceModel: model,
                    DeviceManufacturer: mfr,
                    Message: "Android guest is attached via ADB but still booting (`sys.boot_completed != 1`).");
            }

            // Verify Android PackageManager binder service is actually responsive (ADB server ready != guest ready)
            var pmPing = await _adb.RunAsync(adbPath, $"-s {serial} shell pm path android", TimeSpan.FromSeconds(8), ct).ConfigureAwait(false);
            bool pmReady = pmPing.Succeeded &&
                           !pmPing.CombinedOutput.Contains("closed", StringComparison.OrdinalIgnoreCase) &&
                           !pmPing.CombinedOutput.Contains("Can't find service", StringComparison.OrdinalIgnoreCase) &&
                           !pmPing.CombinedOutput.Contains("Failure", StringComparison.OrdinalIgnoreCase);

            return new GuestReadinessInfo(
                IsGuestReady: pmReady,
                BootCompleted: true,
                AndroidVersion: ver,
                DeviceModel: model,
                DeviceManufacturer: mfr,
                Message: pmReady
                    ? $"Android {ver} ({mfr} {model}) booted and package service ready."
                    : $"Android guest '{serial}' is booting or package service unavailable: {pmPing.CombinedOutput}");
        }

        public async Task<EmulatorGuestCapabilityDto> ProbeGuestCapabilityAsync(
            string adbPath,
            string serial,
            EmulatorInstanceDto? instance = null,
            CancellationToken ct = default)
        {
            var cap = ReadEmulatorHostRootConfig(instance);
            if (string.IsNullOrWhiteSpace(adbPath) || string.IsNullOrWhiteSpace(serial))
                return cap;

            var idRes = await _adb.RunAsync(adbPath, $"-s {serial} shell id", TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
            if (!idRes.Succeeded)
            {
                cap.AdbRootResponse = idRes.CombinedOutput;
                return cap;
            }

            cap.Probed = true;
            cap.ShellIdentity = idRes.StdOut.Trim();
            cap.IsShellRoot = cap.ShellIdentity.Contains("uid=0", StringComparison.OrdinalIgnoreCase);

            var metaRes = await _adb.RunAsync(
                adbPath,
                $"-s {serial} shell \"getprop ro.build.type; echo '|'; getprop ro.debuggable; echo '|'; getprop ro.secure; echo '|'; getprop service.adb.root; echo '|'; getprop ro.build.version.sdk; echo '|'; getprop ro.build.version.release; echo '|'; getprop ro.product.manufacturer; echo '|'; getprop ro.product.model\"",
                TimeSpan.FromSeconds(8),
                ct).ConfigureAwait(false);

            if (metaRes.Succeeded && !string.IsNullOrWhiteSpace(metaRes.StdOut))
            {
                string[] parts = metaRes.StdOut.Split('|');
                cap.BuildType = parts.Length > 0 ? parts[0].Trim() : string.Empty;
                cap.IsDebuggable = parts.Length > 1 && parts[1].Trim() == "1";
                string svcAdbRoot = parts.Length > 3 ? parts[3].Trim() : string.Empty;
                if (parts.Length > 4 && int.TryParse(parts[4].Trim(), out int sdk))
                    cap.AndroidSdkLevel = sdk;
                cap.AndroidVersion = parts.Length > 5 ? parts[5].Trim() : string.Empty;
                cap.DeviceManufacturer = parts.Length > 6 ? parts[6].Trim() : string.Empty;
                cap.DeviceModel = parts.Length > 7 ? parts[7].Trim() : string.Empty;

                if (!cap.IsShellRoot && svcAdbRoot == "1")
                    cap.IsShellRoot = true;
            }

            if (cap.IsShellRoot)
            {
                cap.AdbRootSupported = true;
                cap.AdbRootResponse = "ADB shell already running as root (uid=0).";
                cap.RootAvailable = true;
                cap.RootMethod = "AdbRootUid0";
                cap.RootStatusLabel = "Root Available";
                return cap;
            }

            if (cap.IsDebuggable || string.Equals(cap.BuildType, "userdebug", StringComparison.OrdinalIgnoreCase) || string.Equals(cap.BuildType, "eng", StringComparison.OrdinalIgnoreCase))
            {
                cap.AdbRootSupported = true;
                cap.AdbRootResponse = $"Optional `adb root` supported by {cap.BuildType} build (ro.debuggable=1), but current shell is unprivileged (uid=2000).";
            }
            else
            {
                cap.AdbRootSupported = false;
                string bt = string.IsNullOrWhiteSpace(cap.BuildType) ? "user" : cap.BuildType;
                cap.AdbRootResponse = $"Blocked: '{bt}' production build (ro.debuggable=0); adbd cannot run as root.";
            }

            // Read-only probe for `su -c id` availability without modifying emulator files or rooting
            var suCheck = await _adb.RunAsync(adbPath, $"-s {serial} shell which su", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
            bool suPathFound = suCheck.Succeeded && suCheck.StdOut.Trim().Contains("su", StringComparison.OrdinalIgnoreCase) &&
                               !suCheck.StdOut.Contains("not found", StringComparison.OrdinalIgnoreCase);

            var suId = await _adb.RunAsync(adbPath, $"-s {serial} shell su -c id", TimeSpan.FromSeconds(6), ct).ConfigureAwait(false);
            string suOut = suId.CombinedOutput.Trim();
            cap.SuAvailable = suPathFound || !suOut.Contains("not found", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(suOut);
            cap.SuRootGranted = suId.Succeeded && suOut.Contains("uid=0", StringComparison.OrdinalIgnoreCase);
            cap.SuResponse = string.IsNullOrWhiteSpace(suOut) ? (cap.SuAvailable ? "su binary found, non-zero exit" : "su binary unavailable") : suOut;

            if (cap.SuRootGranted)
            {
                cap.RootAvailable = true;
                cap.RootMethod = "SuBinary";
                cap.RootStatusLabel = "Root Available";
            }
            else
            {
                cap.RootAvailable = false;
                cap.RootMethod = "None";
                cap.RootStatusLabel = "Root Unavailable";
            }

            return cap;
        }

        private static EmulatorGuestCapabilityDto ReadEmulatorHostRootConfig(EmulatorInstanceDto? instance)
        {
            var cap = new EmulatorGuestCapabilityDto();
            try
            {
                string? userDataDir = instance?.UserDataDir;
                if (!string.IsNullOrWhiteSpace(userDataDir))
                {
                    string confPath = System.IO.Path.Combine(userDataDir, "bluestacks.conf");
                    if (System.IO.File.Exists(confPath))
                    {
                        string text = System.IO.File.ReadAllText(confPath);
                        var m = Regex.Match(text, @"bst\.feature\.rooting\s*=\s*""([^""]*)""", RegexOptions.IgnoreCase);
                        if (m.Success)
                        {
                            cap.EmulatorRootConfigSupported = true;
                            cap.EmulatorRootConfigEnabled = m.Groups[1].Value.Trim() == "1";
                            cap.OptionalRootExplanation = cap.EmulatorRootConfigEnabled
                                ? "Emulator configuration `bst.feature.rooting=\"1\"` is enabled; verifying in-guest root response."
                                : "Emulator configuration includes optional root toggle (`bst.feature.rooting=\"0\"`). Enable manually in emulator preferences if you choose to allow root tweaks; Error Optimizer never modifies security settings automatically.";
                        }
                    }
                }
            }
            catch { }
            return cap;
        }

        public static List<EmulatorConnectedDeviceDto> ParseDevicesOutput(string raw)
        {
            var list = new List<EmulatorConnectedDeviceDto>();
            if (string.IsNullOrWhiteSpace(raw)) return list;

            foreach (var rawLine in raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("List of devices attached", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith("*", StringComparison.Ordinal))
                    continue;

                var m = Regex.Match(line, @"^(\S+)\s+(\S+)(.*)$");
                if (!m.Success) continue;

                string serial = m.Groups[1].Value;
                string state = m.Groups[2].Value;
                string meta = m.Groups[3].Value;

                list.Add(new EmulatorConnectedDeviceDto
                {
                    Serial = serial,
                    State = state,
                    IsOnline = state.Equals("device", StringComparison.OrdinalIgnoreCase),
                    Product = ExtractMetaToken(meta, "product:"),
                    Model = ExtractMetaToken(meta, "model:"),
                    DeviceName = ExtractMetaToken(meta, "device:"),
                    TransportId = ExtractMetaToken(meta, "transport_id:"),
                    RawLine = line
                });
            }
            return list;
        }

        private static string ExtractMetaToken(string meta, string prefix)
        {
            var m = Regex.Match(meta, Regex.Escape(prefix) + @"(\S+)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups[1].Value : string.Empty;
        }
    }
}
