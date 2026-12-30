using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace BiosOptimizer.Core.Implementations.Input
{
    public class InputOptimizerEngine
    {
        private static readonly Lazy<InputOptimizerEngine> _instance = new(() => new InputOptimizerEngine());
        public static InputOptimizerEngine Instance => _instance.Value;

        #region Win32 Constants & Interop

        public const uint SPI_GETMOUSESPEED = 0x0070;
        public const uint SPI_SETMOUSESPEED = 0x0071;
        public const uint SPI_GETMOUSE = 0x0003;
        public const uint SPI_SETMOUSE = 0x0004;
        public const uint SPI_GETMOUSETRAILS = 0x005E;
        public const uint SPI_SETMOUSETRAILS = 0x005D;
        public const uint SPI_GETSNAPTODEFBUTTON = 0x005F;
        public const uint SPI_SETSNAPTODEFBUTTON = 0x0060;
        public const uint SPI_GETKEYBOARDDELAY = 0x0016;
        public const uint SPI_SETKEYBOARDDELAY = 0x0017;
        public const uint SPI_GETKEYBOARDSPEED = 0x000A;
        public const uint SPI_SETKEYBOARDSPEED = 0x000B;

        public const uint SPIF_UPDATEINIFILE = 0x01;
        public const uint SPIF_SENDCHANGE = 0x02;

        public const uint RIDI_DEVICENAME = 0x20000007;
        public const uint RIDI_DEVICEINFO = 0x2000000b;

        [StructLayout(LayoutKind.Sequential)]
        public struct RAWINPUTDEVICELIST
        {
            public IntPtr hDevice;
            public uint dwType;
        }

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref int pvParam, uint fWinIni);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern bool SystemParametersInfo(uint uiAction, uint uiParam, int[] pvParam, uint fWinIni);

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetRawInputDeviceList(IntPtr pRawInputDeviceList, ref uint puiNumDevices, uint cbSize);

        [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
        public static extern uint GetRawInputDeviceInfo(IntPtr hDevice, uint uiCommand, IntPtr pData, ref uint pcbSize);

        [DllImport("user32.dll")]
        public static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", SetLastError = true)]
        public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
        private static extern uint XInputGetState14(uint dwUserIndex, IntPtr pState);

        [DllImport("xinput9_1_0.dll", EntryPoint = "XInputGetState")]
        private static extern uint XInputGetState91(uint dwUserIndex, IntPtr pState);

        #endregion

        private readonly object _lock = new();
        private WindowsMouseSettings? _originalMouseSettings;
        private WindowsKeyboardSettings? _originalKeyboardSettings;
        private List<InputDeviceInfo>? _cachedDevices;
        private DateTime _lastScanTime = DateTime.MinValue;

        private readonly List<InputProfile> _profiles = new();
        private InputProfile? _activeProfile;
        private string _lastForegroundProcess = string.Empty;

        public InputOptimizerEngine()
        {
            InitializeDefaultProfiles();
            BackupOriginalSettings();
        }

        public List<InputProfile> Profiles
        {
            get { lock (_lock) return new List<InputProfile>(_profiles); }
        }

        public InputProfile? ActiveProfile
        {
            get { lock (_lock) return _activeProfile; }
        }

        public void BackupOriginalSettings()
        {
            lock (_lock)
            {
                if (_originalMouseSettings == null)
                {
                    _originalMouseSettings = GetMouseSettings();
                }
                if (_originalKeyboardSettings == null)
                {
                    _originalKeyboardSettings = GetKeyboardSettings();
                }
            }
        }

        #region Device Detection (Real HID / RawInput / XInput)

        public List<InputDeviceInfo> ScanDevices(bool forceRefresh = false)
        {
            lock (_lock)
            {
                if (!forceRefresh && _cachedDevices != null && (DateTime.UtcNow - _lastScanTime).TotalSeconds < 10)
                {
                    return new List<InputDeviceInfo>(_cachedDevices);
                }

                var list = new List<InputDeviceInfo>();

                try
                {
                    var summary = InputDeviceResolver.ResolveConnectedDevices();
                    
                    // Add distinct physical mice
                    foreach (var m in summary.PhysicalMice)
                    {
                        list.Add(new InputDeviceInfo
                        {
                            DeviceType = InputDeviceType.Mouse,
                            Name = m.DeviceName,
                            Vendor = m.Manufacturer,
                            Product = m.DeviceName,
                            Vid = m.Vid,
                            Pid = m.Pid,
                            DevicePath = m.RawDevicePath,
                            IsConnected = true,
                            IsWireless = m.TransportType.Contains("Wireless") || m.TransportType.Contains("Bluetooth"),
                            Capabilities = m.TransportType
                        });
                    }

                    // Add distinct touchpads
                    foreach (var t in summary.Touchpads)
                    {
                        list.Add(new InputDeviceInfo
                        {
                            DeviceType = InputDeviceType.Touchpad,
                            Name = t.DeviceName,
                            Vendor = t.Manufacturer,
                            Product = t.DeviceName,
                            Vid = t.Vid,
                            Pid = t.Pid,
                            DevicePath = t.RawDevicePath,
                            IsConnected = true,
                            IsWireless = false,
                            Capabilities = t.TransportType
                        });
                    }

                    // Add distinct physical keyboards
                    foreach (var k in summary.PhysicalKeyboards)
                    {
                        list.Add(new InputDeviceInfo
                        {
                            DeviceType = InputDeviceType.Keyboard,
                            Name = k.DeviceName,
                            Vendor = k.Manufacturer,
                            Product = k.DeviceName,
                            Vid = k.Vid,
                            Pid = k.Pid,
                            DevicePath = k.RawDevicePath,
                            IsConnected = true,
                            IsWireless = k.TransportType.Contains("Wireless") || k.TransportType.Contains("Bluetooth"),
                            Capabilities = k.TransportType
                        });
                    }
                }
                catch
                {
                }

                if (list.Count == 0)
                {
                    uint numDevices = 0;
                    uint structSize = (uint)Marshal.SizeOf(typeof(RAWINPUTDEVICELIST));

                    GetRawInputDeviceList(IntPtr.Zero, ref numDevices, structSize);

                    if (numDevices > 0)
                    {
                        IntPtr pList = Marshal.AllocHGlobal((int)(structSize * numDevices));
                        try
                        {
                            if (GetRawInputDeviceList(pList, ref numDevices, structSize) != uint.MaxValue)
                            {
                                for (int i = 0; i < numDevices; i++)
                                {
                                    var dev = (RAWINPUTDEVICELIST)Marshal.PtrToStructure(
                                        new IntPtr(pList.ToInt64() + (i * structSize)), typeof(RAWINPUTDEVICELIST))!;

                                    uint nameSize = 0;
                                    GetRawInputDeviceInfo(dev.hDevice, RIDI_DEVICENAME, IntPtr.Zero, ref nameSize);
                                    string path = string.Empty;
                                    if (nameSize > 0)
                                    {
                                        IntPtr pName = Marshal.AllocHGlobal((int)(nameSize * 2));
                                        try
                                        {
                                            if (GetRawInputDeviceInfo(dev.hDevice, RIDI_DEVICENAME, pName, ref nameSize) != uint.MaxValue)
                                            {
                                                path = Marshal.PtrToStringAuto(pName) ?? string.Empty;
                                            }
                                        }
                                        finally
                                        {
                                            Marshal.FreeHGlobal(pName);
                                        }
                                    }

                                    var info = ParseDeviceInfo(dev.dwType, path);
                                    if (info != null && !list.Any(d => d.DevicePath.Equals(info.DevicePath, StringComparison.OrdinalIgnoreCase)))
                                    {
                                        list.Add(info);
                                    }
                                }
                            }
                        }
                        finally
                        {
                            Marshal.FreeHGlobal(pList);
                        }
                    }

                    // Check Touchpad
                    var touchpad = DetectTouchpad(list);
                    if (touchpad != null && !list.Any(d => d.DeviceType == InputDeviceType.Touchpad))
                    {
                        list.Add(touchpad);
                    }
                }

                // Check Gamepads via XInput
                var gamepads = DetectGamepads();
                list.AddRange(gamepads);

                _cachedDevices = list;
                _lastScanTime = DateTime.UtcNow;
                return list;
            }
        }

        private static InputDeviceInfo? ParseDeviceInfo(uint dwType, string path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            var dev = new InputDeviceInfo
            {
                DevicePath = path,
                IsConnected = true
            };

            if (dwType == 0) dev.DeviceType = InputDeviceType.Mouse;
            else if (dwType == 1) dev.DeviceType = InputDeviceType.Keyboard;
            else
            {
                if (path.Contains("ELAN", StringComparison.OrdinalIgnoreCase) || path.Contains("SYNAPTICS", StringComparison.OrdinalIgnoreCase) || path.Contains("Touchpad", StringComparison.OrdinalIgnoreCase))
                {
                    dev.DeviceType = InputDeviceType.Touchpad;
                }
                else
                {
                    return null; // Filter generic non-input HID collections
                }
            }

            // Extract VID & PID
            int vidIdx = path.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
            if (vidIdx >= 0 && path.Length >= vidIdx + 8)
            {
                dev.Vid = path.Substring(vidIdx + 4, 4).ToUpperInvariant();
            }

            int pidIdx = path.IndexOf("PID_", StringComparison.OrdinalIgnoreCase);
            if (pidIdx >= 0 && path.Length >= pidIdx + 8)
            {
                dev.Pid = path.Substring(pidIdx + 4, 4).ToUpperInvariant();
            }

            // Map Known Vendors
            dev.Vendor = ResolveVendor(dev.Vid, path);
            dev.Product = ResolveProduct(dev.Vendor, dev.Pid, dev.DeviceType);
            dev.Name = $"{dev.Vendor} {dev.Product}".Trim();

            if (path.Contains("WIRELESS", StringComparison.OrdinalIgnoreCase) || path.Contains("BLUETOOTH", StringComparison.OrdinalIgnoreCase) || path.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase))
            {
                dev.IsWireless = true;
            }

            return dev;
        }

        private static string ResolveVendor(string vid, string path)
        {
            return vid switch
            {
                "046D" => "Logitech",
                "1532" => "Razer",
                "1B1C" => "Corsair",
                "1038" => "SteelSeries",
                "045E" => "Microsoft",
                "04D9" => "Holtek",
                "048D" => "ITE Tech",
                "093A" => "PixArt",
                "04F2" => "Chicony",
                "06CB" => "Synaptics",
                "04F3" => "ELAN",
                _ => path.Contains("ELAN", StringComparison.OrdinalIgnoreCase) ? "ELAN Microelectronics" :
                     path.Contains("SYN", StringComparison.OrdinalIgnoreCase) ? "Synaptics" :
                     path.Contains("MSFT", StringComparison.OrdinalIgnoreCase) ? "Microsoft" : "Standard HID"
            };
        }

        private static string ResolveProduct(string vendor, string pid, InputDeviceType type)
        {
            if (vendor == "Logitech")
            {
                return pid switch
                {
                    "C08B" => "G502 HERO Gaming Mouse",
                    "C077" => "Optical Mouse",
                    "C52B" => "Unifying Receiver",
                    "C539" => "LIGHTSPEED Wireless Receiver",
                    _ => type == InputDeviceType.Mouse ? "Gaming Mouse" : "Gaming Keyboard"
                };
            }
            if (vendor == "Razer")
            {
                return type == InputDeviceType.Mouse ? "DeathAdder / Viper Mouse" : "Huntsman / BlackWidow Keyboard";
            }
            if (vendor == "ELAN" || vendor.Contains("ELAN", StringComparison.OrdinalIgnoreCase))
            {
                return "Precision Touchpad";
            }
            if (vendor == "Synaptics")
            {
                return "Touchpad Driver";
            }
            return type == InputDeviceType.Mouse ? "Optical Pointer" : "Standard PS/2 / USB Keyboard";
        }

        private static InputDeviceInfo? DetectTouchpad(List<InputDeviceInfo> existing)
        {
            bool hasPrecisionTouchpad = false;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\PrecisionTouchPad\Status");
                if (key != null && key.GetValue("Enabled") is int enabled && enabled == 1)
                {
                    hasPrecisionTouchpad = true;
                }
            }
            catch { }

            if (hasPrecisionTouchpad)
            {
                return new InputDeviceInfo
                {
                    DeviceType = InputDeviceType.Touchpad,
                    Name = "Windows Precision Touchpad",
                    Vendor = "Microsoft",
                    Product = "Precision Touchpad",
                    Capabilities = "Multi-touch Gestures, Hardware Palm Rejection",
                    IsConnected = true
                };
            }

            var touchpadEntry = existing.FirstOrDefault(d => d.DeviceType == InputDeviceType.Touchpad);
            return touchpadEntry;
        }

        private static List<InputDeviceInfo> DetectGamepads()
        {
            var list = new List<InputDeviceInfo>();
            for (uint i = 0; i < 4; i++)
            {
                IntPtr pState = Marshal.AllocHGlobal(16);
                try
                {
                    uint res = 1;
                    try { res = XInputGetState14(i, pState); }
                    catch { try { res = XInputGetState91(i, pState); } catch { } }

                    if (res == 0) // ERROR_SUCCESS
                    {
                        list.Add(new InputDeviceInfo
                        {
                            DeviceType = InputDeviceType.Gamepad,
                            Name = $"XInput Controller {i + 1}",
                            Vendor = "Microsoft / Xbox Compatible",
                            Product = $"Controller Slot {i + 1}",
                            Capabilities = "XInput 1.4 Analog Triggers, Dual Rumble",
                            IsConnected = true
                        });
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(pState);
                }
            }
            return list;
        }

        #endregion

        public WindowsMouseSettings GetMouseSettings()
        {
            var settings = new WindowsMouseSettings();
            try
            {
                int speed = 10;
                if (SystemParametersInfo(SPI_GETMOUSESPEED, 0, ref speed, 0))
                {
                    settings.PointerSpeed = speed;
                }

                int[] mouseArr = new int[3];
                if (SystemParametersInfo(SPI_GETMOUSE, 0, mouseArr, 0))
                {
                    settings.MouseThreshold1 = mouseArr[0];
                    settings.MouseThreshold2 = mouseArr[1];
                    settings.MouseSpeedVal = mouseArr[2];
                    settings.AccelerationEnabled = mouseArr[2] > 0;
                }

                int trails = 0;
                if (SystemParametersInfo(SPI_GETMOUSETRAILS, 0, ref trails, 0))
                {
                    settings.MouseTrails = trails;
                }

                int snap = 0;
                if (SystemParametersInfo(SPI_GETSNAPTODEFBUTTON, 0, ref snap, 0))
                {
                    settings.SnapToDefault = snap != 0;
                }

                using var key = Registry.CurrentUser.OpenSubKey(@"Control Panel\Mouse");
                if (key != null)
                {
                    string ep = key.GetValue("MouseSpeed")?.ToString() ?? "0";
                    settings.EnhancedPrecisionEnabled = ep == "1" || ep == "2";
                }
            }
            catch { }

            return settings;
        }

        public InputOptimizationResult SetPointerSpeed(int speed) => new() { Success = false, SettingName = "Pointer Speed", Message = BiosOptimizer.Core.V4.Architecture.SharedAggregateStates.AdaptiveEnginePendingMessage };
        public InputOptimizationResult SetMouseAcceleration(bool enable) => new() { Success = false, SettingName = "Mouse Acceleration", Message = BiosOptimizer.Core.V4.Architecture.SharedAggregateStates.AdaptiveEnginePendingMessage };
        public InputOptimizationResult SetMouseTrails(int trails) => new() { Success = false, SettingName = "Mouse Trails", Message = BiosOptimizer.Core.V4.Architecture.SharedAggregateStates.AdaptiveEnginePendingMessage };
        public InputOptimizationResult SetSnapToDefault(bool enable) => new() { Success = false, SettingName = "Snap to Default Button", Message = BiosOptimizer.Core.V4.Architecture.SharedAggregateStates.AdaptiveEnginePendingMessage };

        public WindowsKeyboardSettings GetKeyboardSettings()
        {
            var settings = new WindowsKeyboardSettings();
            try
            {
                int delay = 1;
                if (SystemParametersInfo(SPI_GETKEYBOARDDELAY, 0, ref delay, 0))
                {
                    settings.KeyboardDelay = delay;
                }

                int speed = 31;
                if (SystemParametersInfo(SPI_GETKEYBOARDSPEED, 0, ref speed, 0))
                {
                    settings.KeyboardRepeatSpeed = speed;
                }
            }
            catch { }

            return settings;
        }

        public InputOptimizationResult SetKeyboardDelay(int delay) => new() { Success = false, SettingName = "Keyboard Delay", Message = BiosOptimizer.Core.V4.Architecture.SharedAggregateStates.AdaptiveEnginePendingMessage };
        public InputOptimizationResult SetKeyboardRepeatSpeed(int speed) => new() { Success = false, SettingName = "Keyboard Repeat Speed", Message = BiosOptimizer.Core.V4.Architecture.SharedAggregateStates.AdaptiveEnginePendingMessage };

        private void InitializeDefaultProfiles() => _profiles.Clear();

        public void ApplyProfile(InputProfile profile) { }
        public bool UpdateForegroundProfile() => false;

        public void RestoreOriginalSettings()
        {
            lock (_lock)
            {
                if (_originalMouseSettings != null)
                {
                    SystemParametersInfo(SPI_SETMOUSESPEED, 0, (IntPtr)Math.Clamp(_originalMouseSettings.PointerSpeed, 1, 20), SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
                    int[] mouseArr = _originalMouseSettings.AccelerationEnabled ? new[] { 6, 10, 1 } : new[] { 0, 0, 0 };
                    SystemParametersInfo(SPI_SETMOUSE, 0, mouseArr, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
                    SystemParametersInfo(SPI_SETMOUSETRAILS, (uint)Math.Max(0, _originalMouseSettings.MouseTrails), IntPtr.Zero, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
                    SystemParametersInfo(SPI_SETSNAPTODEFBUTTON, _originalMouseSettings.SnapToDefault ? 1u : 0u, IntPtr.Zero, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
                }
                if (_originalKeyboardSettings != null)
                {
                    SystemParametersInfo(SPI_SETKEYBOARDDELAY, (uint)Math.Clamp(_originalKeyboardSettings.KeyboardDelay, 0, 3), IntPtr.Zero, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
                    SystemParametersInfo(SPI_SETKEYBOARDSPEED, (uint)Math.Clamp(_originalKeyboardSettings.KeyboardRepeatSpeed, 0, 31), IntPtr.Zero, SPIF_UPDATEINIFILE | SPIF_SENDCHANGE);
                }
                foreach (var p in _profiles) p.IsActive = false;
                _activeProfile = null;
            }
        }
    }
}
