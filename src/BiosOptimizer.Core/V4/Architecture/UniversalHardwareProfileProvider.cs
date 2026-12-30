#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Architecture
{
    /// <summary>Raw, nullable runtime readings. Null means "not read" (the reason is in <see cref="Failures"/>).</summary>
    public sealed class RuntimeConditionsSample
    {
        public DateTime SampledAtUtc { get; init; } = DateTime.UtcNow;
        public int? AcLineStatus { get; init; }
        public int? BatteryLifePercent { get; init; }
        public string? ActivePowerSchemeId { get; init; }
        public string? ActivePowerModeOverlayId { get; init; }
        public bool PowerModeOverlayUnsupported { get; init; }
        public long? AvailablePhysicalBytes { get; init; }
        public int? MemoryLoadPercent { get; init; }
        public bool? ProcessorFrequencyLimited { get; init; }
        public IReadOnlyDictionary<string, string> Failures { get; init; } = new Dictionary<string, string>();
    }

    /// <summary>Read-only sampler of volatile runtime conditions.</summary>
    public interface IRuntimeConditionSource
    {
        RuntimeConditionsSample Sample();
    }

    /// <summary>
    /// Cheap read-only hardware/configuration change token (adapters, drivers, memory, CPU, fixed volumes, OS build).
    /// A changed token triggers a full re-detection; an unchanged token reuses the cached profile.
    /// </summary>
    public interface IHardwareChangeSignal
    {
        string? ComputeToken();
    }

    /// <summary>
    /// V4 owner of the normalized adaptive device profile. Reuses HardwareDetectionService (hardware snapshot),
    /// UniversalDeviceEligibilityProbe (OS/session context) and CanonicalSystemIdentity (compatibility matrix).
    /// Caches the static hardware profile until a change signal, explicit invalidation or a new source snapshot;
    /// runtime conditions are re-sampled on a short TTL. Purely read-only: it never plans or executes optimizations.
    /// </summary>
    public sealed class UniversalHardwareProfileProvider : IAdaptiveHardwareProfileSource
    {
        private static readonly Lazy<UniversalHardwareProfileProvider> _instance = new(() => new UniversalHardwareProfileProvider(
            force => HardwareDetectionService.Instance.GetSnapshot(force),
            () => UniversalDeviceEligibilityProbe.Current,
            new WindowsRuntimeConditionSource(),
            new WindowsHardwareChangeSignal()));

        public static UniversalHardwareProfileProvider Instance => _instance.Value;

        public static readonly TimeSpan DefaultRuntimeTtl = TimeSpan.FromSeconds(5);
        public static readonly TimeSpan DefaultChangeCheckInterval = TimeSpan.FromSeconds(60);

        private readonly Func<bool, HardwareSnapshot?> _snapshotSource;
        private readonly Func<IEligibilityDeviceAdapter> _adapterSource;
        private readonly IRuntimeConditionSource _runtimeSource;
        private readonly IHardwareChangeSignal? _changeSignal;
        private readonly Func<DateTime> _clock;
        private readonly TimeSpan _runtimeTtl;
        private readonly TimeSpan _changeCheckInterval;

        private readonly object _lock = new();
        private HardwareSnapshot? _sourceSnapshot;
        private UniversalHardwareProfile? _hardware;
        private RuntimeConditionsProfile? _runtime;
        private DateTime _runtimeAt;
        private string? _token;
        private DateTime _tokenCheckedAt;
        private long _revision;
        private bool _invalidated;
        private int _hardwareDetections;

        public event Action<AdaptiveDeviceProfile>? HardwareProfileChanged;

        public UniversalHardwareProfileProvider(
            Func<bool, HardwareSnapshot?> snapshotSource,
            Func<IEligibilityDeviceAdapter> adapterSource,
            IRuntimeConditionSource runtimeSource,
            IHardwareChangeSignal? changeSignal = null,
            Func<DateTime>? clock = null,
            TimeSpan? runtimeTtl = null,
            TimeSpan? changeCheckInterval = null)
        {
            _snapshotSource = snapshotSource ?? throw new ArgumentNullException(nameof(snapshotSource));
            _adapterSource = adapterSource ?? throw new ArgumentNullException(nameof(adapterSource));
            _runtimeSource = runtimeSource ?? throw new ArgumentNullException(nameof(runtimeSource));
            _changeSignal = changeSignal;
            _clock = clock ?? (() => DateTime.UtcNow);
            _runtimeTtl = runtimeTtl ?? DefaultRuntimeTtl;
            _changeCheckInterval = changeCheckInterval ?? DefaultChangeCheckInterval;
        }

        /// <summary>Number of times a hardware snapshot was (re)normalized. Diagnostic only.</summary>
        public int HardwareRebuildCount
        {
            get { lock (_lock) return _hardwareDetections; }
        }

        public void Invalidate()
        {
            lock (_lock) _invalidated = true;
        }

        public Task<AdaptiveDeviceProfile> GetCurrentAsync(bool forceRefresh = false, CancellationToken ct = default) =>
            Task.Run(() => GetCurrent(forceRefresh), ct);

        public AdaptiveDeviceProfile GetCurrent(bool forceRefresh = false)
        {
            AdaptiveDeviceProfile result;
            bool raiseChanged = false;

            lock (_lock)
            {
                DateTime now = _clock();
                bool redetect = forceRefresh || _invalidated;
                bool tokenFresh = false;

                if (!redetect && _changeSignal != null && (_hardware == null || now - _tokenCheckedAt >= _changeCheckInterval))
                {
                    string? token = SafeToken();
                    _tokenCheckedAt = now;
                    tokenFresh = true;
                    if (token != null)
                    {
                        if (_token != null && !string.Equals(token, _token, StringComparison.Ordinal))
                            redetect = _hardware != null;
                        _token = token;
                    }
                }

                HardwareSnapshot? snapshot = SafeSnapshot(redetect);
                bool rebuildHardware = _hardware == null || redetect || snapshot == null || !ReferenceEquals(snapshot, _sourceSnapshot);
                bool resampleRuntime = rebuildHardware || forceRefresh || _runtime == null || now - _runtimeAt >= _runtimeTtl;

                DeviceOsContextSnapshot? context = (rebuildHardware || resampleRuntime) ? SafeContext() : null;

                if (rebuildHardware)
                {
                    var previous = _hardware;
                    var built = UniversalHardwareProfileBuilder.Build(snapshot, context);
                    _hardwareDetections++;
                    if (previous == null || !string.Equals(previous.Fingerprint, built.Fingerprint, StringComparison.Ordinal))
                    {
                        _revision++;
                        raiseChanged = previous != null;
                    }
                    _hardware = built;
                    _sourceSnapshot = snapshot;
                    // A failed source must be retried on the next request instead of being cached as truth.
                    _invalidated = snapshot == null;
                    if (redetect && !tokenFresh && _changeSignal != null)
                    {
                        _token = SafeToken() ?? _token;
                        _tokenCheckedAt = now;
                    }
                }

                if (resampleRuntime)
                {
                    _runtime = BuildRuntime(SafeSample(now), context, now);
                    _runtimeAt = now;
                }

                result = new AdaptiveDeviceProfile { Revision = _revision, Hardware = _hardware!, Runtime = _runtime!, SourceSnapshot = _sourceSnapshot };
            }

            if (raiseChanged)
            {
                try { HardwareProfileChanged?.Invoke(result); } catch { }
            }
            return result;
        }

        internal static RuntimeConditionsProfile BuildRuntime(RuntimeConditionsSample s, DeviceOsContextSnapshot? ctx, DateTime now)
        {
            string Why(string key, string fallback) => s.Failures.TryGetValue(key, out var r) ? r : fallback;
            const string probe = "UniversalDeviceEligibilityProbe";

            return new RuntimeConditionsProfile
            {
                SampledAtUtc = s.SampledAtUtc == default ? now : s.SampledAtUtc,
                PowerSource = s.AcLineStatus switch
                {
                    0 => ProfileField<PowerSourceKind>.Detected(PowerSourceKind.Battery, "GetSystemPowerStatus"),
                    1 => ProfileField<PowerSourceKind>.Detected(PowerSourceKind.Ac, "GetSystemPowerStatus"),
                    null => ProfileField<PowerSourceKind>.Unavailable(Why("Power", "Power status not read.")),
                    _ => ProfileField<PowerSourceKind>.Unknown("Windows reports AC line status as unknown.")
                },
                BatteryPercent = s.BatteryLifePercent is int b && b >= 0 && b <= 100
                    ? ProfileField<int>.Detected(b, "GetSystemPowerStatus")
                    : s.BatteryLifePercent == null
                        ? ProfileField<int>.Unavailable(Why("Power", "Power status not read."))
                        : ProfileField<int>.Unavailable("No system battery or battery level unknown."),
                ActivePowerSchemeId = !string.IsNullOrWhiteSpace(s.ActivePowerSchemeId)
                    ? ProfileField<string>.Detected(s.ActivePowerSchemeId!, "PowerGetActiveScheme")
                    : ProfileField<string>.Unavailable(Why("PowerScheme", "Active power scheme not read.")),
                ActivePowerModeOverlayId = s.PowerModeOverlayUnsupported
                    ? ProfileField<string>.Unsupported("This Windows build does not expose power mode overlays.")
                    : !string.IsNullOrWhiteSpace(s.ActivePowerModeOverlayId)
                        ? ProfileField<string>.Detected(s.ActivePowerModeOverlayId!, "PowerGetEffectiveOverlayScheme")
                        : ProfileField<string>.Unavailable(Why("PowerOverlay", "Power mode overlay not read.")),
                AvailableMemoryBytes = s.AvailablePhysicalBytes is long a && a >= 0
                    ? ProfileField<long>.Detected(a, "GlobalMemoryStatusEx")
                    : ProfileField<long>.Unavailable(Why("Memory", "Memory status not read.")),
                MemoryLoadPercent = s.MemoryLoadPercent is int l && l >= 0 && l <= 100
                    ? ProfileField<int>.Detected(l, "GlobalMemoryStatusEx")
                    : ProfileField<int>.Unavailable(Why("Memory", "Memory load not read or invalid.")),
                ProcessorFrequencyLimited = s.ProcessorFrequencyLimited is bool fl
                    ? ProfileField<bool>.Detected(fl, "CallNtPowerInformation(ProcessorInformation)", "MhzLimit below MaxMhz indicates a thermal or power-policy limit.")
                    : ProfileField<bool>.Unavailable(Why("ProcessorPower", "Processor power information not read.")),
                IsElevated = ctx != null ? ProfileField<bool>.Detected(ctx.IsElevated, probe) : ProfileField<bool>.Unknown("No V4 device context."),
                IsRunningAsSystem = ctx != null ? ProfileField<bool>.Detected(ctx.IsRunningAsSystem, probe) : ProfileField<bool>.Unknown("No V4 device context."),
                HasActiveUserSession = ctx != null ? ProfileField<bool>.Detected(!string.IsNullOrWhiteSpace(ctx.ActiveUserSid), probe) : ProfileField<bool>.Unknown("No V4 device context."),
                HasPendingServicingReboot = ctx != null ? ProfileField<bool>.Detected(ctx.HasPendingServicingReboot, probe) : ProfileField<bool>.Unknown("No V4 device context.")
            };
        }

        private HardwareSnapshot? SafeSnapshot(bool force)
        {
            try { return _snapshotSource(force); } catch { return null; }
        }

        private DeviceOsContextSnapshot? SafeContext()
        {
            try { return _adapterSource()?.CaptureDeviceContext(); } catch { return null; }
        }

        private string? SafeToken()
        {
            try { return _changeSignal?.ComputeToken(); } catch { return null; }
        }

        private RuntimeConditionsSample SafeSample(DateTime now)
        {
            try { return _runtimeSource.Sample() ?? new RuntimeConditionsSample { SampledAtUtc = now }; }
            catch (Exception ex)
            {
                return new RuntimeConditionsSample
                {
                    SampledAtUtc = now,
                    Failures = new Dictionary<string, string>
                    {
                        ["Power"] = ex.Message, ["PowerScheme"] = ex.Message, ["PowerOverlay"] = ex.Message,
                        ["Memory"] = ex.Message, ["ProcessorPower"] = ex.Message
                    }
                };
            }
        }
    }

    /// <summary>Windows runtime sampler (read-only native queries; no registry or power-plan writes).</summary>
    public sealed class WindowsRuntimeConditionSource : IRuntimeConditionSource
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PROCESSOR_POWER_INFORMATION
        {
            public uint Number;
            public uint MaxMhz;
            public uint CurrentMhz;
            public uint MhzLimit;
            public uint MaxIdleState;
            public uint CurrentIdleState;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

        [DllImport("powrprof.dll")]
        private static extern uint PowerGetEffectiveOverlayScheme(out Guid effectiveOverlayGuid);

        [DllImport("powrprof.dll")]
        private static extern uint CallNtPowerInformation(int informationLevel, IntPtr inputBuffer, uint inputBufferLength, IntPtr outputBuffer, uint outputBufferLength);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr mem);

        private const int ProcessorInformation = 11;

        public RuntimeConditionsSample Sample()
        {
            var failures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (!OperatingSystem.IsWindows())
            {
                const string why = "Runtime sampling requires Windows.";
                return new RuntimeConditionsSample
                {
                    Failures = new Dictionary<string, string> { ["Power"] = why, ["PowerScheme"] = why, ["PowerOverlay"] = why, ["Memory"] = why, ["ProcessorPower"] = why }
                };
            }

            int? ac = null, battery = null;
            try
            {
                if (GetSystemPowerStatus(out var ps)) { ac = ps.ACLineStatus; battery = ps.BatteryLifePercent; }
                else failures["Power"] = $"GetSystemPowerStatus failed (Win32 error {Marshal.GetLastWin32Error()}).";
            }
            catch (Exception ex) { failures["Power"] = ex.Message; }

            string? scheme = null;
            try
            {
                if (PowerGetActiveScheme(IntPtr.Zero, out IntPtr ptr) == 0 && ptr != IntPtr.Zero)
                {
                    try { scheme = Marshal.PtrToStructure<Guid>(ptr).ToString(); }
                    finally { LocalFree(ptr); }
                }
                else failures["PowerScheme"] = "PowerGetActiveScheme returned no scheme.";
            }
            catch (Exception ex) { failures["PowerScheme"] = ex.Message; }

            string? overlay = null;
            bool overlayUnsupported = false;
            try
            {
                if (PowerGetEffectiveOverlayScheme(out Guid g) == 0) overlay = g.ToString();
                else failures["PowerOverlay"] = "PowerGetEffectiveOverlayScheme returned an error.";
            }
            catch (EntryPointNotFoundException) { overlayUnsupported = true; }
            catch (Exception ex) { failures["PowerOverlay"] = ex.Message; }

            long? avail = null;
            int? load = null;
            try
            {
                var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (GlobalMemoryStatusEx(ref ms))
                {
                    avail = ms.ullAvailPhys > long.MaxValue ? null : (long)ms.ullAvailPhys;
                    load = (int)ms.dwMemoryLoad;
                }
                else failures["Memory"] = $"GlobalMemoryStatusEx failed (Win32 error {Marshal.GetLastWin32Error()}).";
            }
            catch (Exception ex) { failures["Memory"] = ex.Message; }

            bool? limited = null;
            try
            {
                int count = Math.Max(1, Environment.ProcessorCount);
                int size = Marshal.SizeOf<PROCESSOR_POWER_INFORMATION>();
                IntPtr buf = Marshal.AllocHGlobal(size * count);
                try
                {
                    if (CallNtPowerInformation(ProcessorInformation, IntPtr.Zero, 0, buf, (uint)(size * count)) == 0)
                    {
                        bool any = false;
                        bool lim = false;
                        for (int i = 0; i < count; i++)
                        {
                            var info = Marshal.PtrToStructure<PROCESSOR_POWER_INFORMATION>(buf + i * size);
                            if (info.MaxMhz == 0) continue;
                            any = true;
                            if (info.MhzLimit > 0 && info.MhzLimit < info.MaxMhz) lim = true;
                        }
                        if (any) limited = lim;
                        else failures["ProcessorPower"] = "Processor power information reported no frequencies.";
                    }
                    else failures["ProcessorPower"] = "CallNtPowerInformation(ProcessorInformation) failed.";
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch (Exception ex) { failures["ProcessorPower"] = ex.Message; }

            return new RuntimeConditionsSample
            {
                SampledAtUtc = DateTime.UtcNow,
                AcLineStatus = ac,
                BatteryLifePercent = battery,
                ActivePowerSchemeId = scheme,
                ActivePowerModeOverlayId = overlay,
                PowerModeOverlayUnsupported = overlayUnsupported,
                AvailablePhysicalBytes = avail,
                MemoryLoadPercent = load,
                ProcessorFrequencyLimited = limited,
                Failures = failures
            };
        }
    }

    /// <summary>Cheap read-only change token for hardware and driver configuration (no WMI).</summary>
    public sealed class WindowsHardwareChangeSignal : IHardwareChangeSignal
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX buffer);

        public string? ComputeToken()
        {
            if (!OperatingSystem.IsWindows()) return null;
            var sb = new StringBuilder();
            sb.Append("lp=").Append(Environment.ProcessorCount).Append(';');

            try
            {
                using var cpu = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                sb.Append("cpu=").Append(cpu?.GetValue("ProcessorNameString")).Append(';');
            }
            catch { sb.Append("cpu=!;"); }

            try
            {
                var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                sb.Append("mem=").Append(GlobalMemoryStatusEx(ref ms) ? ms.ullTotalPhys : 0).Append(';');
            }
            catch { sb.Append("mem=!;"); }

            try
            {
                using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
                if (cls != null)
                {
                    foreach (var sub in cls.GetSubKeyNames().Where(n => Regex.IsMatch(n, @"^\d{4}$")).OrderBy(n => n, StringComparer.Ordinal))
                    {
                        try
                        {
                            using var k = cls.OpenSubKey(sub);
                            sb.Append("gpu").Append(sub).Append('=').Append(k?.GetValue("MatchingDeviceId")).Append('|').Append(k?.GetValue("DriverVersion")).Append(';');
                        }
                        catch { sb.Append("gpu").Append(sub).Append("=!;"); }
                    }
                }
            }
            catch { sb.Append("gpu=!;"); }

            try
            {
                foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase))
                {
                    long size = 0;
                    try { if (d.IsReady) size = d.TotalSize; } catch { }
                    sb.Append("vol").Append(d.Name).Append('=').Append(size).Append(';');
                }
            }
            catch { sb.Append("vol=!;"); }

            try
            {
                using var nt = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
                sb.Append("os=").Append(nt?.GetValue("CurrentBuild")).Append('.').Append(nt?.GetValue("UBR")).Append('|').Append(nt?.GetValue("EditionID")).Append(';');
            }
            catch { sb.Append("os=!;"); }

            return sb.ToString();
        }
    }
}
