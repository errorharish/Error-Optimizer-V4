#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Persistent;
using BiosOptimizer.Core.V4.Safety;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.AIProcessKiller
{
    public sealed record ProtectionDecision(
        bool IsProtected,
        ProtectionCategory Category,
        string Reason);

    /// <summary>
    /// Dynamic, device-aware, role-based system/driver/GPU/OEM/security protection detector.
    /// Does not rely on a static OEM vendor list: inspects live hardware telemetry (OEM manufacturer,
    /// board/product model, GPU vendor/adapter names), Windows paths, SCM driver types, Authenticode
    /// signer roles, ProtectedApplicationPolicy, and SafetyKernel R01–R28 invariants.
    /// Any unknown or uncertain component fails closed as PROTECTED.
    /// </summary>
    public sealed class UniversalProtectedComponentDetector
    {
        private readonly Func<DeviceHardwareFacts>? _hardwareFactsOverride;
        private readonly int _selfPid;
        private readonly ProtectedApplicationPolicy _protectedAppPolicy = ProtectedApplicationPolicy.Instance;
        private readonly SafetyKernel _safetyKernel = new();

        public UniversalProtectedComponentDetector(Func<DeviceHardwareFacts>? hardwareFactsOverride = null)
        {
            _hardwareFactsOverride = hardwareFactsOverride;
            _selfPid = Process.GetCurrentProcess().Id;
        }

        public DeviceHardwareFacts CaptureHardwareFacts()
        {
            if (_hardwareFactsOverride != null)
                return _hardwareFactsOverride();

            try
            {
                var (profile, _) = AdaptiveOptimizationScanner.Instance.CaptureNormalizedEnvironment(forceRefresh: false);
                var gpus = profile.Hardware.Gpus ?? Array.Empty<GpuCapabilityProfile>();
                string cpuVendor = profile.Hardware.Cpu.Vendor.TryGetValue(out var cv) && cv != CpuVendorKind.Unknown
                    ? cv.ToString()
                    : string.Empty;
                return new DeviceHardwareFacts
                {
                    SystemManufacturer = profile.Hardware.Platform.Manufacturer.Value ?? string.Empty,
                    SystemProductName = profile.Hardware.Platform.Model.Value ?? string.Empty,
                    CpuVendor = cpuVendor,
                    GpuVendors = gpus
                        .Where(g => g.Vendor.TryGetValue(out var gv) && gv != GpuVendorKind.Unknown)
                        .Select(g => g.Vendor.Value.ToString())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    GpuNames = gpus
                        .Select(g => g.Name.Value ?? string.Empty)
                        .Where(v => !string.IsNullOrWhiteSpace(v))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList(),
                    IsLaptop = profile.Hardware.Platform.IsLaptop.TryGetValue(out bool lap) && lap
                };
            }
            catch
            {
                return new DeviceHardwareFacts();
            }
        }

        public ProtectionDecision Evaluate(DiscoveredComponentRecord component, DeviceHardwareFacts hardwareFacts)
        {
            if (component == null)
                return new ProtectionDecision(true, ProtectionCategory.UnknownOrUncertain, "Null component fails closed.");

            string name = component.Name ?? string.Empty;
            string serviceName = component.ServiceName ?? string.Empty;
            string path = component.ExecutablePath ?? string.Empty;
            string publisher = component.Publisher ?? string.Empty;
            string signer = component.SignerSubject ?? string.Empty;
            string product = component.ProductName ?? string.Empty;

            // 1. Self-protection & desktop UI/WebView host protection
            if (component.Kind == ComponentKind.Process &&
                (component.ProcessId <= 4 ||
                 component.ProcessId == _selfPid ||
                 IsSelfHostToken(name) ||
                 IsSelfHostToken(path)))
            {
                return new ProtectionDecision(true, ProtectionCategory.SelfHost,
                    $"Host/kernel process '{name}' (PID {component.ProcessId}) is protected.");
            }

            // 2. Kernel / File-System / Recognizer driver services are strictly non-terminable
            if (component.Kind == ComponentKind.Service && (component.ServiceType & 0x0Bu) != 0)
            {
                return new ProtectionDecision(true, ProtectionCategory.HardwareDriver,
                    $"Windows kernel/file-system driver service '{serviceName}' cannot be stopped.");
            }

            // 3. Windows / Microsoft OS paths & signed Microsoft components
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(path) && IsWindowsSystemPath(path, winDir))
            {
                ProtectionCategory cat = path.Contains(@"\DriverStore\", StringComparison.OrdinalIgnoreCase) ||
                                         path.Contains(@"\drivers\", StringComparison.OrdinalIgnoreCase)
                    ? ProtectionCategory.HardwareDriver
                    : path.Contains("Defender", StringComparison.OrdinalIgnoreCase)
                        ? ProtectionCategory.SecurityInfrastructure
                        : ProtectionCategory.WindowsSystem;
                return new ProtectionDecision(true, cat,
                    $"Protected Windows OS / driver path: '{path}'.");
            }

            if (IsMicrosoftPublisher(publisher) || IsMicrosoftPublisher(signer))
            {
                return new ProtectionDecision(true, ProtectionCategory.MicrosoftSystem,
                    $"Protected signed Microsoft system component ({publisher}).");
            }

            // Session 0 processes without confirmed third-party user-mode identity stay OS/infrastructure protected
            if (component.Kind == ComponentKind.Process && component.SessionId == 0 && string.IsNullOrWhiteSpace(path))
            {
                return new ProtectionDecision(true, ProtectionCategory.WindowsSystem,
                    $"Session 0 process '{name}' without resolvable third-party path is protected.");
            }

            // 4. Dynamic device-aware GPU & OEM / Hardware management protection
            if (MatchesDetectedGpuVendor(hardwareFacts, name, path, publisher, signer, product))
            {
                return new ProtectionDecision(true, ProtectionCategory.GpuInfrastructure,
                    $"Matches detected system GPU vendor hardware/driver infrastructure ({string.Join(", ", hardwareFacts.GpuVendors)}).");
            }

            if (MatchesDetectedOemVendor(hardwareFacts, name, path, publisher, signer, product))
            {
                return new ProtectionDecision(true, ProtectionCategory.OemDeviceManagement,
                    $"Dynamically matches detected device manufacturer '{hardwareFacts.SystemManufacturer}' management software.");
            }

            // 5. SafetyKernel protection check
            if (component.Kind == ComponentKind.Service)
            {
                if (_safetyKernel.EvaluateServiceStop(
                        serviceName,
                        component.ServiceType,
                        0,
                        (uint)(component.StartupType == ServiceStartupType.Disabled ? 4 : 2),
                        component.RunningDependentServices.Count > 0,
                        false,
                        false,
                        allowClosedAppServiceGovernance: false,
                        out string ruleCode,
                        out string skReason,
                        component.DisplayName,
                        path,
                        publisher) == SafetyVerdict.Deny)
                {
                    return new ProtectionDecision(true, ProtectionCategory.CriticalInfrastructure,
                        $"SafetyKernel ({ruleCode}): {skReason}");
                }
            }
            else if (component.Kind == ComponentKind.Process)
            {
                var dto = new ProcessIdentityDto
                {
                    ProcessId = component.ProcessId,
                    ProcessName = name,
                    ExecutablePath = path,
                    Publisher = publisher,
                    SignerName = signer,
                    HasVisibleWindow = component.HasVisibleWindow,
                    SessionId = component.SessionId,
                    ServiceAssociation = component.HostedServiceName ?? string.Empty,
                    ParentProcessId = component.ParentProcessId,
                    ChildProcessIds = new List<int>()
                };
                if (_safetyKernel.EvaluateProcessKill(
                        dto,
                        isGamingActive: false,
                        isEditingActive: false,
                        out string ruleCode,
                        out string skReason) == SafetyVerdict.Deny)
                {
                    return new ProtectionDecision(true, ProtectionCategory.CriticalInfrastructure,
                        $"SafetyKernel ({ruleCode}): {skReason}");
                }
            }

            // 6. Role-based Security, Audio/Voice, Hardware Driver, OEM, Remote Access, and Protected App policies
            var appMatch = component.Kind == ComponentKind.Service
                ? _protectedAppPolicy.EvaluateService(serviceName, component.DisplayName, path, publisher)
                : _protectedAppPolicy.EvaluateProcessIdentity(name, path, publisher, component.IsSignatureValid);

            if (appMatch.IsProtected)
            {
                ProtectionCategory cat = appMatch.Category switch
                {
                    ProtectedAppCategory.PeripheralHardware => ProtectionCategory.HardwareDriver,
                    ProtectedAppCategory.LaptopOem => ProtectionCategory.OemDeviceManagement,
                    ProtectedAppCategory.StreamingBroadcast => ProtectionCategory.AudioVoice,
                    ProtectedAppCategory.RemoteAccess => ProtectionCategory.CriticalInfrastructure,
                    _ => ProtectionCategory.CriticalInfrastructure
                };
                return new ProtectionDecision(true, cat, appMatch.Reason);
            }

            if (IsRoleSecurityComponent(name, serviceName, path, publisher, product))
            {
                return new ProtectionDecision(true, ProtectionCategory.SecurityInfrastructure,
                    $"Protected endpoint security / antivirus / firewall infrastructure ('{name}').");
            }

            if (IsRoleAudioVoiceComponent(name, serviceName, path, publisher, product))
            {
                return new ProtectionDecision(true, ProtectionCategory.AudioVoice,
                    $"Protected audio / voice communication / DSP component ('{name}').");
            }

            if (IsRoleDriverOrGpuOrOemInfrastructure(name, serviceName, path, publisher, product))
            {
                return new ProtectionDecision(true, ProtectionCategory.HardwareDriver,
                    $"Protected hardware driver / GPU / firmware utility role ('{name}').");
            }

            // 7. Fail-closed on Unknown or Uncertain identity (missing path or completely unidentifiable publisher/signature)
            if (string.IsNullOrWhiteSpace(path) ||
                (string.IsNullOrWhiteSpace(publisher) && string.IsNullOrWhiteSpace(signer) && string.IsNullOrWhiteSpace(product)))
            {
                return new ProtectionDecision(true, ProtectionCategory.UnknownOrUncertain,
                    $"Unknown or unverified component identity for '{name}' — protected by fail-closed policy.");
            }

            return new ProtectionDecision(false, ProtectionCategory.ActiveApplication, "Verified third-party user-mode component.");
        }

        private static bool IsSelfHostToken(string val) =>
            !string.IsNullOrWhiteSpace(val) &&
            (val.Contains("ErrorOptimizer", StringComparison.OrdinalIgnoreCase) ||
             val.Contains("BiosOptimizer", StringComparison.OrdinalIgnoreCase));

        private static bool IsWindowsSystemPath(string path, string winDir)
        {
            if (string.IsNullOrWhiteSpace(winDir)) return false;
            string normWin = winDir.TrimEnd('\\') + "\\";
            return path.StartsWith(normWin, StringComparison.OrdinalIgnoreCase) ||
                   path.Contains(@"\WindowsApps\Microsoft.", StringComparison.OrdinalIgnoreCase) ||
                   path.Contains(@"\Windows Defender", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsMicrosoftPublisher(string? val) =>
            !string.IsNullOrWhiteSpace(val) &&
            (val.Contains("Microsoft Corporation", StringComparison.OrdinalIgnoreCase) ||
             val.Contains("Microsoft Windows", StringComparison.OrdinalIgnoreCase));

        private static bool MatchesDetectedGpuVendor(
            DeviceHardwareFacts hw,
            params string[] metadata)
        {
            if (hw.GpuVendors.Count == 0 && hw.GpuNames.Count == 0)
                return false;

            var vendorTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in hw.GpuVendors.Concat(hw.GpuNames))
            {
                if (v.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase))
                {
                    vendorTokens.Add("nvidia");
                    vendorTokens.Add("nvdisplay");
                    vendorTokens.Add("nvcontainer");
                }
                if (v.Contains("AMD", StringComparison.OrdinalIgnoreCase) || v.Contains("Radeon", StringComparison.OrdinalIgnoreCase))
                {
                    vendorTokens.Add("advanced micro devices");
                    vendorTokens.Add("radeon");
                    vendorTokens.Add("amdrsserv");
                    vendorTokens.Add("amdow");
                }
                if (v.Contains("Intel", StringComparison.OrdinalIgnoreCase))
                {
                    vendorTokens.Add("igfx");
                    vendorTokens.Add("intel graphics");
                    vendorTokens.Add("arc control");
                }
            }

            if (vendorTokens.Count == 0) return false;
            string joined = string.Join(" ", metadata);
            return vendorTokens.Any(tok => joined.Contains(tok, StringComparison.OrdinalIgnoreCase));
        }

        private static bool MatchesDetectedOemVendor(DeviceHardwareFacts hw, params string[] metadata)
        {
            string mfg = hw.SystemManufacturer?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(mfg) ||
                mfg.Contains("System manufacturer", StringComparison.OrdinalIgnoreCase) ||
                mfg.Contains("Default string", StringComparison.OrdinalIgnoreCase) ||
                mfg.Contains("To be filled", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            // Extract significant manufacturer words (>2 chars, skipping Inc/Corp/Co/Ltd)
            var tokens = mfg.Split(new[] { ' ', ',', '.', '-', '_' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(t => t.Length >= 2 &&
                            !t.Equals("Inc", StringComparison.OrdinalIgnoreCase) &&
                            !t.Equals("Corp", StringComparison.OrdinalIgnoreCase) &&
                            !t.Equals("Corporation", StringComparison.OrdinalIgnoreCase) &&
                            !t.Equals("Ltd", StringComparison.OrdinalIgnoreCase) &&
                            !t.Equals("Co", StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (mfg.Contains("Micro-Star", StringComparison.OrdinalIgnoreCase))
            {
                tokens.Add("msi");
                tokens.Add("micro-star");
            }
            if (mfg.Contains("ASUSTeK", StringComparison.OrdinalIgnoreCase)) tokens.Add("asus");
            if (mfg.Contains("Hewlett", StringComparison.OrdinalIgnoreCase))
            {
                tokens.Add("hp");
                tokens.Add("hewlett-packard");
            }

            if (tokens.Count == 0) return false;
            string joined = string.Join(" ", metadata);
            foreach (var tok in tokens)
            {
                if (tok.Equals("HP", StringComparison.OrdinalIgnoreCase) ||
                    tok.Equals("MSI", StringComparison.OrdinalIgnoreCase) ||
                    tok.Length >= 3)
                {
                    if (ContainsWord(joined, tok))
                        return true;
                }
            }

            return false;
        }

        private static bool ContainsWord(string text, string word)
        {
            int idx = 0;
            while ((idx = text.IndexOf(word, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                bool leftOk = idx == 0 || !char.IsLetterOrDigit(text[idx - 1]);
                int end = idx + word.Length;
                bool rightOk = end >= text.Length || !char.IsLetterOrDigit(text[end]);
                if (leftOk && rightOk) return true;
                idx = end;
            }
            return false;
        }

        private static bool IsRoleSecurityComponent(params string[] fields)
        {
            string joined = string.Join(" ", fields);
            string[] tokens =
            {
                "antivirus", "antimalware", "endpoint protection", "firewall", "crowdstrike",
                "sentinelone", "malwarebytes", "bitdefender", "kaspersky", "eset", "sophos",
                "defender", "securityhealth", "msmpeng", "nissrv", "vanguard", "easyanticheat", "battleye",
                "wireguard", "openvpn", "tailscale", "zerotier", "warp-svc", "cloudflare",
                "vmware", "virtualbox", "vboxsvc", "docker", "vmmem", "wsl"
            };
            return tokens.Any(t => joined.Contains(t, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsRoleAudioVoiceComponent(params string[] fields)
        {
            string joined = string.Join(" ", fields);
            string[] tokens =
            {
                "realtek audio", "nahimic", "dolby", "spatial audio", "voicemod",
                "teamspeak", "discord", "audiodg", "audio engine", "asio"
            };
            return tokens.Any(t => joined.Contains(t, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsRoleDriverOrGpuOrOemInfrastructure(params string[] fields)
        {
            string joined = string.Join(" ", fields);
            string[] tokens =
            {
                "display driver", "graphics driver", "driverstore", "chipset",
                "nvcontainer", "nvdisplay", "amdrsserv", "igfxem", "igfxcuiservice",
                "hotkey", "thermal", "power manager", "firmware service", "synaptics", "elan"
            };
            return tokens.Any(t => joined.Contains(t, StringComparison.OrdinalIgnoreCase));
        }
    }
}
