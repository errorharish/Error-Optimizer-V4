#nullable enable
using System;
using System.Collections.Generic;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.Emulator
{
    public sealed record EmulatorPerformanceTweakDefinition(
        string TweakId,
        int OriginalOrder,
        string Key,
        string RecommendedValue,
        EmulatorTweakMechanism Mechanism,
        string Namespace,
        string Category,
        string Description,
        bool RequiresRestart,
        bool Reversible,
        bool CompatibleByDefault,
        string CompatibilityNote,
        int MinAndroidSdk = 17,
        bool VendorProprietaryKey = false,
        string RequiredOemHint = "");

    /// <summary>
    /// Exact 83-tweak performance catalogue extracted from Bluestucks Optimizer.exe (Program.PerformanceCommands),
    /// enriched with Android namespace resolution, compatibility flags, restart requirements, and rollback metadata.
    /// </summary>
    public static class EmulatorPerformanceCatalog
    {
        public static IReadOnlyList<EmulatorPerformanceTweakDefinition> All { get; } = BuildCatalogue();

        /// <summary>
        /// Reproduces the original EXE's IsSystemProperty(key) rule cleanly.
        /// </summary>
        public static bool IsSystemPropertyKey(string key)
        {
            return key.Contains('.', StringComparison.Ordinal) ||
                   key.StartsWith("ro", StringComparison.Ordinal) ||
                   key.StartsWith("debug", StringComparison.Ordinal) ||
                   key.StartsWith("persist", StringComparison.Ordinal) ||
                   key.StartsWith("hwui", StringComparison.Ordinal) ||
                   key.StartsWith("media", StringComparison.Ordinal) ||
                   key.StartsWith("wifi", StringComparison.Ordinal) ||
                   key.StartsWith("video", StringComparison.Ordinal) ||
                   key.StartsWith("boot", StringComparison.Ordinal) ||
                   key.StartsWith("htc", StringComparison.Ordinal) ||
                   key.StartsWith("touch", StringComparison.Ordinal) ||
                   key.StartsWith("windowsmgr", StringComparison.Ordinal) ||
                   key.StartsWith("dev", StringComparison.Ordinal);
        }

        public static (EmulatorTweakMechanism Mechanism, string Namespace) ResolveMechanismAndNamespace(string key)
        {
            if (IsSystemPropertyKey(key))
            {
                bool isReadOnly = key.StartsWith("ro.", StringComparison.OrdinalIgnoreCase);
                return (isReadOnly ? EmulatorTweakMechanism.ReadOnlyProperty : EmulatorTweakMechanism.SystemProperty, "prop");
            }

            // Android 4.2+ stores window/transition/animator scales in Settings.Global
            if (key.Equals("window_animation_scale", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("animator_duration_scale", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("transition_animation_scale", StringComparison.OrdinalIgnoreCase))
            {
                return (EmulatorTweakMechanism.AndroidSettingsGlobal, "global");
            }

            if (key.Contains("refresh", StringComparison.Ordinal) ||
                key.Contains("animation", StringComparison.Ordinal) ||
                key.Contains("rotation", StringComparison.Ordinal) ||
                key.Contains("speed", StringComparison.Ordinal))
            {
                return (EmulatorTweakMechanism.AndroidSettingsSystem, "system");
            }

            if (key.Contains("timeout", StringComparison.Ordinal) ||
                key.Contains("game_mode", StringComparison.Ordinal))
            {
                return (EmulatorTweakMechanism.AndroidSettingsSecure, "secure");
            }

            return (EmulatorTweakMechanism.AndroidSettingsGlobal, "global");
        }

        private static IReadOnlyList<EmulatorPerformanceTweakDefinition> BuildCatalogue()
        {
            var specs = new (string Key, string Value, string Category, string Desc, bool Restart)[]
            {
                ("window_animation_scale", "0", "UI & Animations", "Disable Android window transition animations.", false),
                ("animator_duration_scale", "0", "UI & Animations", "Disable Android view animator durations for instant UI response.", false),
                ("transition_animation_scale", "0", "UI & Animations", "Disable activity transition animations.", false),
                ("windowsmgr.max_events_per_sec", "440", "Input & Touch", "Raise WindowManager maximum input events processed per second.", true),
                ("ro.max.fling_velocity", "12000", "Input & Touch", "Set maximum touch fling velocity threshold.", true),
                ("ro.min.fling_velocity", "8000", "Input & Touch", "Set minimum touch fling velocity threshold.", true),
                ("debug.sf.nobootanimation", "1", "Boot & System", "Suppress Android boot animation frames.", true),
                ("ro.config.hw_quickpoweron", "true", "Boot & System", "Enable quick power-on hint property.", true),
                ("persist.sys.shutdown.mode", "hibernate", "Boot & System", "Configure persistent shutdown mode to hibernate.", true),
                ("persist.sys.purgeable_assets", "1", "Memory & Kernel", "Allow purging reclaimable bitmap assets under memory pressure.", true),
                ("debug.performance.tuning", "1", "Performance & FPS", "Enable Android runtime performance tuning hint.", false),
                ("persist.sys.NV_FPSLIMIT", "440", "Graphics & FPS", "Raise NVIDIA/BlueStacks legacy FPS ceiling property.", true),
                ("game_mode_enabled", "true", "Game Mode", "Enable Android secure game mode flag.", false),
                ("peak_refresh_rate", "440", "Display & FPS", "Request highest display peak refresh rate.", false),
                ("game_processor_boost", "1", "Game Mode", "Enable game processor boost global flag.", false),
                ("game_gpu_boost", "1", "Game Mode", "Enable game GPU boost global flag.", false),
                ("gamemode_fps", "440", "Game Mode", "Set gamemode FPS target key.", false),
                ("gamemode_gpu", "2", "Game Mode", "Set gamemode GPU performance profile.", false),
                ("gamemode_processor", "2", "Game Mode", "Set gamemode processor performance profile.", false),
                ("game_audio_focus_mode", "3", "Audio & Game Mode", "Configure game audio focus behavior.", false),
                ("game_mode_cpu_performance", "performance", "Game Mode", "Set game mode CPU governor/tier preference.", false),
                ("game_mode_gpu_render_mode", "performance", "Game Mode", "Set game mode GPU render preference.", false),
                ("game_mode_max_framerate", "440", "Game Mode", "Set game mode maximum framerate ceiling.", false),
                ("game_mode_max_power_consumption", "high", "Game Mode", "Allow maximum game mode power tier.", false),
                ("net.tcp.buffersize.default", "4096,87380,256960,4096,16384,256960", "Network", "Tune default TCP socket buffer thresholds.", false),
                ("net.tcp.buffersize.wifi", "4096,87380,256960,4096,16384,256960", "Network", "Tune Wi-Fi TCP socket buffer thresholds.", false),
                ("net.tcp.buffersize.umts", "4096,87380,256960,4096,16384,256960", "Network", "Tune UMTS TCP socket buffer thresholds.", false),
                ("debug.sf.hw", "1", "Graphics & Rendering", "Enable SurfaceFlinger hardware composition.", true),
                ("debug.egl.hw", "1", "Graphics & Rendering", "Enable hardware OpenGL ES EGL path.", true),
                ("debug.egl.swapinterval", "0", "Graphics & Rendering", "Disable EGL swap interval vsync wait.", true),
                ("debug.sf.latch_unsignaled", "1", "Graphics & Rendering", "Allow SurfaceFlinger to latch unsignaled frames early.", true),
                ("debug.enabletr", "true", "Graphics & Rendering", "Enable texture rendering optimization flag.", true),
                ("debug.qctwa.preservebuf", "1", "Graphics & Rendering", "Preserve EGL graphics buffers between frames.", true),
                ("dev.pm.dyn_samplingrate", "1", "Input & Touch", "Enable dynamic input sampling rate.", true),
                ("video.accelerate.hw", "1", "Media & Video", "Enable hardware-accelerated video decoding.", true),
                ("debug.overlayui.enable", "1", "Graphics & Rendering", "Enable hardware overlay UI acceleration.", true),
                ("debug.egl.profiler", "1", "Graphics & Rendering", "Enable EGL frame profiler hook.", true),
                ("debug.composition.type", "gpu", "Graphics & Rendering", "Force GPU compositor pipeline.", true),
                ("persist.sys.composition.type", "gpu", "Graphics & Rendering", "Persist GPU compositor pipeline setting.", true),
                ("hw3d.force", "1", "Graphics & Rendering", "Force 3D hardware acceleration.", true),
                ("ro.product.gpu.driver", "1", "Graphics & Rendering", "Read-only GPU driver acceleration property.", true),
                ("persist.sys.use_16bpp_alpha", "1", "Graphics & Rendering", "Use 16-bit alpha blending surfaces.", true),
                ("hwui.render_dirty_regions", "false", "Graphics & Rendering", "Disable partial dirty-region HWUI caching.", true),
                ("hwui.disable_vsync", "true", "Graphics & Rendering", "Disable HWUI UI-thread vsync throttling.", true),
                ("ro.media.enc.jpeg.quality", "100", "Media & Video", "Read-only JPEG encoder quality cap.", true),
                ("ro.media.enc.hprof.vid.bps", "8000000", "Media & Video", "Read-only high-profile video encoder bitrate.", true),
                ("ro.media.enc.hprof.vid.fps", "90", "Media & Video", "Read-only high-profile video encoder FPS.", true),
                ("ro.media.dec.jpeg.memcap", "8000000", "Media & Video", "Read-only JPEG decoder memory limit.", true),
                ("media.stagefright.enable-player", "true", "Media & Video", "Enable Stagefright hardware player pipeline.", true),
                ("media.stagefright.enable-meta", "true", "Media & Video", "Enable Stagefright metadata parser.", true),
                ("media.stagefright.enable-scan", "true", "Media & Video", "Enable Stagefright media scanner.", true),
                ("media.stagefright.enable-http", "true", "Media & Video", "Enable Stagefright HTTP streaming support.", true),
                ("media.stagefright.enable-rtsp", "true", "Media & Video", "Enable Stagefright RTSP streaming support.", true),
                ("ro.ril.enable.amr.wideband", "1", "Audio & Telephony", "Read-only AMR wideband codec property.", true),
                ("ro.config.hw_fast_dormancy", "1", "Network & Power", "Read-only radio fast dormancy flag.", true),
                ("wifi.supplicant_scan_interval", "180", "Network", "Reduce background Wi-Fi supplicant polling interval (180s).", true),
                ("pm.sleep_mode", "1", "Power & System", "Configure Android power-management sleep mode.", true),
                ("ro.ril.disable.power.collapse", "0", "Power & System", "Read-only RIL power collapse flag.", true),
                ("persist.cust.tel.eons", "1", "Telephony", "Persistent carrier EONS property.", true),
                ("debug.sf.highfps", "1", "Graphics & FPS", "Enable high-FPS SurfaceFlinger mode.", true),
                ("ro.surface_flinger.running_without_sync", "1", "Graphics & FPS", "Read-only SurfaceFlinger unsynchronized rendering hint.", true),
                ("persist.sys.ui.touch_delay", "0", "Input & Touch", "Remove persistent UI touch dispatch delay.", true),
                ("persist.sys.refresh_rate", "440", "Display & FPS", "Set persistent refresh rate override.", true),
                ("ro.force.fps.level", "true", "Graphics & FPS", "Read-only forced FPS level flag.", true),
                ("touch.pressure.scale", "1", "Input & Touch", "Normalize touch pressure scaling factor.", true),
                ("ro.service.sys.swap_interval", "0", "Graphics & FPS", "Read-only swap interval override.", true),
                ("debug.qc.hardware", "true", "Graphics & Rendering", "Enable Qualcomm hardware rendering hint.", true),
                ("debug.qctwa.statusbar", "1", "Graphics & Rendering", "Enable QCTWA statusbar compositor hint.", true),
                ("persist.sampling_profiler", "0", "Telemetry & Profiling", "Disable background Dalvik/ART sampling profiler.", true),
                ("boot.fps", "30", "Boot & System", "Set boot animation target FPS.", true),
                ("ro.sf.lcd_density", "320", "Display & FPS", "Read-only LCD DPI density property.", true),
                ("persist.sys.ram.optimize", "1", "Memory & Kernel", "Enable persistent RAM optimization flag.", true),
                ("ro.hardware.egl", "adreno", "Graphics & Rendering", "Read-only EGL driver name override (Adreno).", true),
                ("ro.config.hw_ram", "high", "Memory & Kernel", "Read-only high-RAM tier configuration property.", true),
                ("persist.sys.NV_PROFVER", "15", "Graphics & Rendering", "Legacy NVIDIA profile version property.", true),
                ("persist.sys.NV_STEREOCTRL", "0", "Graphics & Rendering", "Disable legacy NVIDIA 3D stereo control.", true),
                ("persist.sys.NV_STEREOSEP", "20", "Graphics & Rendering", "Set legacy NVIDIA stereo separation parameter.", true),
                ("htc.audio.alt.enable", "0", "Audio", "Disable legacy HTC alternate audio flag.", true),
                ("htc.audio.hac.enable", "0", "Audio", "Disable legacy HTC hearing-aid compatibility flag.", true),
                ("ro.semc.sound_effects_enabled", "true", "Audio", "Read-only Sony SEMC sound effects flag.", true),
                ("persist.service.xloud.enable", "1", "Audio", "Enable persistent xLoud audio property.", true),
                ("persist.audio.fluence.mode", "endfire", "Audio", "Set audio Fluence noise-cancellation mode.", true),
                ("persist.audio.hp", "true", "Audio", "Enable persistent high-performance audio property.", true)
            };

            var list = new List<EmulatorPerformanceTweakDefinition>(specs.Length);
            for (int i = 0; i < specs.Length; i++)
            {
                var s = specs[i];
                var (mech, ns) = ResolveMechanismAndNamespace(s.Key);
                bool isRo = mech == EmulatorTweakMechanism.ReadOnlyProperty;
                bool compatible = !isRo;
                int minSdk = ResolveMinAndroidSdk(s.Key);
                bool vendorProp = IsVendorProprietaryKey(s.Key);
                string oemHint = ResolveOemHint(s.Key);
                string compatNote = isRo
                    ? "Read-only ro.* Android property; cannot be modified via runtime ADB setprop."
                    : mech is EmulatorTweakMechanism.SystemProperty
                        ? "Runtime/persistent Android system property via setprop; requires root (uid=0) and verified by getprop readback."
                        : minSdk > 17
                            ? $"Requires Android API {minSdk}+ ({ns} table); reversible with full original value backup."
                            : vendorProp
                                ? $"OEM/vendor-specific {ns} setting; eligible only when supported/present on guest."
                                : $"Android {ns} settings table entry; reversible with full original value backup.";

                list.Add(new EmulatorPerformanceTweakDefinition(
                    TweakId: $"tweak_{i + 1:D2}_{s.Key}",
                    OriginalOrder: i + 1,
                    Key: s.Key,
                    RecommendedValue: s.Value,
                    Mechanism: mech,
                    Namespace: ns,
                    Category: s.Category,
                    Description: s.Desc,
                    RequiresRestart: s.Restart,
                    Reversible: !isRo,
                    CompatibleByDefault: compatible,
                    CompatibilityNote: compatNote,
                    MinAndroidSdk: minSdk,
                    VendorProprietaryKey: vendorProp,
                    RequiredOemHint: oemHint));
            }

            return list;
        }

        private static int ResolveMinAndroidSdk(string key) => key.ToLowerInvariant() switch
        {
            "game_mode_enabled" => 31, // Android 12 GameManager API
            "peak_refresh_rate" => 29, // Android 10 DisplayManager peak_refresh_rate
            _ => 17
        };

        private static bool IsVendorProprietaryKey(string key)
        {
            if (key.StartsWith("htc.", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("ro.semc.", StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith("ro.config.hw_", StringComparison.OrdinalIgnoreCase))
                return true;

            return key.StartsWith("gamemode_", StringComparison.OrdinalIgnoreCase) ||
                   key.Equals("game_processor_boost", StringComparison.OrdinalIgnoreCase) ||
                   key.Equals("game_gpu_boost", StringComparison.OrdinalIgnoreCase) ||
                   key.Equals("game_audio_focus_mode", StringComparison.OrdinalIgnoreCase) ||
                   key.StartsWith("game_mode_", StringComparison.OrdinalIgnoreCase) && !key.Equals("game_mode_enabled", StringComparison.OrdinalIgnoreCase);
        }

        private static string ResolveOemHint(string key)
        {
            if (key.StartsWith("htc.", StringComparison.OrdinalIgnoreCase)) return "HTC";
            if (key.StartsWith("ro.semc.", StringComparison.OrdinalIgnoreCase)) return "Sony";
            if (key.StartsWith("ro.config.hw_", StringComparison.OrdinalIgnoreCase)) return "Huawei";
            return string.Empty;
        }
    }
}
