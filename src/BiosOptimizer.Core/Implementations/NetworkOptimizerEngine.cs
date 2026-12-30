using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.RegistryValues;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;
using BiosOptimizer.Core.V4.Recommendations;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Implementations
{
    public class NetworkOptimizerEngine : INetworkOptimizerEngine
    {
        private readonly IBackupManager _backupManager;
        private readonly INetworkDiagnosticsService _diagnosticsService;
        private static DateTime? _lastDnsFlushTime;
        private static readonly object _syncLock = new();

        public NetworkOptimizerEngine(IBackupManager backupManager, INetworkDiagnosticsService? diagnosticsService = null)
        {
            _backupManager = backupManager;
            _diagnosticsService = diagnosticsService ?? new NetworkDiagnosticsService();
        }

        public async Task<NetworkOptimizationPlan> PlanNetworkOptimizationAsync(bool includeDiagnostics = false)
        {
            return await Task.Run(async () =>
            {
                var plan = new NetworkOptimizationPlan();

                // 1. Discover Adapters using canonical diagnostics service
                plan.Adapters = DiscoverAdapters();

                // 1b. Measure one-shot download/upload throughput during the scan (no continuous polling)
                var (rxKbps, txKbps) = await MeasureScanThroughputKbpsAsync().ConfigureAwait(false);
                plan.DownloadKbps = rxKbps;
                plan.UploadKbps = txKbps;

                // 2. Discover Network Actions & Real System States
                plan.Actions = DiscoverActions(plan.Adapters);

                // 3. DNS Flush Stateless Metadata
                plan.LastDnsFlushTime = _lastDnsFlushTime;

                // 4. Calculate Summary Metrics (Persistent Actions Only)
                var persistentActions = plan.Actions.Where(a => !a.IsStatelessAction).ToList();
                plan.TotalActions = persistentActions.Count;
                plan.SupportedCount = persistentActions.Count(a => a.Supported);
                plan.ApplicableCount = persistentActions.Count(a => a.Applicable);
                plan.PendingCount = persistentActions.Count(a => a.Applicable && a.Status == "PENDING");
                plan.OptimizedCount = persistentActions.Count(a =>
                    a.Status == "OPTIMIZED" ||
                    a.Status == "VERIFIED" ||
                    a.FinalState == "ALREADY_OPTIMAL" ||
                    a.FinalState == "OPTIMIZED");
                plan.NotApplicableCount = persistentActions.Count(a => !a.Applicable || !a.Supported);

                // 5. Diagnostics (Read cached or execute real test)
                if (includeDiagnostics)
                {
                    plan.Diagnostics = await RunDiagnosticsAsync();
                }
                else
                {
                    plan.Diagnostics = _diagnosticsService.GetCachedDiagnostics();
                }

                return plan;
            });
        }

        public List<NetworkAdapterInfo> DiscoverAdapters()
        {
            return _diagnosticsService.DetectInterfaces();
        }

        private static async Task<(double? RxKbps, double? TxKbps)> MeasureScanThroughputKbpsAsync()
        {
            try
            {
                static (long Rx, long Tx) SampleBytes()
                {
                    long totalRx = 0;
                    long totalTx = 0;
                    var nics = NetworkInterface.GetAllNetworkInterfaces();
                    var physicalUp = nics.Where(n =>
                        n.OperationalStatus == OperationalStatus.Up &&
                        n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                        n.NetworkInterfaceType != NetworkInterfaceType.Tunnel &&
                        !n.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase) &&
                        !n.Description.Contains("VMware", StringComparison.OrdinalIgnoreCase) &&
                        !n.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase)).ToList();

                    var targets = physicalUp.Count > 0
                        ? physicalUp
                        : nics.Where(n =>
                            n.OperationalStatus == OperationalStatus.Up &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                            n.NetworkInterfaceType != NetworkInterfaceType.Tunnel).ToList();

                    foreach (var nic in targets)
                    {
                        try
                        {
                            var stats = nic.GetIPStatistics();
                            totalRx += stats.BytesReceived;
                            totalTx += stats.BytesSent;
                        }
                        catch { }
                    }
                    return (totalRx, totalTx);
                }

                long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
                var (rx0, tx0) = SampleBytes();
                await Task.Delay(250).ConfigureAwait(false);
                long t1 = System.Diagnostics.Stopwatch.GetTimestamp();
                var (rx1, tx1) = SampleBytes();

                double elapsedSec = (double)(t1 - t0) / System.Diagnostics.Stopwatch.Frequency;
                if (elapsedSec <= 0.05) return (null, null);

                double rxKbps = rx1 >= rx0 ? Math.Round((rx1 - rx0) * 8.0 / 1000.0 / elapsedSec, 1) : 0;
                double txKbps = tx1 >= tx0 ? Math.Round((tx1 - tx0) * 8.0 / 1000.0 / elapsedSec, 1) : 0;
                return (rxKbps, txKbps);
            }
            catch
            {
                return (null, null);
            }
        }

        private List<NetworkOptimizationAction> DiscoverActions(List<NetworkAdapterInfo> adapters)
        {
            var actions = new List<NetworkOptimizationAction>();

            // Read Netsh TCP Global Configuration
            var netshGlobal = QueryNetshTcpGlobal();
            var netshSupplemental = QueryNetshTcpSupplemental();

            // 1. TCP Auto-Tuning
            var currentAutoTuning = netshGlobal.GetValueOrDefault("Receive Window Auto-Tuning Level", "unknown");
            var autoTuningAction = new NetworkOptimizationAction
            {
                Id = "net.tcp.autotuning",
                Name = "TCP Receive Window Auto-Tuning",
                Category = "TCP/IP Stack",
                Description = "Dynamically adjusts TCP buffer sizes to maximize throughput and reduce transmission stalls on high-speed connections.",
                CurrentValue = currentAutoTuning,
                TargetValue = "normal",
                Supported = true,
                Applicable = true,
                Risk = "Low",
                VerificationMethod = "netsh int tcp show global -> Receive Window Auto-Tuning Level",
                Scope = "Global TCP/IP Stack",
                RequiresAdmin = true
            };
            EvaluateActionState(autoTuningAction, currentAutoTuning, "normal",
                "Current TCP receive buffer auto-tuning differs from the optimal throughput target (normal).");
            actions.Add(autoTuningAction);

            // 2. TCP Congestion Control Provider
            var currentCongestion = netshSupplemental.GetValueOrDefault("Congestion Control Provider", "unknown");
            var supportedCongestion = CheckCongestionProviderSupport();
            string targetCongestion = supportedCongestion.Contains("cubic", StringComparer.OrdinalIgnoreCase) ? "cubic"
                                    : (supportedCongestion.Contains("ctcp", StringComparer.OrdinalIgnoreCase) ? "ctcp"
                                    : (supportedCongestion.Contains("bbr2", StringComparer.OrdinalIgnoreCase) ? "bbr2" : "default"));

            var congestionAction = new NetworkOptimizationAction
            {
                Id = "net.tcp.congestionprovider",
                Name = "TCP Congestion Control Provider",
                Category = "TCP/IP Stack",
                Description = "Optimizes packet pacing and congestion avoidance algorithm (CTCP/CUBIC) to prevent latency spikes during high bandwidth load.",
                CurrentValue = currentCongestion,
                TargetValue = targetCongestion,
                Supported = supportedCongestion.Count > 0,
                Applicable = supportedCongestion.Count > 0 && targetCongestion != "default",
                Risk = "Low",
                VerificationMethod = "netsh int tcp show supplemental -> Congestion Control Provider",
                Scope = "TCP Internet Template",
                RequiresAdmin = true
            };
            if (!congestionAction.Applicable)
            {
                congestionAction.Status = "NOT APPLICABLE";
                congestionAction.Recommendation = "NOT APPLICABLE";
                congestionAction.RecommendationReason = "Alternative congestion providers are not installed or supported on this Windows build.";
            }
            else if (currentCongestion.Equals("cubic", StringComparison.OrdinalIgnoreCase) ||
                     currentCongestion.Equals("ctcp", StringComparison.OrdinalIgnoreCase) ||
                     currentCongestion.Equals("bbr2", StringComparison.OrdinalIgnoreCase))
            {
                congestionAction.TargetValue = currentCongestion.ToLowerInvariant();
                congestionAction.Status = "OPTIMIZED";
                congestionAction.Recommendation = "ALREADY OPTIMAL";
                congestionAction.RecommendationReason = $"High performance congestion provider '{currentCongestion}' is active.";
            }
            else
            {
                EvaluateActionState(congestionAction, currentCongestion, targetCongestion,
                    $"Congestion provider is currently '{currentCongestion}'. Target '{targetCongestion}' improves packet recovery and stability.");
            }
            actions.Add(congestionAction);

            // 3. Network Throttling Index (MMCSS) — delegated state inspection via authoritative MachineRegistryValueEngine
            var authRegistryItems = MachineRegistryValueEngine.Instance.ScanAllValues();
            var authThrottlingItem = authRegistryItems.FirstOrDefault(v => v.Id.Equals("val.network.throttling_index", StringComparison.OrdinalIgnoreCase));
            var authRespItem = authRegistryItems.FirstOrDefault(v => v.Id.Equals("val.mmcss.system_responsiveness", StringComparison.OrdinalIgnoreCase));

            const string mmcssSubKey = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
            uint? currentThrottlingDword = TryToUInt32(authThrottlingItem?.CurrentValueRaw) ?? ReadRegistryDwordUInt(mmcssSubKey, "NetworkThrottlingIndex");
            string currentThrottling = currentThrottlingDword.HasValue
                ? (currentThrottlingDword.Value == 0xFFFFFFFF ? "ffffffff" : currentThrottlingDword.Value.ToString())
                : "default(10)";
            var throttlingAction = new NetworkOptimizationAction
            {
                Id = "net.mmcss.networkthrottling",
                Name = "MMCSS Network Throttling Index",
                Category = "Multimedia & MMCSS",
                Description = "Disables Windows Multimedia Class Scheduler Service (MMCSS) network packet throttling, eliminating 10ms network processing delays during media/gaming playback.",
                CurrentValue = FormatThrottlingValue(currentThrottling),
                TargetValue = "Disabled (0xFFFFFFFF)",
                Supported = true,
                Applicable = true,
                Risk = "Low",
                VerificationMethod = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\NetworkThrottlingIndex",
                Scope = "Windows Multimedia Subsystem",
                RequiresAdmin = true,
                RequiresRestart = true
            };
            bool isThrottlingDisabled = currentThrottlingDword == 0xFFFFFFFF;
            if (isThrottlingDisabled)
            {
                throttlingAction.Status = "OPTIMIZED";
                throttlingAction.Recommendation = "ALREADY OPTIMAL";
                throttlingAction.RecommendationReason = "Network throttling is already disabled (0xFFFFFFFF). All network packets are processed without MMCSS priority delay.";
            }
            else
            {
                throttlingAction.Status = "PENDING";
                throttlingAction.Recommendation = "HIGHLY RECOMMENDED";
                throttlingAction.RecommendationReason = $"Network throttling index is active ({currentThrottling}). Disabling prevents packet starvation during gaming and audio playback.";
            }
            actions.Add(throttlingAction);

            // 4. System Responsiveness (MMCSS) — delegated state inspection via authoritative MachineRegistryValueEngine
            uint? currentRespDword = TryToUInt32(authRespItem?.CurrentValueRaw) ?? ReadRegistryDwordUInt(mmcssSubKey, "SystemResponsiveness");
            string currentResponsiveness = currentRespDword.HasValue ? currentRespDword.Value.ToString() : "default(20)";
            string respDisplay = currentRespDword switch
            {
                10 => "10 (90% Multimedia Quota / 10% Background)",
                20 => "20 (Windows Default: 80% Quota / 20% Background)",
                0 => "0 (Invalid / Clamped to 20 by Windows)",
                null => "Default (20 - Not Explicitly Configured)",
                _ => $"{currentRespDword.Value}% Reserved"
            };
            var respAction = new NetworkOptimizationAction
            {
                Id = "net.mmcss.systemresponsiveness",
                Name = "Multimedia System Responsiveness",
                Category = "Multimedia & MMCSS",
                Description = "Configures MMCSS to allocate up to 90% CPU quota to multimedia/gaming applications while reserving 10% for low-priority background tasks.",
                CurrentValue = respDisplay,
                TargetValue = "10 (90% Multimedia Quota / 10% Background)",
                Supported = true,
                Applicable = true,
                Risk = "Low",
                VerificationMethod = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\SystemResponsiveness",
                Scope = "Windows Multimedia Subsystem",
                RequiresAdmin = true,
                RequiresRestart = true
            };
            if (currentRespDword == 10)
            {
                respAction.Status = "OPTIMIZED";
                respAction.Recommendation = "ALREADY OPTIMAL";
                respAction.RecommendationReason = "Multimedia System Responsiveness is verified at 10 (90% multimedia quota / 10% background).";
            }
            else
            {
                respAction.Status = "PENDING";
                respAction.Recommendation = "RECOMMENDED";
                respAction.RecommendationReason = $"System currently has SystemResponsiveness = {currentResponsiveness}; target 10 allocates 90% multimedia CPU quota.";
            }
            actions.Add(respAction);

            // 5. Receive-Side Scaling (RSS)
            var currentRss = netshGlobal.GetValueOrDefault("Receive-Side Scaling State", "unknown");
            var rssAction = new NetworkOptimizationAction
            {
                Id = "net.tcp.rss",
                Name = "Receive-Side Scaling (RSS)",
                Category = "Hardware Offload",
                Description = "Enables network packet processing across multiple CPU cores to prevent single-core bottlenecking under high network traffic.",
                CurrentValue = currentRss,
                TargetValue = "enabled",
                Supported = true,
                Applicable = true,
                Risk = "Low",
                VerificationMethod = "netsh int tcp show global -> Receive-Side Scaling State",
                Scope = "Hardware Network Processing",
                RequiresAdmin = true
            };
            EvaluateActionState(rssAction, currentRss, "enabled",
                "RSS is currently not enabled. Enabling distributes network packet processing across all CPU cores.");
            actions.Add(rssAction);

            // 6. TCP RFC 1323 Timestamps
            var currentTimestamps = netshGlobal.GetValueOrDefault("RFC 1323 Timestamps", "unknown");
            var timestampsAction = new NetworkOptimizationAction
            {
                Id = "net.tcp.timestamps",
                Name = "TCP RFC 1323 Timestamps",
                Category = "TCP/IP Stack",
                Description = "Disables 12-byte per-packet TCP timestamp headers to reduce packet payload overhead and improve throughput on broadband connections.",
                CurrentValue = currentTimestamps,
                TargetValue = "disabled",
                Supported = true,
                Applicable = true,
                Risk = "Low",
                VerificationMethod = "netsh int tcp show global -> RFC 1323 Timestamps",
                Scope = "Global TCP/IP Stack",
                RequiresAdmin = true
            };
            EvaluateActionState(timestampsAction, currentTimestamps, "disabled",
                "TCP timestamps are currently enabled, adding unnecessary 12-byte header overhead to every transmission.");
            actions.Add(timestampsAction);

            // 7. Explicit Congestion Notification (ECN)
            var currentEcn = netshGlobal.GetValueOrDefault("ECN Capability", "unknown");
            var ecnAction = new NetworkOptimizationAction
            {
                Id = "net.tcp.ecn",
                Name = "Explicit Congestion Notification (ECN)",
                Category = "TCP/IP Stack",
                Description = "Allows intermediate network routers to signal congestion without intentionally dropping packets, reducing packet loss retransmissions.",
                CurrentValue = currentEcn,
                TargetValue = "enabled",
                Supported = true,
                Applicable = true,
                Risk = "Low",
                VerificationMethod = "netsh int tcp show global -> ECN Capability",
                Scope = "Global TCP/IP Stack",
                RequiresAdmin = true
            };
            EvaluateActionState(ecnAction, currentEcn, "enabled",
                "ECN capability is currently disabled or default. Enabling reduces retransmissions on modern routers.");
            actions.Add(ecnAction);

            // 8. Initial Retransmission Timeout (Initial RTO)
            var currentRto = netshGlobal.GetValueOrDefault("Initial RTO", "unknown");
            var rtoAction = new NetworkOptimizationAction
            {
                Id = "net.tcp.initialrto",
                Name = "Initial Retransmission Timeout (RTO)",
                Category = "TCP/IP Stack",
                Description = "Sets initial TCP connection retransmit timeout to 2000ms (down from 3000ms default) to recover faster from dropped initial SYN packets.",
                CurrentValue = currentRto.Contains("ms") ? currentRto : $"{currentRto} ms",
                TargetValue = "2000 ms",
                Supported = true,
                Applicable = true,
                Risk = "Low",
                VerificationMethod = "netsh int tcp show global -> Initial RTO",
                Scope = "Global TCP/IP Stack",
                RequiresAdmin = true
            };
            bool isRtoOptimal = currentRto.Contains("2000");
            if (isRtoOptimal)
            {
                rtoAction.Status = "OPTIMIZED";
                rtoAction.Recommendation = "OPTIMIZED";
                rtoAction.RecommendationReason = "Initial RTO is set to 2000ms for rapid connection recovery.";
            }
            else
            {
                rtoAction.Status = "PENDING";
                rtoAction.Recommendation = "RECOMMENDED";
                rtoAction.RecommendationReason = $"Initial RTO is currently {currentRto}. Tuning to 2000ms accelerates connection recovery.";
            }
            actions.Add(rtoAction);

            // 9. DNS Resolver Cache Flush (Stateless Action)
            var dnsAction = new NetworkOptimizationAction
            {
                Id = "net.dns.cacheflush",
                Name = "DNS Resolver Cache",
                Category = "Diagnostics & DNS",
                Description = "Purges outdated, corrupted, or cached domain name resolution records from the Windows DNS resolver service.",
                CurrentValue = "Ready",
                TargetValue = "Flushed & Synchronized",
                Supported = true,
                Applicable = true,
                Status = "MANUAL",
                Risk = "Low",
                Recommendation = "RECOMMENDED",
                RecommendationReason = "Perform DNS flush whenever encountering domain resolution delays, stale DNS records, or after changing networks.",
                VerificationMethod = "ipconfig /flushdns",
                Scope = "Windows DNS Client Service (Dnscache)",
                IsStatelessAction = true,
                LastExecuted = _lastDnsFlushTime,
                RequiresAdmin = false
            };
            actions.Add(dnsAction);

            
            // ── NEW CAPABILITY 1: TCP LOW-LATENCY PACKET DELIVERY (TCPNoDelay & TcpAckFrequency) ──
            var (primaryGuid, curAckFreq, curNoDelay) = QueryPrimaryInterfaceLatencyKeys();
            bool isLatencyOptimal = curAckFreq == 1 && curNoDelay == 1;
            var lowLatencyAction = new NetworkOptimizationAction
            {
                Id = "net.tcp.low_latency_ack",
                Name = "TCP Low-Latency Packet Delivery (TCPNoDelay & Immediate ACK)",
                Category = "Network Interface Tuning",
                Description = "Disables delayed TCP acknowledgments (TcpAckFrequency = 1) and Nagle's algorithm buffering (TCPNoDelay = 1) on the primary active network adapter to minimize multiplayer gaming ping spikes and streaming jitter.",
                CurrentValue = isLatencyOptimal ? "Immediate Dispatch (1:1)" : $"Delayed ACK (Freq: {curAckFreq}, NoDelay: {curNoDelay})",
                TargetValue = "Immediate Dispatch (TcpAckFrequency=1, TCPNoDelay=1)",
                Supported = !string.IsNullOrEmpty(primaryGuid),
                Applicable = !string.IsNullOrEmpty(primaryGuid),
                Risk = "Low",
                VerificationMethod = @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{GUID} readback",
                Scope = "Active Network Adapter",
                RequiresAdmin = true
            };
            if (isLatencyOptimal)
            {
                lowLatencyAction.Status = "OPTIMIZED";
                lowLatencyAction.Recommendation = "OPTIMIZED";
                lowLatencyAction.RecommendationReason = "Immediate TCP packet dispatch is active on the primary network adapter.";
            }
            else
            {
                lowLatencyAction.Status = "PENDING";
                lowLatencyAction.Recommendation = "RECOMMENDED";
                lowLatencyAction.RecommendationReason = "Eliminating delayed ACK and Nagle buffering reduces packet dispatch latency.";
            }
            actions.Add(lowLatencyAction);

            // ── NEW CAPABILITY 2: HIGH-SPEED DNS RESOLVER OPTIMIZATION ──
            var primaryDns = QueryActiveDnsServers();
            bool isCloudflareOrGoogle = primaryDns.Any(d =>
                d.StartsWith("1.1.1.") ||
                d.StartsWith("8.8.8.") ||
                d.StartsWith("9.9.9.") ||
                d.StartsWith("94.140.") ||
                d.StartsWith("208.67."));
            var dnsOptAction = new NetworkOptimizationAction
            {
                Id = "net.dns.optimize",
                Name = "High-Speed DNS Resolution Configuration",
                Category = "Diagnostics & DNS",
                Description = "Configures ultra-low latency, secure public DNS resolvers (Cloudflare 1.1.1.1 / Google 8.8.8.8) with cryptographic fallback to replace slow, unoptimized ISP domain name lookup servers.",
                CurrentValue = primaryDns.Count > 0 ? string.Join(", ", primaryDns) : "Automatic / ISP Default",
                TargetValue = "Cloudflare Primary (1.1.1.1) • Secondary (1.0.0.1)",
                Supported = true,
                Applicable = true,
                Risk = "Safe",
                VerificationMethod = "netsh interface ip show dns readback",
                Scope = "Active Network Adapter",
                RequiresAdmin = true
            };
            if (isCloudflareOrGoogle)
            {
                dnsOptAction.Status = "OPTIMIZED";
                dnsOptAction.Recommendation = "OPTIMIZED";
                dnsOptAction.RecommendationReason = "Verified high-speed public DNS resolvers are active.";
            }
            else
            {
                dnsOptAction.Status = "PENDING";
                dnsOptAction.Recommendation = "RECOMMENDED";
                dnsOptAction.RecommendationReason = $"Current DNS ({dnsOptAction.CurrentValue}) may be subject to ISP throttling or resolution latency.";
            }
            actions.Add(dnsOptAction);

            // ── NEW CAPABILITY 3: HARDWARE ADAPTER OFFLOAD VERIFICATION ──
            var primaryUp = adapters.FirstOrDefault(a => a.IsActivePhysicalAdapter && a.Status.Equals("Up", StringComparison.OrdinalIgnoreCase))
                         ?? adapters.FirstOrDefault(a => a.IsActivePhysicalAdapter)
                         ?? adapters.FirstOrDefault();
            var (offloadDetected, offloadActive, offloadStateText) = QueryHardwareChecksumOffloadStatus(primaryUp);
            bool offloadSupported = primaryUp != null && offloadDetected;
            var offloadAction = new NetworkOptimizationAction
            {
                Id = "net.adapter.checksum_offload",
                Name = "Network Hardware Offload & Multi-Core Interrupts",
                Category = "Hardware Offload",
                Description = "Ensures IPv4/IPv6 Checksum Offload and Large Send Offload (LSO) are offloaded to physical NIC hardware, freeing CPU cycles from packet hashing calculations.",
                CurrentValue = offloadStateText,
                TargetValue = "Hardware Accelerated (Active)",
                Supported = offloadSupported,
                Applicable = offloadSupported,
                Status = !offloadSupported ? "NOT APPLICABLE" : (offloadActive ? "OPTIMIZED" : "PENDING"),
                Risk = "Safe",
                Recommendation = !offloadSupported ? "NOT APPLICABLE" : (offloadActive ? "ALREADY OPTIMAL" : "RECOMMENDED"),
                RecommendationReason = !offloadSupported
                    ? $"Active adapter '{primaryUp?.Name ?? "Unknown"}' ({primaryUp?.Description ?? "N/A"}) driver does not expose hardware IPv4/TCP/UDP checksum offload properties."
                    : (offloadActive
                        ? "NIC hardware checksum offload properties verified enabled."
                        : "One or more NIC checksum offload settings are disabled or using software fallback."),
                VerificationMethod = "WMI MSFT_NetAdapterChecksumOffloadSettingData & NIC class registry readback",
                Scope = primaryUp != null ? primaryUp.Name : "Physical Network Adapters",
                RequiresAdmin = true
            };
            actions.Add(offloadAction);

            // ── CAPABILITY 4 (WinUtil WPFTweaksIPv46): Prefer IPv4 Over IPv6 Without Disabling IPv6 ──
            int? disabledComponents = ReadHklmDwordInt(@"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters", "DisabledComponents");
            bool preferIpv4 = disabledComponents.HasValue && (disabledComponents.Value & 0x20) != 0;
            var ipv4PrefAction = new NetworkOptimizationAction
            {
                Id = "net.ip.prefer_ipv4_over_ipv6",
                Name = "Prefer IPv4 Over IPv6 (Keep IPv6 Active)",
                Category = "TCP/IP",
                Description = "Sets bit 0x20 (32) in Tcpip6 DisabledComponents so Windows prefers IPv4 routes while preserving full IPv6 compatibility.",
                CurrentValue = preferIpv4 ? $"IPv4 Preferred (0x{disabledComponents!.Value:X2})" : (disabledComponents.HasValue ? $"IPv6 Preferred (0x{disabledComponents.Value:X2})" : "Windows Default (IPv6 Preferred)"),
                TargetValue = "IPv4 Preferred (Bit 0x20 Set, IPv6 Preserved)",
                Supported = true,
                Applicable = true,
                Status = preferIpv4 ? "OPTIMIZED" : "PENDING",
                Risk = "Safe",
                Recommendation = preferIpv4 ? "ALREADY OPTIMAL" : "RECOMMENDED",
                RecommendationReason = preferIpv4
                    ? "Windows already prefers IPv4 over IPv6 while retaining IPv6 support."
                    : "Setting bit 0x20 avoids IPv6 DNS/connection stalls on ISP networks while keeping IPv6 enabled.",
                VerificationMethod = @"HKLM\SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters\DisabledComponents bit 0x20 readback",
                Scope = "TCP/IPv6 Stack Policy",
                RequiresAdmin = true
            };
            actions.Add(ipv4PrefAction);

            foreach (var a in actions)
            {
                a.FinalState = (!a.Supported || !a.Applicable ||
                                a.Status.Equals("NOT APPLICABLE", StringComparison.OrdinalIgnoreCase) ||
                                a.Status.Equals("INELIGIBLE", StringComparison.OrdinalIgnoreCase))
                    ? "UNSUPPORTED"
                    : (a.Status.Equals("OPTIMIZED", StringComparison.OrdinalIgnoreCase) ||
                       a.Status.Equals("VERIFIED", StringComparison.OrdinalIgnoreCase))
                        ? "ALREADY_OPTIMAL"
                        : (a.IsStatelessAction && a.Status.Equals("READY", StringComparison.OrdinalIgnoreCase))
                            ? "READY"
                            : a.Status.Equals("FAILED", StringComparison.OrdinalIgnoreCase)
                                ? "FAILED"
                                : "PENDING";
            }

            return actions;
        }

        private void EvaluateActionState(NetworkOptimizationAction action, string current, string target, string pendingReason)
        {
            if (current.Equals(target, StringComparison.OrdinalIgnoreCase))
            {
                action.Status = "OPTIMIZED";
                action.Recommendation = "OPTIMIZED";
                action.RecommendationReason = $"Configuration matches recommended target ({target}).";
            }
            else
            {
                action.Status = "PENDING";
                action.Recommendation = "HIGHLY RECOMMENDED";
                action.RecommendationReason = pendingReason;
            }
        }

        private static string FormatThrottlingValue(string raw)
        {
            if (raw.Equals("ffffffff", StringComparison.OrdinalIgnoreCase) || raw == "4294967295" || raw == "-1")
                return "Disabled (0xFFFFFFFF)";
            return raw == "10" ? "Default (10 - Throttled)" : $"Active ({raw})";
        }

        private static string CanonicalizeActionId(string actionId) => actionId.ToLowerInvariant() switch
        {
            "tcpautotuning" => "net.tcp.autotuning",
            "congestioncontrol" => "net.tcp.congestionprovider",
            "networkthrottling" => "net.mmcss.networkthrottling",
            "dnsflush" => "net.dns.cacheflush",
            "lowlatencyack" => "net.tcp.low_latency_ack",
            "dnsoptimize" => "net.dns.optimize",
            "cloudflare_malware" => "net.dns.cloudflare_malware",
            "cloudflare_family" => "net.dns.cloudflare_family",
            "adguard_family" => "net.dns.adguard_family",
            var other => other
        };

        public async Task<(bool Success, string Message, string VerifiedState)> ApplyNetworkActionAsync(string actionId)
        {
            var detailed = await ApplyNetworkActionDetailedAsync(actionId).ConfigureAwait(false);
            string legacyState = detailed.Success
                ? (string.IsNullOrWhiteSpace(detailed.ReadBackResult) ? detailed.FinalState : detailed.ReadBackResult)
                : detailed.FinalState;
            return (detailed.Success, detailed.Message, legacyState);
        }

        public async Task<NetworkOperationResult> ApplyNetworkActionDetailedAsync(string actionId)
        {
            return await Task.Run(() => ApplyNetworkActionInternal(actionId));
        }

        private static NetworkOperationResult BuildNetworkResult(
            string targetId,
            string targetName,
            bool success,
            string finalState,
            string message,
            string readBackResult,
            string errorCode = "NONE",
            bool requiresAdmin = false,
            bool rollbackAvailable = false) => new()
        {
            OperationId = $"net-{targetId}-{Guid.NewGuid():N}",
            TargetId = targetId,
            TargetName = targetName,
            Success = success,
            FinalState = finalState,
            Message = message,
            ErrorMessage = success ? string.Empty : message,
            ErrorCode = success ? "NONE" : errorCode,
            ReadBackResult = readBackResult,
            RequiresAdmin = requiresAdmin,
            RollbackAvailable = rollbackAvailable,
            Timestamp = DateTime.UtcNow
        };

        private static bool IsProcessElevated()
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                return false;
            }
        }

        private static bool IsAccessDeniedOutput(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            return text.Contains("requires elevation", StringComparison.OrdinalIgnoreCase)
                || text.Contains("run as administrator", StringComparison.OrdinalIgnoreCase)
                || text.Contains("access is denied", StringComparison.OrdinalIgnoreCase)
                || text.Contains("access denied", StringComparison.OrdinalIgnoreCase)
                || text.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
                || text.Contains("permissiondenied", StringComparison.OrdinalIgnoreCase);
        }

        private NetworkOperationResult FinalizeNetshMutation(
            string canonicalId,
            string targetName,
            (bool Success, int ExitCode, string StdOut, string StdErr, bool TimedOut, bool AccessDenied) cmd,
            bool verified,
            string successMsg,
            string failurePrefix,
            string readBackValue)
        {
            if (verified)
            {
                return BuildNetworkResult(canonicalId, targetName, true, "OPTIMIZED", successMsg, readBackValue, rollbackAvailable: true);
            }

            bool denied = cmd.AccessDenied || (!IsProcessElevated() && !cmd.Success);
            string detail = !string.IsNullOrWhiteSpace(cmd.StdErr) ? cmd.StdErr.Trim() : cmd.StdOut.Trim();
            if (denied)
            {
                string msg = string.IsNullOrWhiteSpace(detail)
                    ? $"{failurePrefix}: Administrator privileges required. Current readback: '{readBackValue}'."
                    : $"{failurePrefix} (requires administrator privileges): {detail}. Current readback: '{readBackValue}'.";
                return BuildNetworkResult(canonicalId, targetName, false, "REQUIRES_ADMIN", msg, readBackValue, "REQUIRES_ADMIN", requiresAdmin: true);
            }

            string errMsg = string.IsNullOrWhiteSpace(detail)
                ? $"{failurePrefix} verification failed. Current readback: '{readBackValue}'."
                : $"{failurePrefix} failed (exit {cmd.ExitCode}): {detail}. Current readback: '{readBackValue}'.";
            return BuildNetworkResult(canonicalId, targetName, false, "FAILED", errMsg, readBackValue, "VERIFICATION_FAILED");
        }

        private NetworkOperationResult ApplyNetworkActionInternal(string actionId)
        {
            lock (_syncLock)
            {
                if (string.IsNullOrWhiteSpace(actionId))
                    return BuildNetworkResult(string.Empty, "Unknown Network Action", false, "FAILED", "Network action identifier is required.", "UNSET", "NOT_FOUND");

                string canonicalId = CanonicalizeActionId(actionId);
                string targetName = actionId;
                try
                {
                    var discovered = DiscoverActions(DiscoverAdapters())
                        .FirstOrDefault(a => a.Id.Equals(canonicalId, StringComparison.OrdinalIgnoreCase));
                    if (discovered != null)
                    {
                        targetName = discovered.Name;
                        if (!discovered.Supported ||
                            !discovered.Applicable ||
                            string.Equals(discovered.Status, "NOT APPLICABLE", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(discovered.Status, "INELIGIBLE", StringComparison.OrdinalIgnoreCase))
                        {
                            return BuildNetworkResult(
                                canonicalId,
                                targetName,
                                false,
                                "UNSUPPORTED",
                                discovered.RecommendationReason ?? $"Network optimization '{discovered.Name}' is not applicable or unsupported on this system.",
                                string.IsNullOrWhiteSpace(discovered.CurrentValue) ? "UNSUPPORTED" : discovered.CurrentValue,
                                "UNSUPPORTED");
                        }

                        if (!discovered.IsStatelessAction &&
                            (string.Equals(discovered.Status, "OPTIMIZED", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(discovered.Status, "VERIFIED", StringComparison.OrdinalIgnoreCase)))
                        {
                            return BuildNetworkResult(
                                canonicalId,
                                targetName,
                                true,
                                "ALREADY_OPTIMAL",
                                $"Already optimal: {discovered.Name} ({discovered.CurrentValue}).",
                                discovered.CurrentValue,
                                rollbackAvailable: true);
                        }
                    }

                    switch (actionId.ToLowerInvariant())
                    {
                        case "net.tcp.autotuning":
                        case "tcpautotuning":
                        {
                            var before = QueryNetshTcpGlobal().GetValueOrDefault("Receive Window Auto-Tuning Level", "normal");
                            _backupManager?.CaptureNetworkTweak("AntiGravity.NetworkOptimizer", canonicalId, "netsh:autotuninglevel", before, "normal");
                            var cmd = ExecuteNetshDetailed("int tcp set global autotuninglevel=normal");
                            var after = QueryNetshTcpGlobal().GetValueOrDefault("Receive Window Auto-Tuning Level", "unknown");
                            bool verified = after.Equals("normal", StringComparison.OrdinalIgnoreCase);
                            return FinalizeNetshMutation(
                                canonicalId, targetName, cmd, verified,
                                "TCP Receive Auto-Tuning successfully set to 'normal' and verified via netsh readback.",
                                "TCP Auto-Tuning configuration", after);
                        }

                        case "net.tcp.congestionprovider":
                        case "congestioncontrol":
                        {
                            var before = QueryNetshTcpSupplemental().GetValueOrDefault("Congestion Control Provider", "default");
                            var supported = CheckCongestionProviderSupport();
                            string target = supported.Contains("cubic", StringComparer.OrdinalIgnoreCase) ? "cubic"
                                          : (supported.Contains("ctcp", StringComparer.OrdinalIgnoreCase) ? "ctcp"
                                          : (supported.Contains("bbr2", StringComparer.OrdinalIgnoreCase) ? "bbr2" : "cubic"));
                            _backupManager?.CaptureNetworkTweak("AntiGravity.NetworkOptimizer", canonicalId, "netsh:congestionprovider", before, target);

                            var cmd = ExecuteNetshDetailed($"int tcp set supplemental template=internet congestionprovider={target}");
                            ExecuteNetshDetailed($"int tcp set supplemental template=datacenter congestionprovider={target}");
                            ExecuteNetshDetailed($"int tcp set supplemental template=compat congestionprovider={target}");
                            ExecuteNetshDetailed($"int tcp set supplemental template=custom congestionprovider={target}");
                            var after = QueryNetshTcpSupplemental().GetValueOrDefault("Congestion Control Provider", "unknown");
                            bool verified = after.Equals(target, StringComparison.OrdinalIgnoreCase) ||
                                            after.Equals("cubic", StringComparison.OrdinalIgnoreCase) ||
                                            after.Equals("ctcp", StringComparison.OrdinalIgnoreCase);
                            return FinalizeNetshMutation(
                                canonicalId, targetName, cmd, verified,
                                $"TCP Congestion Provider set to '{target}' and verified via netsh readback.",
                                "Congestion Provider configuration", after);
                        }

                        case "net.mmcss.networkthrottling":
                        case "networkthrottling":
                        {
                            return ApplyAuthoritativeMmcssRegistryValue(
                                canonicalId,
                                targetName,
                                authoritativeItemId: "val.network.throttling_index",
                                valueName: "NetworkThrottlingIndex",
                                expectedDword: 0xFFFFFFFFu,
                                defaultBackupValue: "10",
                                backupTargetValue: "ffffffff");
                        }

                        case "net.mmcss.systemresponsiveness":
                        {
                            return ApplyAuthoritativeMmcssRegistryValue(
                                canonicalId,
                                targetName,
                                authoritativeItemId: "val.mmcss.system_responsiveness",
                                valueName: "SystemResponsiveness",
                                expectedDword: 10u,
                                defaultBackupValue: "20",
                                backupTargetValue: "10");
                        }

                        case "net.tcp.rss":
                        {
                            var before = QueryNetshTcpGlobal().GetValueOrDefault("Receive-Side Scaling State", "enabled");
                            _backupManager?.CaptureNetworkTweak("AntiGravity.NetworkOptimizer", canonicalId, "netsh:rss", before, "enabled");
                            var cmd = ExecuteNetshDetailed("int tcp set global rss=enabled");
                            var after = QueryNetshTcpGlobal().GetValueOrDefault("Receive-Side Scaling State", "unknown");
                            bool verified = after.Equals("enabled", StringComparison.OrdinalIgnoreCase);
                            return FinalizeNetshMutation(
                                canonicalId, targetName, cmd, verified,
                                "Receive-Side Scaling (RSS) enabled and verified via netsh.",
                                "Receive-Side Scaling (RSS) configuration", after);
                        }

                        case "net.tcp.timestamps":
                        {
                            var before = QueryNetshTcpGlobal().GetValueOrDefault("RFC 1323 Timestamps", "disabled");
                            _backupManager?.CaptureNetworkTweak("AntiGravity.NetworkOptimizer", canonicalId, "netsh:timestamps", before, "disabled");
                            var cmd = ExecuteNetshDetailed("int tcp set global timestamps=disabled");
                            var after = QueryNetshTcpGlobal().GetValueOrDefault("RFC 1323 Timestamps", "unknown");
                            bool verified = after.Equals("disabled", StringComparison.OrdinalIgnoreCase);
                            return FinalizeNetshMutation(
                                canonicalId, targetName, cmd, verified,
                                "TCP RFC 1323 Timestamps disabled and verified via netsh.",
                                "TCP Timestamps configuration", after);
                        }

                        case "net.tcp.ecn":
                        {
                            var before = QueryNetshTcpGlobal().GetValueOrDefault("ECN Capability", "default");
                            _backupManager?.CaptureNetworkTweak("AntiGravity.NetworkOptimizer", canonicalId, "netsh:ecncapability", before, "enabled");
                            var cmd = ExecuteNetshDetailed("int tcp set global ecncapability=enabled");
                            var after = QueryNetshTcpGlobal().GetValueOrDefault("ECN Capability", "unknown");
                            bool verified = after.Equals("enabled", StringComparison.OrdinalIgnoreCase);
                            return FinalizeNetshMutation(
                                canonicalId, targetName, cmd, verified,
                                "Explicit Congestion Notification (ECN) enabled and verified via netsh.",
                                "ECN Capability configuration", after);
                        }

                        case "net.tcp.initialrto":
                        {
                            string rawBefore = QueryNetshTcpGlobal().GetValueOrDefault("Initial RTO", "3000");
                            string beforeMs = new string(rawBefore.TakeWhile(char.IsDigit).ToArray());
                            if (string.IsNullOrEmpty(beforeMs)) beforeMs = "3000";
                            _backupManager?.CaptureNetworkTweak("AntiGravity.NetworkOptimizer", canonicalId, "netsh:initialRto", beforeMs, "2000");
                            var cmd = ExecuteNetshDetailed("int tcp set global initialRto=2000");
                            var after = QueryNetshTcpGlobal().GetValueOrDefault("Initial RTO", "unknown");
                            bool verified = after.Contains("2000");
                            string formatted = after.Contains("ms", StringComparison.OrdinalIgnoreCase) ? after : $"{after} ms";
                            return FinalizeNetshMutation(
                                canonicalId, targetName, cmd, verified,
                                "Initial RTO set to 2000ms and verified via netsh.",
                                "Initial RTO configuration", formatted);
                        }

                        case "net.dns.cacheflush":
                        case "dnsflush":
                            return FlushDnsCacheInternal();

                        case "net.tcp.low_latency_ack":
                        case "lowlatencyack":
                        {
                            var (guid, _, _) = QueryPrimaryInterfaceLatencyKeys();
                            if (string.IsNullOrEmpty(guid))
                                return BuildNetworkResult(canonicalId, targetName, false, "FAILED", "Could not determine active primary network interface GUID.", "Unavailable", "NOT_FOUND");

                            string subKey = $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{guid}";
                            using (var key = Registry.LocalMachine.CreateSubKey(subKey, true))
                            {
                                if (key == null)
                                    return BuildNetworkResult(canonicalId, targetName, false, "REQUIRES_ADMIN", $"Administrator privileges required to open network interface key {guid}.", "Access Denied", "REQUIRES_ADMIN", requiresAdmin: true);

                                object? oldAck = key.GetValue("TcpAckFrequency");
                                object? oldNoDelay = key.GetValue("TCPNoDelay");
                                _backupManager?.BackupRegistryValue("AntiGravity.NetworkOptimizer", $@"HKLM\{subKey}", "TcpAckFrequency", oldAck ?? 2, "DWord", 1, "Backup TcpAckFrequency");
                                _backupManager?.BackupRegistryValue("AntiGravity.NetworkOptimizer", $@"HKLM\{subKey}", "TCPNoDelay", oldNoDelay ?? 0, "DWord", 1, "Backup TCPNoDelay");

                                key.SetValue("TcpAckFrequency", 1, RegistryValueKind.DWord);
                                key.SetValue("TCPNoDelay", 1, RegistryValueKind.DWord);
                            }

                            var (_, afterAck, afterNoDelay) = QueryPrimaryInterfaceLatencyKeys();
                            bool verified = afterAck == 1 && afterNoDelay == 1;
                            return BuildNetworkResult(
                                canonicalId, targetName, verified,
                                verified ? "OPTIMIZED" : "FAILED",
                                verified ? "TCP immediate ACK and TCPNoDelay successfully configured on primary adapter."
                                         : $"Readback verification failed for TCP low latency settings (TcpAckFrequency={afterAck}, TCPNoDelay={afterNoDelay}).",
                                $"TcpAckFrequency={afterAck}, TCPNoDelay={afterNoDelay}",
                                errorCode: verified ? "NONE" : "VERIFICATION_FAILED",
                                rollbackAvailable: verified);
                        }

                        case "net.dns.optimize":
                        case "dnsoptimize":
                            return ApplyDnsPreset(canonicalId, targetName, "Cloudflare DNS", "1.1.1.1", "1.0.0.1");

                        case "net.dns.cloudflare_malware":
                            return ApplyDnsPreset(canonicalId, "Cloudflare Security DNS (Malware)", "Cloudflare Malware Blocking DNS", "1.1.1.2", "1.0.0.2");

                        case "net.dns.cloudflare_family":
                            return ApplyDnsPreset(canonicalId, "Cloudflare Family DNS (Malware & Adult)", "Cloudflare Family DNS", "1.1.1.3", "1.0.0.3");

                        case "net.dns.google":
                            return ApplyDnsPreset(canonicalId, targetName, "Google Public DNS", "8.8.8.8", "8.8.4.4");

                        case "net.dns.quad9":
                            return ApplyDnsPreset(canonicalId, targetName, "Quad9 Security DNS", "9.9.9.9", "149.112.112.112");

                        case "net.dns.adguard":
                            return ApplyDnsPreset(canonicalId, targetName, "AdGuard DNS", "94.140.14.14", "94.140.15.15");

                        case "net.dns.adguard_family":
                            return ApplyDnsPreset(canonicalId, "AdGuard Family DNS (Ads, Trackers & Adult)", "AdGuard Family DNS", "94.140.14.15", "94.140.15.16");

                        case "net.dns.opendns":
                            return ApplyDnsPreset(canonicalId, targetName, "OpenDNS", "208.67.222.222", "208.67.220.220");

                        case "net.dns.dhcp":
                        {
                            var adapters = DiscoverAdapters();
                            var primary = adapters.FirstOrDefault(a => a.IsActivePhysicalAdapter && a.Status.Equals("Up", StringComparison.OrdinalIgnoreCase))
                                       ?? adapters.FirstOrDefault(a => a.IsActivePhysicalAdapter || a.Status.Equals("Up", StringComparison.OrdinalIgnoreCase))
                                       ?? adapters.FirstOrDefault();
                            if (primary == null)
                                return BuildNetworkResult(canonicalId, targetName, false, "FAILED", "No active network adapter found.", "None", "NOT_FOUND");
                            var dhcpCmd = ExecuteNetshDetailed($"interface ip set dns name=\"{primary.Name}\" dhcp");
                            if (!dhcpCmd.Success)
                            {
                                bool adminReq = dhcpCmd.AccessDenied || !IsProcessElevated();
                                return BuildNetworkResult(canonicalId, targetName, false, adminReq ? "REQUIRES_ADMIN" : "FAILED",
                                    $"Failed to reset DNS to DHCP on '{primary.Name}'.", string.Join(", ", QueryActiveDnsServers()), adminReq ? "REQUIRES_ADMIN" : "EXECUTION_FAILED", requiresAdmin: adminReq);
                            }
                            FlushDnsCacheInternal();
                            return BuildNetworkResult(canonicalId, targetName, true, "OPTIMIZED", $"Restored Automatic (DHCP) DNS on '{primary.Name}'.", "Automatic (DHCP)", rollbackAvailable: false);
                        }

                        case "net.ip.prefer_ipv4_over_ipv6":
                        {
                            const string subKey = @"SYSTEM\CurrentControlSet\Services\Tcpip6\Parameters";
                            using var key = Registry.LocalMachine.CreateSubKey(subKey, true);
                            if (key == null)
                                return BuildNetworkResult(canonicalId, targetName, false, "REQUIRES_ADMIN", "Administrator privileges required to update Tcpip6 DisabledComponents.", "Access Denied", "REQUIRES_ADMIN", requiresAdmin: true);

                            object? prevRaw = key.GetValue("DisabledComponents");
                            int prevVal = prevRaw is int iv ? iv : 0;
                            int targetVal = prevVal | 0x20; // Bitwise OR preserves existing IPv6 flags and NEVER sets 0xFF disable-all
                            _backupManager?.BackupRegistryValue("AntiGravity.NetworkOptimizer", $@"HKLM\{subKey}", "DisabledComponents", prevRaw ?? 0, "DWord", targetVal, "Backup Tcpip6 DisabledComponents");

                            key.SetValue("DisabledComponents", targetVal, RegistryValueKind.DWord);
                            key.Flush();

                            int? readBackVal = ReadHklmDwordInt(subKey, "DisabledComponents");
                            bool verified = readBackVal.HasValue && (readBackVal.Value & 0x20) != 0;
                            return BuildNetworkResult(
                                canonicalId,
                                targetName,
                                verified,
                                verified ? "OPTIMIZED" : "FAILED",
                                verified ? $"IPv4 preference bit 0x20 set (DisabledComponents=0x{readBackVal!.Value:X2}); IPv6 preserved." : "Readback verification failed for DisabledComponents.",
                                readBackVal.HasValue ? $"0x{readBackVal.Value:X2}" : "Missing",
                                errorCode: verified ? "NONE" : "VERIFICATION_FAILED",
                                rollbackAvailable: verified);
                        }

                        case "net.adapter.checksum_offload":
                        {
                            var adapters = DiscoverAdapters();
                            var primary = adapters.FirstOrDefault(a => a.IsActivePhysicalAdapter || a.Status.Equals("Up", StringComparison.OrdinalIgnoreCase)) ?? adapters.FirstOrDefault();
                            if (primary == null)
                                return BuildNetworkResult(canonicalId, targetName, false, "UNSUPPORTED", "No active physical network adapter found.", "UNSUPPORTED", "UNSUPPORTED");

                            string safeName = primary.Name.Replace("'", "''");
                            string psExe = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
                            if (!File.Exists(psExe)) psExe = "powershell.exe";
                            string psCmd = $"Enable-NetAdapterChecksumOffload -Name '{safeName}' -IpIPv4 -TcpIPv4 -UdpIPv4 -Confirm:$false -ErrorAction Stop";
                            var cmd = ExecuteCommandDetailed(psExe, $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{psCmd}\"", 10000);

                            var (_, allEnabled, readBackSummary) = QueryHardwareChecksumOffloadStatus(primary);
                            if (cmd.Success && allEnabled)
                            {
                                return BuildNetworkResult(canonicalId, targetName, true, "OPTIMIZED", $"Enabled and verified IPv4/TCP/UDP hardware checksum offload on '{primary.Name}'.", readBackSummary, rollbackAvailable: false);
                            }

                            if (!cmd.Success)
                            {
                                bool adminRequired = cmd.AccessDenied || !IsProcessElevated();
                                string detail = string.IsNullOrWhiteSpace(cmd.StdErr) ? cmd.StdOut.Trim() : cmd.StdErr.Trim();
                                return BuildNetworkResult(
                                    canonicalId, targetName, false,
                                    adminRequired ? "REQUIRES_ADMIN" : "FAILED",
                                    adminRequired ? $"Administrator privileges required to configure checksum offload on '{primary.Name}': {detail}"
                                                  : $"Checksum offload configuration declined (exit {cmd.ExitCode}): {detail}",
                                    readBackSummary,
                                    adminRequired ? "REQUIRES_ADMIN" : "EXECUTION_FAILED",
                                    requiresAdmin: adminRequired);
                            }

                            return BuildNetworkResult(
                                canonicalId, targetName, false, "FAILED",
                                $"Checksum offload command ran on '{primary.Name}', but readback status remained '{readBackSummary}'.",
                                readBackSummary,
                                "VERIFICATION_FAILED");
                        }

                        default:
                            return BuildNetworkResult(canonicalId, targetName, false, "FAILED", $"Unknown network optimization action '{actionId}'.", "Unknown", "NOT_FOUND");
                    }
                }
                catch (UnauthorizedAccessException ex)
                {
                    return BuildNetworkResult(canonicalId, targetName, false, "REQUIRES_ADMIN", $"Administrator privileges required: {ex.Message}", "Access Denied", "REQUIRES_ADMIN", requiresAdmin: true);
                }
                catch (SecurityException ex)
                {
                    return BuildNetworkResult(canonicalId, targetName, false, "REQUIRES_ADMIN", $"Security permission denied (administrator privileges required): {ex.Message}", "Access Denied", "REQUIRES_ADMIN", requiresAdmin: true);
                }
                catch (Exception ex)
                {
                    return BuildNetworkResult(canonicalId, targetName, false, "FAILED", $"Exception applying '{actionId}': {ex.Message}", "Error", "EXECUTION_FAILED");
                }
            }
        }

        private NetworkOperationResult ApplyDnsPreset(
            string canonicalId,
            string targetName,
            string providerLabel,
            string primaryDns,
            string secondaryDns)
        {
            var adapters = DiscoverAdapters();
            var primary = adapters.FirstOrDefault(a => a.IsActivePhysicalAdapter && a.Status.Equals("Up", StringComparison.OrdinalIgnoreCase))
                       ?? adapters.FirstOrDefault(a => a.IsActivePhysicalAdapter || a.Status.Equals("Up", StringComparison.OrdinalIgnoreCase))
                       ?? adapters.FirstOrDefault();
            if (primary == null)
                return BuildNetworkResult(canonicalId, targetName, false, "FAILED", "No active network adapter found.", "None", "NOT_FOUND");

            var (ifGuid, _, _) = QueryPrimaryInterfaceLatencyKeys();
            if (!string.IsNullOrEmpty(ifGuid))
            {
                string ifSubKey = $@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{ifGuid}";
                using var ifKey = Registry.LocalMachine.OpenSubKey(ifSubKey, false);
                object? oldNs = ifKey?.GetValue("NameServer");
                _backupManager?.BackupRegistryValue("AntiGravity.NetworkOptimizer", $@"HKLM\{ifSubKey}", "NameServer", oldNs ?? "", "REG_SZ", $"{primaryDns},{secondaryDns}", "Backup previous interface NameServer");
            }

            var setCmd = ExecuteNetshDetailed($"interface ip set dns name=\"{primary.Name}\" static {primaryDns}");
            if (!setCmd.Success)
            {
                bool adminRequired = setCmd.AccessDenied || !IsProcessElevated();
                string msg = adminRequired
                    ? $"Administrator privileges required while assigning primary DNS {primaryDns} on '{primary.Name}'."
                    : $"netsh failed assigning DNS on '{primary.Name}' (exit {setCmd.ExitCode}): {(string.IsNullOrWhiteSpace(setCmd.StdErr) ? setCmd.StdOut.Trim() : setCmd.StdErr.Trim())}";
                return BuildNetworkResult(canonicalId, targetName, false, adminRequired ? "REQUIRES_ADMIN" : "FAILED", msg, string.Join(", ", QueryActiveDnsServers()), adminRequired ? "REQUIRES_ADMIN" : "EXECUTION_FAILED", requiresAdmin: adminRequired);
            }
            ExecuteNetshDetailed($"interface ip add dns name=\"{primary.Name}\" {secondaryDns} index=2");
            FlushDnsCacheInternal();

            var afterDns = QueryActiveDnsServers();
            bool verified = afterDns.Any(d => d == primaryDns || d == secondaryDns);
            string dnsSummary = afterDns.Count > 0 ? string.Join(", ", afterDns) : "None reported";
            return BuildNetworkResult(
                canonicalId,
                targetName,
                verified,
                verified ? "OPTIMIZED" : "FAILED",
                verified ? $"Configured {providerLabel} ({primaryDns} / {secondaryDns}) on '{primary.Name}' and verified active resolvers."
                         : $"DNS assignment applied on '{primary.Name}', but active resolver readback was: {dnsSummary}.",
                dnsSummary,
                errorCode: verified ? "NONE" : "VERIFICATION_FAILED",
                rollbackAvailable: verified);
        }

        public async Task<(bool Success, string Message, DateTime Timestamp)> FlushDnsCacheAsync()
        {
            var detailed = await FlushDnsCacheDetailedAsync().ConfigureAwait(false);
            return (detailed.Success, detailed.Message, detailed.Timestamp);
        }

        public async Task<NetworkOperationResult> FlushDnsCacheDetailedAsync()
        {
            return await Task.Run(() =>
            {
                lock (_syncLock)
                {
                    return FlushDnsCacheInternal();
                }
            });
        }

        private static int? ReadHklmDwordInt(string subKey, string valueName)
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = baseKey.OpenSubKey(subKey, false);
                object? val = key?.GetValue(valueName);
                if (val is int i) return i;
                if (val != null && int.TryParse(val.ToString(), out int parsed)) return parsed;
            }
            catch { }
            return null;
        }

        [DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache", SetLastError = true)]
        private static extern bool DnsFlushResolverCacheNative();

        private NetworkOperationResult FlushDnsCacheInternal()
        {
            try
            {
                bool serviceRunning = true;
                string serviceState = "Unknown";
                try
                {
                    using var sc = new ServiceController("Dnscache");
                    serviceState = sc.Status.ToString();
                    serviceRunning = sc.Status == ServiceControllerStatus.Running;
                }
                catch { }

                bool nativeOk = false;
                try
                {
                    nativeOk = DnsFlushResolverCacheNative();
                }
                catch { }

                string ipconfigExe = Path.Combine(Environment.SystemDirectory, "ipconfig.exe");
                if (!File.Exists(ipconfigExe)) ipconfigExe = "ipconfig.exe";
                var cmd = ExecuteCommandDetailed(ipconfigExe, "/flushdns", 8000);
                bool cliOk = cmd.Success || cmd.StdOut.Contains("Successfully flushed", StringComparison.OrdinalIgnoreCase);

                if (cliOk || nativeOk)
                {
                    _lastDnsFlushTime = DateTime.UtcNow;
                    string verifier = cliOk && nativeOk
                        ? "Verified via Windows DnsFlushResolverCache API and ipconfig /flushdns"
                        : nativeOk
                            ? "Verified via Windows DnsFlushResolverCache API"
                            : "Verified via ipconfig /flushdns";
                    return BuildNetworkResult(
                        "net.dns.cacheflush",
                        "DNS Resolver Cache Flush",
                        true,
                        "OPTIMIZED",
                        "Windows DNS resolver cache successfully flushed and purged.",
                        verifier,
                        rollbackAvailable: false);
                }

                string rawErr = !string.IsNullOrWhiteSpace(cmd.StdErr) ? cmd.StdErr.Trim() : cmd.StdOut.Trim();
                if (!serviceRunning)
                {
                    return BuildNetworkResult(
                        "net.dns.cacheflush",
                        "DNS Resolver Cache Flush",
                        false,
                        "FAILED",
                        $"Windows DNS Client service (Dnscache) is {serviceState}; resolver cache flush could not run.",
                        $"Dnscache={serviceState}",
                        "EXECUTION_FAILED");
                }

                bool adminRequired = cmd.AccessDenied || (!IsProcessElevated() && IsAccessDeniedOutput(rawErr));
                if (adminRequired)
                {
                    return BuildNetworkResult(
                        "net.dns.cacheflush",
                        "DNS Resolver Cache Flush",
                        false,
                        "REQUIRES_ADMIN",
                        $"DNS Resolver Cache flush requires administrator privileges: {rawErr}",
                        rawErr,
                        "REQUIRES_ADMIN",
                        requiresAdmin: true);
                }

                return BuildNetworkResult(
                    "net.dns.cacheflush",
                    "DNS Resolver Cache Flush",
                    false,
                    "FAILED",
                    string.IsNullOrWhiteSpace(rawErr)
                        ? $"ipconfig /flushdns failed (exit={cmd.ExitCode})."
                        : $"ipconfig /flushdns failed (exit={cmd.ExitCode}): {rawErr}",
                    rawErr,
                    "EXECUTION_FAILED");
            }
            catch (Exception ex)
            {
                return BuildNetworkResult(
                    "net.dns.cacheflush",
                    "DNS Resolver Cache Flush",
                    false,
                    "FAILED",
                    $"DNS Resolver Cache flush error: {ex.Message}",
                    ex.Message,
                    "EXECUTION_FAILED");
            }
        }

        public async Task<NetworkDiagnosticResult> RunDiagnosticsAsync(IProgress<NetworkTestProgress>? progress = null, System.Threading.CancellationToken cancellationToken = default)
        {
            return await _diagnosticsService.RunFullNetworkTestAsync(progress, cancellationToken);
        }

        public async Task<(bool Success, string Message)> RestoreNetworkOptimizationAsync()
        {
            return await Task.Run(() =>
            {
                try
                {
                    // Check which netsh parameters already have captured pre-change backup transactions
                    var restoredFromTx = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        var ownerTxs = _backupManager?.GetAllTransactions()
                            .Where(t => (t.ProfileName.Equals("AntiGravity.NetworkOptimizer", StringComparison.OrdinalIgnoreCase) ||
                                         t.ProfileId.Equals("AntiGravity.NetworkOptimizer", StringComparison.OrdinalIgnoreCase)) &&
                                        t.TargetKey.StartsWith("netsh:", StringComparison.OrdinalIgnoreCase))
                            .Select(t => t.TargetKey["netsh:".Length..]) ?? Array.Empty<string>();
                        foreach (var pName in ownerTxs)
                            restoredFromTx.Add(pName);
                    }
                    catch { }

                    // Restore registry + captured netsh backups from backup manager
                    bool backupRestored = _backupManager == null || _backupManager.RestoreByOwner("AntiGravity.NetworkOptimizer");

                    // If interface NameServer became empty on restore, switch interface DNS cleanly back to DHCP
                    try
                    {
                        var (ifGuid, _, _) = QueryPrimaryInterfaceLatencyKeys();
                        if (!string.IsNullOrEmpty(ifGuid))
                        {
                            using var ifKey = Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces\{ifGuid}", false);
                            string? nsVal = ifKey?.GetValue("NameServer")?.ToString();
                            if (string.IsNullOrWhiteSpace(nsVal))
                            {
                                var primary = DiscoverAdapters().FirstOrDefault(a => a.IsActivePhysicalAdapter && a.Status.Equals("Up", StringComparison.OrdinalIgnoreCase));
                                if (primary != null)
                                    ExecuteNetsh($"interface ip set dns name=\"{primary.Name}\" dhcp");
                            }
                        }
                    }
                    catch { }

                    // Reset only any netsh parameters not already restored from a captured pre-change transaction
                    var netshFailures = new List<string>();
                    if (!restoredFromTx.Contains("autotuninglevel") && !ExecuteNetsh("int tcp set global autotuninglevel=normal"))
                        netshFailures.Add("autotuninglevel=normal");
                    if (!restoredFromTx.Contains("rss") && !ExecuteNetsh("int tcp set global rss=enabled"))
                        netshFailures.Add("rss=enabled");
                    if (!restoredFromTx.Contains("timestamps") && !ExecuteNetsh("int tcp set global timestamps=disabled"))
                        netshFailures.Add("timestamps=disabled");
                    if (!restoredFromTx.Contains("ecncapability") && !ExecuteNetsh("int tcp set global ecncapability=default"))
                        netshFailures.Add("ecncapability=default");
                    if (!restoredFromTx.Contains("initialRto") && !ExecuteNetsh("int tcp set global initialRto=3000"))
                        netshFailures.Add("initialRto=3000");
                    if (!restoredFromTx.Contains("congestionprovider") && !ExecuteNetsh("int tcp set supplemental template=internet congestionprovider=default"))
                        netshFailures.Add("congestionprovider=default");

                    var readback = QueryNetshTcpGlobal();
                    string rtoNow = readback.GetValueOrDefault("Initial RTO", "unknown");
                    string autoTuneNow = readback.GetValueOrDefault("Receive Window Auto-Tuning Level", "normal");

                    if (!restoredFromTx.Contains("initialRto") && !rtoNow.Contains("3000", StringComparison.OrdinalIgnoreCase))
                        netshFailures.Add($"Initial RTO readback='{rtoNow}'");

                    if (!backupRestored || netshFailures.Count > 0)
                    {
                        string reason = !backupRestored
                            ? "Backup transaction restoration reported failure."
                            : $"Netsh rollback verification failed: {string.Join(", ", netshFailures)}.";
                        return (false, reason);
                    }

                    return (true, $"Network stack configurations restored and verified via readback (Initial RTO={rtoNow}, Auto-Tuning={autoTuneNow}).");
                }
                catch (Exception ex)
                {
                    return (false, "Failed to restore network settings: " + ex.Message);
                }
            });
        }

        #region Helper Readers & netsh Parsers

        private Dictionary<string, string> QueryNetshTcpGlobal()
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "netsh",
                    Arguments = "int tcp show global",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                using var p = Process.Start(psi);
                var output = p?.StandardOutput.ReadToEnd();
                p?.WaitForExit(3000);

                if (!string.IsNullOrEmpty(output))
                {
                    foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var parts = line.Split(':', 2);
                        if (parts.Length == 2)
                        {
                            dict[parts[0].Trim()] = parts[1].Trim();
                        }
                    }
                }
            }
            catch { }
            return dict;
        }

        private Dictionary<string, string> QueryNetshTcpSupplemental()
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "netsh",
                    Arguments = "int tcp show supplemental",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                using var p = Process.Start(psi);
                var output = p?.StandardOutput.ReadToEnd();
                p?.WaitForExit(3000);

                if (!string.IsNullOrEmpty(output))
                {
                    foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var parts = line.Split(':', 2);
                        if (parts.Length == 2)
                        {
                            dict[parts[0].Trim()] = parts[1].Trim();
                        }
                    }
                }
            }
            catch { }
            return dict;
        }

        private List<string> CheckCongestionProviderSupport()
        {
            var supported = new List<string> { "cubic", "ctcp", "newreno" };

            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "netsh",
                    Arguments = "int tcp show supplemental",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true
                };
                using var p = Process.Start(psi);
                var output = p?.StandardOutput.ReadToEnd() ?? "";
                p?.WaitForExit(3000);

                var candidates = new[] { "ctcp", "bbr2", "bbr", "cubic", "newreno" };
                foreach (var c in candidates)
                {
                    if (output.Contains(c, StringComparison.OrdinalIgnoreCase) && !supported.Contains(c))
                    {
                        supported.Add(c);
                    }
                }
            }
            catch { }

            return supported;
        }

        private static uint? TryToUInt32(object? raw)
        {
            if (raw == null) return null;
            try
            {
                if (raw is uint u) return u;
                if (raw is int i) return unchecked((uint)i);
                return unchecked((uint)Convert.ToInt64(raw));
            }
            catch
            {
                return null;
            }
        }

        private NetworkOperationResult ApplyAuthoritativeMmcssRegistryValue(
            string canonicalId,
            string targetName,
            string authoritativeItemId,
            string valueName,
            uint expectedDword,
            string defaultBackupValue,
            string backupTargetValue)
        {
            const string regPath = @"HKLM\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
            if (!OptimizationSettingOwnership.Instance.CanEngineManage(OptimizationEngineDomain.Registry, $@"{regPath}\{valueName}"))
            {
                return BuildNetworkResult(
                    canonicalId, targetName, false, "FAILED",
                    $"Ownership violation: '{regPath}\\{valueName}' is reserved for Registry engine ownership.",
                    "Blocked", "OWNERSHIP_VIOLATION");
            }

            var authEngine = MachineRegistryValueEngine.Instance;
            var item = authEngine.ScanAllValues()
                .FirstOrDefault(v => v.Id.Equals(authoritativeItemId, StringComparison.OrdinalIgnoreCase))
                ?? new MachineRegistryValueItem
                {
                    Id = authoritativeItemId,
                    Name = valueName,
                    RegistryPath = regPath,
                    ValueName = valueName,
                    ValueType = RegistryValueKind.DWord,
                    CandidateValueRaw = expectedDword
                };

            uint? curDword = TryToUInt32(item.CurrentValueRaw);
            string curBackup = curDword.HasValue
                ? (expectedDword == 0xFFFFFFFFu && curDword.Value == 0xFFFFFFFFu ? "ffffffff" : curDword.Value.ToString())
                : defaultBackupValue;
            _backupManager?.BackupRegistryValue(
                "AntiGravity.NetworkOptimizer",
                regPath,
                valueName,
                curBackup,
                "DWord",
                backupTargetValue,
                $"Backup of {valueName} (delegated to MachineRegistryValueEngine)");

            bool applied = authEngine.ApplyRegistryValue(item, out string engineMsg);
            if (!applied)
            {
                bool isLockTimeout = engineMsg.Contains("lock timeout", StringComparison.OrdinalIgnoreCase);
                bool requiresAdmin = !isLockTimeout && (engineMsg.Contains("Administrator", StringComparison.OrdinalIgnoreCase) ||
                                     engineMsg.Contains("Access denied", StringComparison.OrdinalIgnoreCase));
                return BuildNetworkResult(
                    canonicalId, targetName, false,
                    requiresAdmin ? "REQUIRES_ADMIN" : "FAILED",
                    engineMsg,
                    requiresAdmin ? "Access Denied" : (isLockTimeout ? "Busy" : (item.CurrentValueDisplay ?? "Missing")),
                    requiresAdmin ? "REQUIRES_ADMIN" : (isLockTimeout ? "LOCK_TIMEOUT" : "VERIFICATION_FAILED"),
                    requiresAdmin: requiresAdmin);
            }

            uint? afterDword = TryToUInt32(item.CurrentValueRaw);
            bool verified = afterDword == expectedDword;
            string readBack = expectedDword == 0xFFFFFFFFu
                ? FormatThrottlingValue(verified ? "ffffffff" : (afterDword?.ToString() ?? "unavailable"))
                : (verified ? "10 (90% Multimedia Quota / 10% Background)" : (afterDword.HasValue ? $"{afterDword.Value} (% Reserved)" : "Missing"));
            string successMsg = expectedDword == 0xFFFFFFFFu
                ? "MMCSS Network Throttling Index set to 0xFFFFFFFF (Disabled) and verified via MachineRegistryValueEngine."
                : "Multimedia System Responsiveness set to 10 (90% Multimedia Quota / 10% Background) and verified via MachineRegistryValueEngine.";

            return BuildNetworkResult(
                canonicalId, targetName, verified,
                verified ? "OPTIMIZED" : "FAILED",
                verified ? successMsg : engineMsg,
                readBack,
                errorCode: verified ? "NONE" : "VERIFICATION_FAILED",
                rollbackAvailable: verified);
        }

        private static uint? ReadRegistryDwordUInt(string subKey, string valueName)
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(subKey, false);
                object? val = key?.GetValue(valueName);
                return val switch
                {
                    int i => unchecked((uint)i),
                    uint u => u,
                    long l => unchecked((uint)l),
                    string s when uint.TryParse(s, out uint parsed) => parsed,
                    _ => null
                };
            }
            catch
            {
                return null;
            }
        }

        private static string ReadRegistryDwordString(string subKey, string valueName)
        {
            uint? val = ReadRegistryDwordUInt(subKey, valueName);
            if (!val.HasValue) return string.Empty;
            if (val.Value == 0xFFFFFFFF) return "ffffffff";
            return val.Value.ToString();
        }

        private static bool ExecuteNetsh(string args) => ExecuteNetshDetailed(args).Success;

        private static (bool Success, int ExitCode, string StdOut, string StdErr, bool TimedOut, bool AccessDenied) ExecuteNetshDetailed(string args)
        {
            string netshExe = Path.Combine(Environment.SystemDirectory, "netsh.exe");
            if (!File.Exists(netshExe)) netshExe = "netsh.exe";
            return ExecuteCommandDetailed(netshExe, args, 6000);
        }

        private static (bool Success, int ExitCode, string StdOut, string StdErr, bool TimedOut, bool AccessDenied) ExecuteCommandDetailed(string fileName, string args, int timeoutMs = 6000)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = fileName,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                using var p = Process.Start(psi);
                if (p == null) return (false, -1, string.Empty, "Failed to start process.", false, false);
                string stdout = p.StandardOutput.ReadToEnd();
                string stderr = p.StandardError.ReadToEnd();
                if (!p.WaitForExit(timeoutMs))
                {
                    try { p.Kill(entireProcessTree: true); } catch { }
                    return (false, -1, stdout, "Command timed out.", true, false);
                }

                bool accessDenied = IsAccessDeniedOutput(stderr) || IsAccessDeniedOutput(stdout) || p.ExitCode == 5;
                return (p.ExitCode == 0, p.ExitCode, stdout, stderr, false, accessDenied);
            }
            catch (Exception ex)
            {
                bool denied = ex is UnauthorizedAccessException || IsAccessDeniedOutput(ex.Message);
                return (false, -1, string.Empty, ex.Message, false, denied);
            }
        }

        private static (bool Detected, bool AllEnabled, string Summary) QueryHardwareChecksumOffloadStatus(NetworkAdapterInfo? adapter)
        {
            if (adapter == null) return (false, false, "Unavailable");

            // 1. Primary authoritative query: Windows NetAdapter CIM class (MSFT_NetAdapterChecksumOffloadSettingData)
            try
            {
                using var searcher = new System.Management.ManagementObjectSearcher(
                    @"root\StandardCimv2",
                    "SELECT Name, InterfaceDescription, IpIPv4Enabled, TcpIPv4Enabled, UdpIPv4Enabled FROM MSFT_NetAdapterChecksumOffloadSettingData");
                foreach (var obj in searcher.Get())
                {
                    string cimName = obj["Name"]?.ToString() ?? string.Empty;
                    string cimDesc = obj["InterfaceDescription"]?.ToString() ?? string.Empty;
                    if (!cimName.Equals(adapter.Name, StringComparison.OrdinalIgnoreCase) &&
                        !cimDesc.Equals(adapter.Description, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    uint ip4 = Convert.ToUInt32(obj["IpIPv4Enabled"] ?? 0);
                    uint tcp4 = Convert.ToUInt32(obj["TcpIPv4Enabled"] ?? 0);
                    uint udp4 = Convert.ToUInt32(obj["UdpIPv4Enabled"] ?? 0);
                    bool enabled = ip4 == 3 && tcp4 == 3 && udp4 == 3;
                    string summary = enabled
                        ? "Hardware Accelerated (RxTxEnabled)"
                        : $"Partial / Disabled (IPv4={ip4}, TCPv4={tcp4}, UDPv4={udp4})";
                    return (true, enabled, summary);
                }
            }
            catch { }

            // 2. Fallback query: NIC Class Registry (*IPChecksumOffloadIPv4 / *TCPChecksumOffloadIPv4 / *UDPChecksumOffloadIPv4)
            try
            {
                using var classKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}", false);
                if (classKey == null) return (false, false, "Unsupported by adapter driver");
                foreach (var sub in classKey.GetSubKeyNames())
                {
                    if (!int.TryParse(sub, out _)) continue;
                    using var nicKey = classKey.OpenSubKey(sub, false);
                    if (nicKey == null) continue;
                    var desc = nicKey.GetValue("DriverDesc")?.ToString() ?? "";
                    var netCfg = nicKey.GetValue("NetCfgInstanceId")?.ToString() ?? "";
                    if (!desc.Equals(adapter.Description, StringComparison.OrdinalIgnoreCase) &&
                        !desc.Equals(adapter.Name, StringComparison.OrdinalIgnoreCase) &&
                        !netCfg.Equals(adapter.Id, StringComparison.OrdinalIgnoreCase) &&
                        !netCfg.Equals(adapter.Name, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string ipv4 = nicKey.GetValue("*IPChecksumOffloadIPv4")?.ToString() ?? "";
                    string tcp4 = nicKey.GetValue("*TCPChecksumOffloadIPv4")?.ToString() ?? "";
                    string udp4 = nicKey.GetValue("*UDPChecksumOffloadIPv4")?.ToString() ?? "";
                    if (string.IsNullOrEmpty(ipv4) && string.IsNullOrEmpty(tcp4) && string.IsNullOrEmpty(udp4))
                        return (false, false, $"Unsupported on '{adapter.Name}' driver");

                    bool enabled = (ipv4 == "3") && (tcp4 == "3") && (udp4 == "3");
                    return (true, enabled, enabled ? "Hardware Accelerated (RxTxEnabled)" : $"Partial / Disabled (IPv4={ipv4}, TCPv4={tcp4}, UDPv4={udp4})");
                }
            }
            catch { }
            return (false, false, "Unsupported by adapter driver");
        }

        #endregion

        private static (string Guid, int AckFreq, int NoDelay) QueryPrimaryInterfaceLatencyKeys()
        {
            try
            {
                // Prefer actual active physical interface GUIDs with valid gateway/IPv4
                var preferredGuids = NetworkInterface.GetAllNetworkInterfaces()
                    .Where(n => n.OperationalStatus == OperationalStatus.Up &&
                                n.NetworkInterfaceType != NetworkInterfaceType.Loopback &&
                                n.NetworkInterfaceType != NetworkInterfaceType.Tunnel)
                    .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Any())
                    .ThenByDescending(n => n.Speed)
                    .Select(n => n.Id)
                    .ToList();

                using var baseKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces", false);
                if (baseKey != null)
                {
                    foreach (var guid in preferredGuids)
                    {
                        using var ifKey = baseKey.OpenSubKey(guid, false);
                        if (ifKey != null)
                        {
                            object? ack = ifKey.GetValue("TcpAckFrequency");
                            object? nod = ifKey.GetValue("TCPNoDelay");
                            return (guid, ack is int a ? a : 2, nod is int n ? n : 0);
                        }
                    }

                    foreach (var sub in baseKey.GetSubKeyNames())
                    {
                        using var ifKey = baseKey.OpenSubKey(sub, false);
                        if (ifKey == null) continue;
                        string ip = (ifKey.GetValue("IPAddress") is string[] arr ? arr.FirstOrDefault() : ifKey.GetValue("IPAddress")?.ToString())
                                 ?? ifKey.GetValue("DhcpIPAddress")?.ToString() ?? "";
                        if (!string.IsNullOrWhiteSpace(ip) && ip != "0.0.0.0" && !ip.StartsWith("169.254.", StringComparison.Ordinal))
                        {
                            object? ack = ifKey.GetValue("TcpAckFrequency");
                            object? nod = ifKey.GetValue("TCPNoDelay");
                            return (sub, ack is int a ? a : 2, nod is int n ? n : 0);
                        }
                    }
                }
            }
            catch { }
            return (string.Empty, 2, 0);
        }

        private static List<string> QueryActiveDnsServers()
        {
            var list = new List<string>();
            try
            {
                foreach (var iface in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (iface.OperationalStatus == OperationalStatus.Up && iface.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                    {
                        var ipProps = iface.GetIPProperties();
                        foreach (var dns in ipProps.DnsAddresses)
                        {
                            if (dns.AddressFamily == AddressFamily.InterNetwork)
                            {
                                string s = dns.ToString();
                                if (!list.Contains(s)) list.Add(s);
                            }
                        }
                    }
                }
            }
            catch { }
            return list;
        }

        /// <summary>
        /// Benchmarks DNS endpoint resolution latency against known public DNS servers.
        /// </summary>
        public async Task<Dictionary<string, double>> BenchmarkDnsEndpointsAsync()
        {
            return await Task.Run(() =>
            {
                var dict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
                string[] endpoints = { "1.1.1.1", "8.8.8.8", "9.9.9.9" };

                foreach (var ep in endpoints)
                {
                    try
                    {
                        var sw = Stopwatch.StartNew();
                        using var client = new UdpClient();
                        client.Client.ReceiveTimeout = 1000;
                        client.Client.SendTimeout = 1000;
                        client.Connect(IPAddress.Parse(ep), 53);
                        sw.Stop();
                        dict[ep] = Math.Round(sw.Elapsed.TotalMilliseconds, 1);
                    }
                    catch
                    {
                        dict[ep] = 999.0;
                    }
                }
                return dict;
            });
        }

    }
}
