#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.Input;
using BiosOptimizer.Core.Interfaces;

namespace ErrorOptimizerPrototypeHost.Services;

public sealed class InputLatencyTestResult
{
    public int DurationSeconds { get; set; }
    public bool HasInput { get; set; }
    public bool Cancelled { get; set; }
    public int Samples { get; set; }
    public double? AvgIntervalMs { get; set; }
    public int? PollingHz { get; set; }
    public double? JitterMs { get; set; }
    public double? P99SpikeMs { get; set; }
    public double? TimerResolutionMs { get; set; }
    public string Message { get; set; } = string.Empty;

    // Advanced V4 Raw Input & Motion / Aim-Shake Diagnostics
    public RawInputDiagnosticReportDto? Report { get; set; }
    public AimShakeDiagnosticResult? AimShake { get; set; }
}

/// <summary>
/// Interactive desktop-session Win32 <c>HWND_MESSAGE</c> passive Raw Input (<c>WM_INPUT</c>) collector
/// using <c>GetRawInputBuffer</c> + <c>GetRawInputData</c> with high-resolution <c>QueryPerformanceCounter</c> timestamps
/// for both Mouse (0x01/0x02) and Keyboard (0x01/0x06), per-device handle attribution, and motion stability analysis.
/// Strictly passive: never injects, hooks, modifies, or suppresses user input.
/// </summary>
public sealed class InputLatencySampler : IDisposable
{
    private const int WM_INPUT = 0x00FF;
    private const int WM_QUIT = 0x0012;
    private const int WM_CLOSE = 0x0010;
    private const uint RIDEV_INPUTSINK = 0x00000100;
    private const uint RIDEV_REMOVE = 0x00000001;
    private const uint RID_INPUT = 0x10000003;
    private const uint RIDI_DEVICENAME = 0x20000007;
    private const uint RIM_TYPEMOUSE = 0;
    private const uint RIM_TYPEKEYBOARD = 1;
    private static readonly IntPtr HWND_MESSAGE = new(-3);

    private readonly object _lock = new();
    private CancellationTokenSource? _activeCts;
    private bool _disposed;

    public bool IsRunning
    {
        get { lock (_lock) return _activeCts != null && !_activeCts.IsCancellationRequested; }
    }

    public bool CancelCurrentTest()
    {
        lock (_lock)
        {
            if (_activeCts == null) return false;
            try { _activeCts.Cancel(); } catch { }
            return true;
        }
    }

    public async Task<InputLatencyTestResult> RunSamplingAsync(
        int durationSeconds,
        CancellationToken outerCt = default,
        bool includeKeyboard = true)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        int clampedSeconds = durationSeconds switch
        {
            3 or 5 or 10 or 30 => durationSeconds,
            _ => Math.Clamp(durationSeconds, 1, 60)
        };

        CancellationTokenSource runCts;
        lock (_lock)
        {
            _activeCts?.Cancel();
            _activeCts?.Dispose();
            _activeCts = CancellationTokenSource.CreateLinkedTokenSource(outerCt);
            runCts = _activeCts;
        }

        double? timerResMs = ReadTimerResolutionMs();

        try
        {
            var tcs = new TaskCompletionSource<InputLatencyTestResult>(TaskCreationOptions.RunContinuationsAsynchronously);

            var thread = new Thread(() =>
            {
                try
                {
                    var res = CaptureRawSamplesOnMessageThread(clampedSeconds, timerResMs, includeKeyboard, runCts.Token);
                    tcs.TrySetResult(res);
                }
                catch (Exception ex)
                {
                    tcs.TrySetException(ex);
                }
            })
            {
                IsBackground = true,
                Name = "EO-RawInputSampler"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_activeCts, runCts))
                {
                    _activeCts.Dispose();
                    _activeCts = null;
                }
            }
        }
    }

    private static InputLatencyTestResult CaptureRawSamplesOnMessageThread(
        int durationSeconds,
        double? timerResMs,
        bool includeKeyboard,
        CancellationToken ct)
    {
        QueryPerformanceFrequency(out long qpcFreq);
        if (qpcFreq <= 0) qpcFreq = Stopwatch.Frequency;
        double ticksPerMs = qpcFreq / 1000.0;
        double ticksPerUs = qpcFreq / 1_000_000.0;

        var packets = new List<RawInputPacketSample>(8192);
        var prevQpcByHandle = new Dictionary<string, long>();
        var devNameCache = new Dictionary<IntPtr, string>();
        var deviceSummary = InputDeviceResolver.ResolveConnectedDevices();

        string ResolveHandleName(IntPtr hDev, bool isMouse)
        {
            if (hDev == IntPtr.Zero) return isMouse ? "Generic Mouse" : "Generic Keyboard";
            if (devNameCache.TryGetValue(hDev, out var cached)) return cached;

            string handleStr = hDev.ToString();
            var matched = deviceSummary.AllDevices.FirstOrDefault(d => string.Equals(d.DeviceId, handleStr, StringComparison.OrdinalIgnoreCase));
            if (matched != null && !string.IsNullOrWhiteSpace(matched.DeviceName))
            {
                devNameCache[hDev] = matched.DeviceName;
                return matched.DeviceName;
            }

            uint chars = 0;
            GetRawInputDeviceInfo(hDev, RIDI_DEVICENAME, IntPtr.Zero, ref chars);
            string resolved = isMouse ? "HID Mouse" : "HID Keyboard";
            if (chars > 0)
            {
                IntPtr buf = Marshal.AllocHGlobal((int)chars * 2);
                try
                {
                    if (GetRawInputDeviceInfo(hDev, RIDI_DEVICENAME, buf, ref chars) != unchecked((uint)-1))
                    {
                        string rawName = Marshal.PtrToStringAuto(buf) ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(rawName))
                            resolved = rawName.Length > 48 ? rawName[..48] : rawName;
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            devNameCache[hDev] = resolved;
            return resolved;
        }

        string className = $"EO_RawInputMsgWin_{Guid.NewGuid():N}";
        IntPtr hwnd = IntPtr.Zero;
        bool registeredRaw = false;
        IntPtr hInstance = GetModuleHandle(null);
        WndProcDelegate? wndProcDelegate = null;
        int rawInputBufSize = 256;
        IntPtr rawInputBuf = Marshal.AllocHGlobal(rawInputBufSize);

        uint nativeThreadId = GetCurrentThreadId();
        using var cancelReg = ct.Register(() =>
        {
            try { PostThreadMessage(nativeThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch { }
        });

        try
        {
            wndProcDelegate = (hWnd, msg, wParam, lParam) =>
            {
                if (msg == WM_INPUT)
                {
                    QueryPerformanceCounter(out long enterQpc);
                    uint pcbSize = 0;
                    uint hdrSize = (uint)Marshal.SizeOf<RAWINPUTHEADER>();
                    GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref pcbSize, hdrSize);
                    if (pcbSize > 0 && pcbSize <= 4096)
                    {
                        if (pcbSize > rawInputBufSize)
                        {
                            Marshal.FreeHGlobal(rawInputBuf);
                            rawInputBufSize = (int)pcbSize;
                            rawInputBuf = Marshal.AllocHGlobal(rawInputBufSize);
                        }

                        uint readBytes = pcbSize;
                        if (GetRawInputData(lParam, RID_INPUT, rawInputBuf, ref readBytes, hdrSize) == pcbSize)
                        {
                            var hdr = Marshal.PtrToStructure<RAWINPUTHEADER>(rawInputBuf);
                            QueryPerformanceCounter(out long exitQpc);
                            double dispatchUs = Math.Max(0, (exitQpc - enterQpc) / ticksPerUs);

                            if (hdr.dwType == RIM_TYPEMOUSE || hdr.dwType == RIM_TYPEKEYBOARD)
                            {
                                bool isMouse = hdr.dwType == RIM_TYPEMOUSE;
                                int dx = 0, dy = 0;
                                ushort flags = 0;
                                if (isMouse && readBytes >= hdrSize + Marshal.SizeOf<RAWMOUSE_DATA>())
                                {
                                    var m = Marshal.PtrToStructure<RAWMOUSE_DATA>(IntPtr.Add(rawInputBuf, (int)hdrSize));
                                    dx = m.lLastX;
                                    dy = m.lLastY;
                                    flags = m.usFlags;
                                }

                                string hKey = $"{(isMouse ? "M" : "K")}_{hdr.hDevice}";
                                double intervalMs = prevQpcByHandle.TryGetValue(hKey, out long prev) && enterQpc > prev
                                    ? (enterQpc - prev) / ticksPerMs
                                    : 0.0;
                                prevQpcByHandle[hKey] = enterQpc;

                                if (packets.Count < 120_000)
                                {
                                    packets.Add(new RawInputPacketSample
                                    {
                                        QpcTicks = enterQpc,
                                        IntervalFromPrevMs = intervalMs,
                                        DispatchLatencyUs = dispatchUs,
                                        DeviceHandle = hdr.hDevice.ToString(),
                                        DeviceName = ResolveHandleName(hdr.hDevice, isMouse),
                                        IsMouse = isMouse,
                                        IsKeyboard = !isMouse,
                                        Dx = dx,
                                        Dy = dy,
                                        RawFlags = flags
                                    });
                                }
                            }
                        }
                    }
                }
                return DefWindowProc(hWnd, msg, wParam, lParam);
            };

            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(wndProcDelegate),
                hInstance = hInstance,
                lpszClassName = className
            };

            if (RegisterClassEx(ref wc) == 0)
            {
                return new InputLatencyTestResult
                {
                    DurationSeconds = durationSeconds,
                    TimerResolutionMs = timerResMs,
                    Message = $"RegisterClassEx failed (Win32={Marshal.GetLastWin32Error()})."
                };
            }

            hwnd = CreateWindowEx(0, className, className, 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                return new InputLatencyTestResult
                {
                    DurationSeconds = durationSeconds,
                    TimerResolutionMs = timerResMs,
                    Message = $"CreateWindowEx(HWND_MESSAGE) failed (Win32={Marshal.GetLastWin32Error()})."
                };
            }

            var ridList = new List<RAWINPUTDEVICE>
            {
                new() { usUsagePage = 0x01, usUsage = 0x02, dwFlags = RIDEV_INPUTSINK, hwndTarget = hwnd }
            };
            if (includeKeyboard)
            {
                ridList.Add(new RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x06, dwFlags = RIDEV_INPUTSINK, hwndTarget = hwnd });
            }

            registeredRaw = RegisterRawInputDevices(ridList.ToArray(), (uint)ridList.Count, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            if (!registeredRaw)
            {
                return new InputLatencyTestResult
                {
                    DurationSeconds = durationSeconds,
                    TimerResolutionMs = timerResMs,
                    Message = $"RegisterRawInputDevices failed (Win32={Marshal.GetLastWin32Error()})."
                };
            }

            using var durationTimer = new System.Threading.Timer(_ =>
            {
                try { PostThreadMessage(nativeThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero); } catch { }
            }, null, TimeSpan.FromSeconds(durationSeconds), Timeout.InfiniteTimeSpan);

            while (!ct.IsCancellationRequested && GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        finally
        {
            if (registeredRaw)
            {
                try
                {
                    var remList = new List<RAWINPUTDEVICE>
                    {
                        new() { usUsagePage = 0x01, usUsage = 0x02, dwFlags = RIDEV_REMOVE, hwndTarget = IntPtr.Zero }
                    };
                    if (includeKeyboard)
                        remList.Add(new RAWINPUTDEVICE { usUsagePage = 0x01, usUsage = 0x06, dwFlags = RIDEV_REMOVE, hwndTarget = IntPtr.Zero });

                    RegisterRawInputDevices(remList.ToArray(), (uint)remList.Count, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
                }
                catch { }
            }

            if (hwnd != IntPtr.Zero)
            {
                try { PostMessage(hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); } catch { }
                try { DestroyWindow(hwnd); } catch { }
            }

            try { UnregisterClass(className, hInstance); } catch { }
            if (rawInputBuf != IntPtr.Zero) Marshal.FreeHGlobal(rawInputBuf);
            GC.KeepAlive(wndProcDelegate);
        }

        var report = RawInputDiagnosticAnalyzer.AnalyzeCapture(packets, durationSeconds, timerResMs, ct.IsCancellationRequested);
        if (ct.IsCancellationRequested)
        {
            return new InputLatencyTestResult
            {
                DurationSeconds = durationSeconds,
                Cancelled = true,
                Samples = packets.Count,
                TimerResolutionMs = timerResMs,
                Report = report,
                Message = report.Message
            };
        }

        bool isWireless = deviceSummary.PhysicalMice.Any(m =>
            m.TransportType.Contains("Wireless", StringComparison.OrdinalIgnoreCase) ||
            m.TransportType.Contains("Bluetooth", StringComparison.OrdinalIgnoreCase));

        var coreStats = BiosOptimizer.Core.Implementations.InputOptimizerEngine.Instance.AnalyzeRawInputTimingSamples(
            packets.Where(p => p.IsMouse && p.IntervalFromPrevMs > 0).Select(p => p.IntervalFromPrevMs),
            durationSeconds);

        var aimShake = BiosOptimizer.Core.Implementations.InputOptimizerEngine.Instance.EvaluateAimShakeFactors(
            coreStats,
            timerResMs,
            isWireless,
            report.MotionStability,
            dpcReport: null,
            frameMetrics: null);

        return new InputLatencyTestResult
        {
            DurationSeconds = durationSeconds,
            HasInput = report.Status == "MEASURED",
            Samples = packets.Count,
            AvgIntervalMs = report.MeanIntervalMs.HasValue ? Math.Round(report.MeanIntervalMs.Value, 2) : null,
            PollingHz = report.EstimatedPollingHz.HasValue ? (int)Math.Round(report.EstimatedPollingHz.Value) : null,
            JitterMs = report.StdDevJitterMs.HasValue ? Math.Round(report.StdDevJitterMs.Value, 2) : null,
            P99SpikeMs = report.P99IntervalMs.HasValue ? Math.Round(report.P99IntervalMs.Value, 2) : null,
            TimerResolutionMs = timerResMs,
            Report = report,
            AimShake = aimShake,
            Message = report.Message
        };
    }

    private static double? ReadTimerResolutionMs()
    {
        try
        {
            if (NtQueryTimerResolution(out _, out _, out uint current100Ns) == 0 && current100Ns > 0)
                return Math.Round(current100Ns / 10_000.0, 2);
        }
        catch { }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelCurrentTest();
        lock (_lock)
        {
            _activeCts?.Dispose();
            _activeCts = null;
        }
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int pt_x;
        public int pt_y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct RAWMOUSE_DATA
    {
        [FieldOffset(0)] public ushort usFlags;
        [FieldOffset(4)] public uint ulButtons;
        [FieldOffset(8)] public uint ulRawButtons;
        [FieldOffset(12)] public int lLastX;
        [FieldOffset(16)] public int lLastY;
        [FieldOffset(20)] public uint ulExtraInformation;
    }

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassEx([In] ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClass(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage([In] ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessage([In] ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint idThread, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(
        [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] RAWINPUTDEVICE[] pRawInputDevices,
        uint uiNumDevices,
        uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(
        IntPtr hRawInput,
        uint uiCommand,
        IntPtr pData,
        ref uint pcbSize,
        uint cbSizeHeader);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, IntPtr pData, ref uint pcbSize);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll")]
    private static extern bool QueryPerformanceCounter(out long lpPerformanceCount);

    [DllImport("kernel32.dll")]
    private static extern bool QueryPerformanceFrequency(out long lpFrequency);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryTimerResolution(out uint minimumResolution, out uint maximumResolution, out uint currentResolution);
}
