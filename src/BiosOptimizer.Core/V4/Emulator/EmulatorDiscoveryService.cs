#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.IPC.Contracts;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Emulator
{
    public sealed record ResolvedAdbBinary(string ExecutablePath, string ResolutionSource);

    /// <summary>
    /// Detects installed and running Android emulators (MSI App Player 5, BlueStacks 5, and other
    /// compatible ADB-based emulators), resolves ADB prioritizing emulator directories -> Android SDK -> PATH,
    /// and verifies real ADB + Android guest readiness.
    /// Never reports Connected/Ready solely from installation or executable detection.
    /// </summary>
    public sealed class EmulatorDiscoveryService
    {
        private readonly IAdbCommandExecutor _adb;
        private readonly AdbConnectionManager _conn;

        public EmulatorDiscoveryService(IAdbCommandExecutor? adb = null, AdbConnectionManager? conn = null)
        {
            _adb = adb ?? new AdbProcessRunnerShim();
            _conn = conn ?? new AdbConnectionManager(_adb);
        }

        // Adapter used when default parameterless constructor is invoked
        private sealed class AdbProcessRunnerShim : IAdbCommandExecutor
        {
            private readonly AdbCommandExecutor _inner = new();
            public Task<AdbCommandResult> RunAsync(string p, string a, TimeSpan? t = null, CancellationToken ct = default) =>
                _inner.RunAsync(p, a, t, ct);
        }

        public static bool IsValidEndpoint(string? endpoint)
        {
            if (string.IsNullOrWhiteSpace(endpoint)) return false;
            string t = endpoint.Trim();
            if (Regex.IsMatch(t, @"^[a-zA-Z0-9._-]+:\d{2,5}$"))
            {
                int port = int.Parse(t[(t.LastIndexOf(':') + 1)..]);
                return port is > 0 and <= 65535;
            }
            return t.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase);
        }

        public static bool TestAdbBinaryHealth(string executablePath)
        {
            if (string.IsNullOrWhiteSpace(executablePath))
                return false;

            try
            {
                bool isBareCommand = executablePath.IndexOf(Path.DirectorySeparatorChar) < 0 &&
                                     executablePath.IndexOf(Path.AltDirectorySeparatorChar) < 0;
                if (!isBareCommand && !File.Exists(executablePath))
                    return false;

                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = executablePath,
                    Arguments = "version",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                if (p == null) return false;
                if (!p.WaitForExit(1500))
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    return false;
                }
                return p.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        public ResolvedAdbBinary? ResolveAdbBinary(IEnumerable<EmulatorInstanceDto>? instances = null)
        {
            // 1. Emulator installation directories first (highest priority, HD-Adb.exe -> adb.exe)
            if (instances != null)
            {
                foreach (var inst in instances)
                {
                    if (!string.IsNullOrWhiteSpace(inst.AdbExecutablePath) &&
                        File.Exists(inst.AdbExecutablePath) &&
                        TestAdbBinaryHealth(inst.AdbExecutablePath))
                        return new ResolvedAdbBinary(inst.AdbExecutablePath, $"Emulator Install ({inst.EmulatorKind})");

                    string? inDir = ResolveValidatedAdbInDir(inst.InstallDir);
                    if (inDir != null)
                        return new ResolvedAdbBinary(inDir, $"Emulator Directory ({inst.InstallDir})");
                }
            }

            // 2. Reference Bluestucks Optimizer.exe CommonAdbPaths exact order, followed by secondary emulator paths
            string localSdk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools");
            foreach (var searchDir in new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BlueStacks_nxt"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "BlueStacks_msi5"),
                localSdk,
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "BlueStacks_nxt"),
                @"C:\LDPlayer\LDPlayer9",
                @"C:\Program Files (x86)\Nox\bin",
                @"C:\Program Files\Microvirt\MEmu"
            })
            {
                string? inDir = ResolveValidatedAdbInDir(searchDir);
                if (inDir != null)
                {
                    string src = searchDir.Equals(localSdk, StringComparison.OrdinalIgnoreCase)
                        ? "Android SDK platform-tools"
                        : $"Emulator Directory ({searchDir})";
                    return new ResolvedAdbBinary(inDir, src);
                }
            }

            // 3. Explicit ANDROID_HOME / ANDROID_SDK_ROOT platform-tools fallback
            var sdkRoots = new[]
            {
                Path.Combine(Environment.GetEnvironmentVariable("ANDROID_HOME") ?? "", "platform-tools", "adb.exe"),
                Path.Combine(Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT") ?? "", "platform-tools", "adb.exe")
            };
            foreach (var p in sdkRoots)
            {
                if (!string.IsNullOrWhiteSpace(p) && File.Exists(p) && TestAdbBinaryHealth(p))
                    return new ResolvedAdbBinary(p, "Android SDK platform-tools");
            }

            // 4. System PATH fallback (validated with `adb version`, matching InitializeAdb)
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string? hit = ResolveValidatedAdbInDir(dir.Trim('"'));
                if (hit != null)
                    return new ResolvedAdbBinary(hit, "System PATH");
            }

            if (TestAdbBinaryHealth("adb"))
                return new ResolvedAdbBinary("adb", "System PATH (adb)");

            return null;
        }

        public List<EmulatorInstanceDto> DetectInstalledInstances()
        {
            var list = new List<EmulatorInstanceDto>();
            var runningProcs = GetRunningPlayerProcessInfos();

            TryDetectBlueStacksVariant(
                list,
                "MSI App Player 5",
                new[] { @"SOFTWARE\MSI App Player", @"SOFTWARE\BlueStacks_msi5", @"SOFTWARE\WOW6432Node\BlueStacks_msi5" },
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\BlueStacks_msi5",
                "BlueStacks_msi5",
                "BlueStacks_msi5",
                new[] { "BlueStacks_msi5", "MSI App Player" },
                runningProcs);

            TryDetectBlueStacksVariant(
                list,
                "BlueStacks 5",
                new[] { @"SOFTWARE\BlueStacks_nxt", @"SOFTWARE\WOW6432Node\BlueStacks_nxt" },
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\BlueStacks_nxt",
                "BlueStacks_nxt",
                "BlueStacks_nxt",
                new[] { "BlueStacks_nxt", "BlueStacks 5", "BlueStacks" },
                runningProcs);

            // Detect generic running ADB-based emulators (LDPlayer, Nox, MEmu, MuMu, AVD) if running even without BlueStacks install
            TryDetectGenericRunningEmulators(list);

            return list;
        }

        public async Task<EmulatorDebloatScanResponse> BuildDetectionStatusAsync(
            string? preferredInstanceId = null,
            bool attemptAutoConnect = false,
            CancellationToken ct = default,
            string? preferredDeviceSerial = null)
        {
            var (instances, resolvedAdb, adbServerRunning) = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                var found = DetectInstalledInstances();
                ct.ThrowIfCancellationRequested();
                var adb = ResolveAdbBinary(found);
                bool serverUp = AdbConnectionManager.IsAdbServerPortListening();
                return (found, adb, serverUp);
            }, ct).ConfigureAwait(false);

            bool installed = instances.Count > 0;
            bool running = instances.Any(i => i.IsRunning);

            List<EmulatorConnectedDeviceDto> devices = new();
            if (resolvedAdb != null)
            {
                if (attemptAutoConnect || adbServerRunning || running)
                {
                    var devResp = await _conn.ListDevicesAsync(resolvedAdb.ExecutablePath, ct).ConfigureAwait(false);
                    devices = devResp.Devices;
                    adbServerRunning = AdbConnectionManager.IsAdbServerPortListening();

                    bool hasOnlineEmulator = devices.Any(d => d.IsOnline && AdbConnectionManager.IsEmulatorTransportSerial(d.Serial));
                    bool needsConnectRetry = !hasOnlineEmulator ||
                                             devices.Any(d => d.State.Equals("offline", StringComparison.OrdinalIgnoreCase));
                    if (attemptAutoConnect && needsConnectRetry)
                    {
                        var targetTry = SelectTargetInstance(instances, preferredInstanceId);
                        var candidateEndpoints = new List<string>();
                        void AddCandidate(string? endpoint)
                        {
                            if (!string.IsNullOrWhiteSpace(endpoint) &&
                                !candidateEndpoints.Contains(endpoint, StringComparer.OrdinalIgnoreCase))
                            {
                                candidateEndpoints.Add(endpoint);
                            }
                        }

                        AddCandidate(targetTry?.AdbEndpoint);
                        foreach (var inst in instances) AddCandidate(inst.AdbEndpoint);
                        // Parity with reference Bluestucks Optimizer EnsureDeviceOnline() ports
                        AddCandidate("127.0.0.1:5555");
                        AddCandidate("127.0.0.1:5554");

                        foreach (var ep in candidateEndpoints)
                        {
                            if (devices.Any(d => AdbConnectionManager.EndpointMatchesSerial(d.Serial, ep) &&
                                                 d.State.Equals("offline", StringComparison.OrdinalIgnoreCase)))
                            {
                                await _conn.DisconnectDeviceAsync(resolvedAdb.ExecutablePath, ep, ct).ConfigureAwait(false);
                            }
                            var (connOk, _, _, _) = await _conn.ConnectEndpointAsync(resolvedAdb.ExecutablePath, ep, ct).ConfigureAwait(false);
                            if (connOk) break;
                        }

                        devResp = await _conn.ListDevicesAsync(resolvedAdb.ExecutablePath, ct).ConfigureAwait(false);
                        devices = devResp.Devices;
                    }
                }
            }

            // Never treat installed/running executable alone as connected: strictly require online `adb devices -l`
            // Filter out physical USB Android phones unless explicitly requested via Custom:/preferredDeviceSerial
            EmulatorInstanceDto? active = SelectTargetInstance(instances, preferredInstanceId);
            if (string.IsNullOrWhiteSpace(preferredInstanceId) &&
                active != null &&
                !devices.Any(d => d.IsOnline && AdbConnectionManager.EndpointMatchesSerial(d.Serial, active.AdbEndpoint)))
            {
                var onlineMatchedInstance = instances.FirstOrDefault(inst =>
                    !string.IsNullOrWhiteSpace(inst.AdbEndpoint) &&
                    devices.Any(d => d.IsOnline && AdbConnectionManager.EndpointMatchesSerial(d.Serial, inst.AdbEndpoint)));
                if (onlineMatchedInstance != null)
                {
                    active = onlineMatchedInstance;
                }
            }
            var onlineEmulatorFallback = devices.FirstOrDefault(d => d.IsOnline && AdbConnectionManager.IsEmulatorTransportSerial(d.Serial));
            if (active == null && onlineEmulatorFallback != null)
            {
                active = new EmulatorInstanceDto
                {
                    EmulatorKind = "ADB Android Emulator",
                    InstanceId = $"ADB:{onlineEmulatorFallback.Serial}",
                    DisplayName = string.IsNullOrWhiteSpace(onlineEmulatorFallback.Model) ? onlineEmulatorFallback.Serial : onlineEmulatorFallback.Model,
                    AdbExecutablePath = resolvedAdb?.ExecutablePath ?? string.Empty,
                    AdbEndpoint = onlineEmulatorFallback.Serial,
                    IsRunning = true
                };
                instances.Add(active);
                installed = true;
                running = true;
            }

            bool deviceConnected = false;
            bool guestReady = false;
            var guestCap = new EmulatorGuestCapabilityDto();
            EmulatorConnectionState overallState = EmulatorConnectionState.EmulatorNotInstalled;
            string statusMsg = "No supported Android emulator installation detected.";

            if (!installed)
            {
                overallState = EmulatorConnectionState.EmulatorNotInstalled;
            }
            else if (!running && !devices.Any(d => d.IsOnline && AdbConnectionManager.IsEmulatorTransportSerial(d.Serial)))
            {
                overallState = EmulatorConnectionState.EmulatorInstalledStopped;
                statusMsg = $"{active?.EmulatorKind ?? "Emulator"} installed at '{active?.InstallDir}', currently not running.";
            }
            else
            {
                // Match active online emulator serial strictly from `adb devices -l`, isolating away from physical USB devices
                var matchedOnline = SelectMatchingOnlineEmulatorDevice(devices, active, preferredInstanceId, preferredDeviceSerial);

                if (matchedOnline == null)
                {
                    var nonOnline = devices.FirstOrDefault(d => AdbConnectionManager.IsEmulatorTransportSerial(d.Serial));
                    overallState = EmulatorConnectionState.EmulatorRunningAdbDisconnected;
                    statusMsg = nonOnline != null
                        ? $"Emulator process active, ADB device '{nonOnline.Serial}' is '{nonOnline.State}' (not ready)."
                        : "Emulator is running, but no online ADB device is connected. Click Connect (5555) or enable ADB in emulator settings.";
                    if (active != null)
                    {
                        active.ConnectionState = overallState;
                        active.StatusMessage = statusMsg;
                    }
                }
                else
                {
                    deviceConnected = true;
                    string adbPath = !string.IsNullOrWhiteSpace(active?.AdbExecutablePath)
                        ? active!.AdbExecutablePath
                        : (resolvedAdb?.ExecutablePath ?? string.Empty);

                    var guest = await _conn.ProbeGuestReadinessAsync(adbPath, matchedOnline.Serial, ct).ConfigureAwait(false);
                    guestReady = guest.IsGuestReady;
                    if (guestReady)
                        guestCap = await _conn.ProbeGuestCapabilityAsync(adbPath, matchedOnline.Serial, active, ct).ConfigureAwait(false);
                    overallState = guestReady
                        ? EmulatorConnectionState.GuestAvailableAndReady
                        : EmulatorConnectionState.AdbConnectedGuestInventoryUnavailable;
                    statusMsg = guest.Message;

                    if (active != null)
                    {
                        active.DeviceSerial = matchedOnline.Serial;
                        active.AndroidVersion = guest.AndroidVersion;
                        active.DeviceModel = guest.DeviceModel;
                        active.DeviceManufacturer = guest.DeviceManufacturer;
                        active.IdentityVerified = guestReady;
                        active.ConnectionState = overallState;
                        active.StatusMessage = statusMsg;
                    }
                }
            }

            return new EmulatorDebloatScanResponse
            {
                Success = true,
                ConnectionState = overallState,
                ConnectionMessage = statusMsg,
                EmulatorInstalled = installed,
                EmulatorRunning = running,
                AdbServerRunning = adbServerRunning,
                DeviceConnected = deviceConnected,
                AndroidGuestReady = guestReady,
                AdbResolvedPath = resolvedAdb?.ExecutablePath ?? string.Empty,
                AdbResolutionSource = resolvedAdb?.ResolutionSource ?? "Not Found",
                DetectedEmulators = instances,
                ActiveInstance = active,
                ConnectedDevices = devices,
                GuestCapability = guestCap
            };
        }

        public static List<EmulatorInstanceDto> ParseBlueStacksConf(
            string confContent,
            string emulatorKind,
            string installDir,
            string userDataDir,
            string adbPath,
            IReadOnlyDictionary<string, int>? runningInstancePids = null)
        {
            var results = new List<EmulatorInstanceDto>();
            bool globalAdb = true;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var displayNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var ports = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var raw in confContent.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                string key = line[..eq].Trim();
                string val = line[(eq + 1)..].Trim().Trim('"');

                if (key.Equals("bst.enable_adb_access", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("bst.feature.adb_access", StringComparison.OrdinalIgnoreCase))
                    globalAdb = val is "1" or "true";

                var m = Regex.Match(key, @"^bst\.instance\.([^.]+)\.(.+)$", RegexOptions.IgnoreCase);
                if (!m.Success) continue;

                string instKey = m.Groups[1].Value;
                string field = m.Groups[2].Value;
                names.Add(instKey);

                if (field.Equals("display_name", StringComparison.OrdinalIgnoreCase))
                    displayNames[instKey] = val;
                else if (field.Equals("status.adb_port", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, out int sp) && sp > 0)
                    ports[instKey] = sp;
                else if (field.Equals("adb_port", StringComparison.OrdinalIgnoreCase) && int.TryParse(val, out int p) && p > 0 && !ports.ContainsKey(instKey))
                    ports[instKey] = p;
            }

            if (names.Count == 0) names.Add("Nougat32");

            foreach (var inst in names.OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            {
                int port = ports.TryGetValue(inst, out int p) ? p : 5555;
                int pid = 0;
                bool isRunning = runningInstancePids != null &&
                                 (runningInstancePids.TryGetValue(inst, out pid) || runningInstancePids.TryGetValue("*", out pid));

                results.Add(new EmulatorInstanceDto
                {
                    EmulatorKind = emulatorKind,
                    InstanceId = $"{emulatorKind}:{inst}",
                    DisplayName = displayNames.TryGetValue(inst, out string? d) && !string.IsNullOrWhiteSpace(d) ? d : inst,
                    InstallDir = installDir,
                    UserDataDir = userDataDir,
                    AdbExecutablePath = adbPath,
                    AdbEndpoint = $"127.0.0.1:{port}",
                    AdbEnabledInConfig = globalAdb,
                    IsRunning = isRunning,
                    ProcessId = pid,
                    ConnectionState = isRunning ? EmulatorConnectionState.EmulatorRunningAdbDisconnected : EmulatorConnectionState.EmulatorInstalledStopped,
                    StatusMessage = isRunning ? "Emulator process active." : "Installed (stopped)."
                });
            }

            return results;
        }

        internal static EmulatorConnectedDeviceDto? SelectMatchingOnlineEmulatorDevice(
            IEnumerable<EmulatorConnectedDeviceDto> devices,
            EmulatorInstanceDto? active,
            string? preferredInstanceId,
            string? preferredDeviceSerial)
        {
            var deviceList = devices as IList<EmulatorConnectedDeviceDto> ?? devices.ToList();
            var onlineEmulators = deviceList
                .Where(d => d.IsOnline && AdbConnectionManager.IsEmulatorTransportSerial(d.Serial))
                .ToList();

            if (!string.IsNullOrWhiteSpace(preferredDeviceSerial))
            {
                // Multi-device isolation: if the requested instance has a configured endpoint that IS currently online
                // as a separate emulator device, refuse cross-endpoint hijacking when preferredDeviceSerial points elsewhere.
                if (active != null &&
                    !string.IsNullOrWhiteSpace(active.AdbEndpoint) &&
                    !string.IsNullOrWhiteSpace(preferredInstanceId) &&
                    !AdbConnectionManager.EndpointMatchesSerial(preferredDeviceSerial, active.AdbEndpoint))
                {
                    bool configuredEndpointOnline = onlineEmulators.Any(d =>
                        AdbConnectionManager.EndpointMatchesSerial(d.Serial, active.AdbEndpoint));
                    if (configuredEndpointOnline || onlineEmulators.Count > 1)
                    {
                        return null;
                    }
                }

                return deviceList.FirstOrDefault(d => d.IsOnline && AdbConnectionManager.EndpointMatchesSerial(d.Serial, preferredDeviceSerial));
            }

            if (active != null && !string.IsNullOrWhiteSpace(active.AdbEndpoint))
            {
                var exact = deviceList.FirstOrDefault(d => d.IsOnline && AdbConnectionManager.EndpointMatchesSerial(d.Serial, active.AdbEndpoint));
                if (exact != null)
                    return exact;

                // If an explicit instance was requested while multiple different online emulators exist, keep strict isolation.
                if (!string.IsNullOrWhiteSpace(preferredInstanceId) && onlineEmulators.Count > 1)
                    return null;
            }

            return onlineEmulators.FirstOrDefault();
        }

        private static EmulatorInstanceDto? SelectTargetInstance(List<EmulatorInstanceDto> list, string? id)
        {
            if (!string.IsNullOrWhiteSpace(id))
            {
                var found = list.FirstOrDefault(i => i.InstanceId.Equals(id, StringComparison.OrdinalIgnoreCase) ||
                                                     i.DeviceSerial.Equals(id, StringComparison.OrdinalIgnoreCase) ||
                                                     i.AdbEndpoint.Equals(id, StringComparison.OrdinalIgnoreCase));
                if (found != null) return found;
            }
            return list.FirstOrDefault(i => i.IsRunning) ?? list.FirstOrDefault();
        }

        private sealed record RunningPlayerInfo(int Pid, string ExePath, string InstallDir);

        private static void TryDetectBlueStacksVariant(
            List<EmulatorInstanceDto> output,
            string kind,
            string[] regKeys,
            string uninstallSubKey,
            string progFolder,
            string dataFolder,
            string[] customFolderHints,
            List<RunningPlayerInfo> runningProcs)
        {
            string installDir = string.Empty;
            string userDataDir = string.Empty;

            void ProbeKey(RegistryKey root, string sub)
            {
                try
                {
                    using var k = root.OpenSubKey(sub, false);
                    if (k == null) return;
                    if (string.IsNullOrWhiteSpace(installDir))
                    {
                        string? cand = k.GetValue("InstallDir")?.ToString()
                                    ?? k.GetValue("EngineDir")?.ToString()
                                    ?? k.GetValue("ClientDir")?.ToString()
                                    ?? k.GetValue("InstallLocation")?.ToString();
                        if (!string.IsNullOrWhiteSpace(cand) && Directory.Exists(cand))
                            installDir = cand.TrimEnd('\\', '/');
                    }
                    if (string.IsNullOrWhiteSpace(userDataDir))
                    {
                        string? candData = k.GetValue("UserDefinedDir")?.ToString()
                                        ?? k.GetValue("DataDir")?.ToString();
                        if (!string.IsNullOrWhiteSpace(candData) && Directory.Exists(candData))
                            userDataDir = candData.TrimEnd('\\', '/');
                    }
                }
                catch { }
            }

            foreach (var sub in regKeys)
            {
                using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var hklm32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
                ProbeKey(hklm64, sub);
                ProbeKey(hklm32, sub);
                ProbeKey(Registry.CurrentUser, sub);
            }

            using (var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
            using (var hklm32 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32))
            {
                ProbeKey(hklm64, uninstallSubKey);
                ProbeKey(hklm32, uninstallSubKey);
            }

            // Running process executable path fallback (distinguishes MSI vs BlueStacks 5 strictly by folder/marker)
            if (string.IsNullOrWhiteSpace(installDir))
            {
                var matchedProc = runningProcs.FirstOrDefault(p =>
                    !string.IsNullOrWhiteSpace(p.InstallDir) &&
                    Directory.Exists(p.InstallDir) &&
                    MatchesEmulatorVariantPath(p.InstallDir, kind, progFolder));
                if (matchedProc != null)
                    installDir = matchedProc.InstallDir;
            }

            if (string.IsNullOrWhiteSpace(installDir))
            {
                foreach (var cand in EnumerateCandidateInstallDirs(progFolder, customFolderHints))
                {
                    if (Directory.Exists(cand) &&
                        (File.Exists(Path.Combine(cand, "HD-Player.exe")) || ResolveAdbInDir(cand) != null))
                    {
                        installDir = cand;
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(userDataDir))
            {
                string candData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), dataFolder);
                if (Directory.Exists(candData)) userDataDir = candData;
            }

            if (string.IsNullOrWhiteSpace(installDir) && string.IsNullOrWhiteSpace(userDataDir))
                return;

            string adb = ResolveAdbInDir(installDir) ?? ResolveAdbInDir(userDataDir) ?? string.Empty;
            string confPath = string.IsNullOrWhiteSpace(userDataDir) ? string.Empty : Path.Combine(userDataDir, "bluestacks.conf");
            string confContent = !string.IsNullOrWhiteSpace(confPath) && File.Exists(confPath) ? File.ReadAllText(confPath) : string.Empty;

            var variantPids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in runningProcs)
            {
                bool matchesDir = !string.IsNullOrWhiteSpace(installDir) &&
                                  !string.IsNullOrWhiteSpace(p.InstallDir) &&
                                  p.InstallDir.Equals(installDir, StringComparison.OrdinalIgnoreCase);
                bool matchesHint = MatchesEmulatorVariantPath(p.InstallDir, kind, progFolder);
                if (matchesDir || matchesHint)
                {
                    variantPids.TryAdd("*", p.Pid);
                }
            }

            output.AddRange(ParseBlueStacksConf(confContent, kind, installDir, userDataDir, adb, variantPids));
        }

        private static bool MatchesEmulatorVariantPath(string? path, string kind, string progFolder)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            if (path.Contains(progFolder, StringComparison.OrdinalIgnoreCase)) return true;
            if (kind.Contains("MSI", StringComparison.OrdinalIgnoreCase))
                return path.Contains("msi", StringComparison.OrdinalIgnoreCase);
            return path.Contains("BlueStacks_nxt", StringComparison.OrdinalIgnoreCase) ||
                   (path.Contains("BlueStacks", StringComparison.OrdinalIgnoreCase) &&
                    !path.Contains("msi", StringComparison.OrdinalIgnoreCase));
        }

        private static IEnumerable<string> EnumerateCandidateInstallDirs(string progFolder, string[] customFolderHints)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var candidates = new List<string>();
            void AddCand(string path)
            {
                if (!string.IsNullOrWhiteSpace(path) && seen.Add(path))
                    candidates.Add(path);
            }

            string pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            string pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

            foreach (var root in new[] { pf64, pf86 })
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                AddCand(Path.Combine(root, progFolder));
                foreach (var hint in customFolderHints)
                    AddCand(Path.Combine(root, hint));
            }

            try
            {
                foreach (var drive in DriveInfo.GetDrives())
                {
                    if (drive.DriveType != DriveType.Fixed || !drive.IsReady) continue;
                    string root = drive.RootDirectory.FullName;
                    foreach (var hint in customFolderHints)
                    {
                        AddCand(Path.Combine(root, hint));
                        AddCand(Path.Combine(root, "Program Files", hint));
                        AddCand(Path.Combine(root, "Games", hint));
                        AddCand(Path.Combine(root, "Emulators", hint));
                    }
                }
            }
            catch { }

            return candidates;
        }

        private static void TryDetectGenericRunningEmulators(List<EmulatorInstanceDto> output)
        {
            var procHints = new (string ProcName, string Kind, int DefaultPort)[]
            {
                ("dnplayer", "LDPlayer", 5555),
                ("Nox", "NoxPlayer", 62001),
                ("MEmu", "MEmu Play", 21503),
                ("qemu-system-x86_64", "Android Emulator", 5554)
            };

            foreach (var (procName, kind, port) in procHints)
            {
                try
                {
                    var procs = Process.GetProcessesByName(procName);
                    if (procs.Length == 0) continue;
                    string path = string.Empty;
                    try { path = procs[0].MainModule?.FileName ?? string.Empty; } catch { }
                    string dir = string.IsNullOrEmpty(path) ? string.Empty : Path.GetDirectoryName(path) ?? string.Empty;
                    output.Add(new EmulatorInstanceDto
                    {
                        EmulatorKind = kind,
                        InstanceId = $"{kind}:default",
                        DisplayName = $"{kind} (PID {procs[0].Id})",
                        InstallDir = dir,
                        AdbExecutablePath = ResolveAdbInDir(dir) ?? string.Empty,
                        AdbEndpoint = port == 5554 ? "emulator-5554" : $"127.0.0.1:{port}",
                        AdbEnabledInConfig = true,
                        IsRunning = true,
                        ProcessId = procs[0].Id,
                        ConnectionState = EmulatorConnectionState.EmulatorRunningAdbDisconnected
                    });
                    foreach (var p in procs) p.Dispose();
                }
                catch { }
            }
        }

        private static List<RunningPlayerInfo> GetRunningPlayerProcessInfos()
        {
            var list = new List<RunningPlayerInfo>();
            foreach (var name in new[] { "HD-Player", "BlueStacks", "BstkSVC" })
            {
                try
                {
                    foreach (var p in Process.GetProcessesByName(name))
                    {
                        try
                        {
                            string exe = string.Empty;
                            try { exe = p.MainModule?.FileName ?? string.Empty; } catch { }
                            string dir = string.IsNullOrEmpty(exe) ? string.Empty : (Path.GetDirectoryName(exe) ?? string.Empty);
                            list.Add(new RunningPlayerInfo(p.Id, exe, dir));
                        }
                        finally
                        {
                            p.Dispose();
                        }
                    }
                }
                catch { }
            }
            return list;
        }

        private static string? ResolveValidatedAdbInDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
            foreach (var exe in new[] { "HD-Adb.exe", "adb.exe", "nox_adb.exe" })
            {
                string full = Path.Combine(dir, exe);
                if (File.Exists(full) && TestAdbBinaryHealth(full)) return full;
            }
            return null;
        }

        private static string? ResolveAdbInDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return null;
            foreach (var exe in new[] { "HD-Adb.exe", "adb.exe", "nox_adb.exe" })
            {
                string full = Path.Combine(dir, exe);
                if (File.Exists(full)) return full;
            }
            return null;
        }
    }
}
