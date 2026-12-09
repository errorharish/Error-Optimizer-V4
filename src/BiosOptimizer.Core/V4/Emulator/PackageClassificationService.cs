#nullable enable
using System;
using System.Collections.Generic;
using BiosOptimizer.IPC.Contracts;

namespace BiosOptimizer.Core.V4.Emulator
{
    public sealed record PackageClassificationResult(
        EmulatorSafetyTier Tier,
        string DisplayName,
        string Category,
        string Reason,
        bool EligibleForSafeDisable,
        bool EligibleForAggressiveUninstall);

    /// <summary>
    /// Authoritative Android package safety classifier for BlueStacks 5, MSI App Player 5,
    /// and ADB-based Android emulators.
    /// Guarantees strict exclusion of Android core, Play Store/Google core, emulator launchers,
    /// frameworks, device bridges, and user-protected packages.
    /// </summary>
    public sealed class PackageClassificationService
    {
        /// <summary>
        /// Exact 51 package entries (50 unique package IDs; `com.android.vending` appears twice)
        /// recovered from Bluestucks Optimizer.exe (Program.BloatwarePackages).
        /// </summary>
        public static IReadOnlyList<string> ReferenceBloatwareEntries { get; } = new[]
        {
            "gg.now.accounts",
            "gg.now.billing.service",
            "gg.now.billing.service2",
            "com.bluestacks.home",
            "com.android.calendar",
            "com.android.contacts",
            "com.android.dialer",
            "com.android.camera2",
            "com.android.deskclock",
            "com.android.gallery3d",
            "com.android.bookmarkprovider",
            "com.android.htmlviewer",
            "com.android.wallpaper.livepicker",
            "com.android.wallpapercropper",
            "com.android.wallpaperpicker",
            "com.android.printspooler",
            "com.android.printservice.recommendation",
            "com.android.bips",
            "com.android.providers.calendar",
            "com.android.providers.blockednumber",
            "com.android.providers.userdictionary",
            "com.android.statementservice",
            "com.android.simappdialog",
            "com.android.carrierconfig",
            "com.android.carrierdefaultapp",
            "com.android.cts.priv.ctsshim",
            "com.android.cts.ctsshim",
            "com.android.internal.display.cutout.emulation.corner",
            "com.android.internal.display.cutout.emulation.double",
            "com.android.internal.display.cutout.emulation.tall",
            "com.android.companiondevicemanager",
            "com.android.tracer",
            "com.android.settings.intelligence",
            "com.android.storagemanager",
            "com.android.sharedstoragebackup",
            "com.android.backupconfirm",
            "com.android.vending",
            "com.android.vpndialogs",
            "com.android.provision",
            "com.android.onetimeinitializer",
            "com.android.calculator2",
            "com.android.email",
            "com.google.android.onetimeinitializer",
            "com.google.android.syncadapters.contacts",
            "com.google.android.syncadapters.calendar",
            "com.google.android.partnersetup",
            "com.google.android.backuptransport",
            "com.google.android.play.games",
            "android.ext.services",
            "com.android.providers.contacts",
            "com.android.vending"
        };

        public static IReadOnlySet<string> ReferenceUniquePackages { get; } =
            new HashSet<string>(ReferenceBloatwareEntries, StringComparer.OrdinalIgnoreCase);

        public static bool IsExplicitReviewOptionalPackage(string packageId) =>
            !string.IsNullOrWhiteSpace(packageId) && ReviewRequiredExact.ContainsKey(packageId.Trim());

        private sealed record CatalogEntry(string FriendlyName, string Category, string Reason);

        private static readonly Dictionary<string, CatalogEntry> ProtectedExact = new(StringComparer.OrdinalIgnoreCase)
        {
            // Android Core OS & Runtime
            ["android"] = new("Android System", "System Framework", "Core Android framework runtime."),
            ["com.android.systemui"] = new("System UI", "System UI", "Primary Android system user interface."),
            ["com.android.settings"] = new("Android Settings", "Core Settings", "System settings UI."),
            ["com.android.providers.settings"] = new("Settings Storage", "Framework", "Android configuration provider."),
            ["com.android.providers.media"] = new("Media Storage", "Storage", "System media database & host bridge."),
            ["com.android.providers.media.module"] = new("Media Module", "Storage", "Scoped media storage provider."),
            ["com.android.providers.downloads"] = new("Download Manager", "Downloads", "Required for APK/asset downloads."),
            ["com.android.providers.downloads.ui"] = new("Downloads UI", "Downloads", "Download UI integration."),
            ["com.android.shell"] = new("Android Shell", "Runtime", "ADB shell runtime; required by Error Optimizer."),
            ["com.android.packageinstaller"] = new("Package Installer", "Package Manager", "Installs and updates APKs."),
            ["com.google.android.packageinstaller"] = new("Google Package Installer", "Package Manager", "Installs APKs and grants runtime permissions."),
            ["com.android.permissioncontroller"] = new("Permission Controller", "Security", "Runtime permission controller."),
            ["com.google.android.permissioncontroller"] = new("Permission Controller", "Security", "Google permission controller."),
            ["com.android.keychain"] = new("Key Chain", "Security", "System credential storage."),
            ["com.android.se"] = new("Secure Element", "Security", "Android security element."),
            ["com.android.webview"] = new("Android System WebView", "Rendering", "Core embedded web renderer."),
            ["com.google.android.webview"] = new("Android System WebView", "Rendering", "Core embedded web renderer."),
            ["com.android.inputdevices"] = new("Input Devices", "Input", "Physical keyboard/mouse/gamepad mapping."),
            ["com.android.inputmethod.latin"] = new("Android Keyboard (AOSP)", "Input", "Software IME input provider."),
            ["com.android.networkstack"] = new("Network Stack", "Networking", "Essential DHCP/IP networking stack."),
            ["com.android.networkstack.inprocess"] = new("Network Stack", "Networking", "Essential networking subsystem."),
            ["com.android.networkstack.tethering"] = new("Network Tethering", "Networking", "Virtual bridge network helper."),
            ["com.android.connectivity.resources"] = new("Connectivity Resources", "Networking", "Network configuration resources."),
            ["com.android.wifi.resources"] = new("Wi-Fi Resources", "Networking", "Virtual Wi-Fi adapter resources."),
            ["com.android.bluetooth"] = new("Bluetooth", "Networking", "System Bluetooth stack."),
            ["com.android.phone"] = new("Phone Services", "Telephony Bridge", "Virtual radio property provider."),
            ["com.android.server.telecom"] = new("Telecom", "Audio/Telecom", "Audio focus and call routing manager."),
            ["com.android.externalstorage"] = new("External Storage", "Storage", "Virtual SD card and host storage bridge."),
            ["com.android.documentsui"] = new("Files", "Storage", "System file picker."),
            ["com.android.launcher3"] = new("Android Launcher", "Launcher", "Fallback home launcher."),

            // Google Play Store & Essential Google Services
            ["com.android.vending"] = new("Google Play Store", "Google Play", "App store and game license verification."),
            ["com.google.android.gms"] = new("Google Play Services", "Google Core", "Required by games/apps for auth, safety & APIs."),
            ["com.google.android.gsf"] = new("Google Services Framework", "Google Core", "Required for Google account registration."),
            ["com.google.android.gsf.login"] = new("Google Account Manager", "Google Core", "Google sign-in provider."),
            ["com.google.android.ext.services"] = new("Google Play Services Ext", "Google Core", "Framework extension services."),
            ["android.ext.services"] = new("Android Ext Services", "System Framework", "Android notification ranking and autofill extension service."),
            ["com.google.android.ext.shared"] = new("Android Shared Library", "Google Core", "Shared Google runtime library."),

            // BlueStacks 5 / MSI App Player 5 Launcher & Critical Emulator Services
            ["com.bluestacks.BstCommandProcessor"] = new("BlueStacks Command Processor", "Emulator Framework", "Host-to-guest IPC, macro & display bridge."),
            ["com.bluestacks.bstfolder"] = new("BlueStacks Media Manager", "Emulator Framework", "Shared host folder bridge."),
            ["com.bluestacks.ime"] = new("BlueStacks Virtual Keyboard", "Emulator Input", "Host keyboard input bridge."),
            ["com.bluestacks.inputmapper"] = new("BlueStacks Keymapping", "Emulator Input", "Mouse aim and gamepad overlay controller."),
            ["com.bluestacks.settings"] = new("Emulator Settings Bridge", "Emulator Framework", "Resolution, DPI & device profile sync."),
            ["com.bluestacks.home"] = new("BlueStacks Home Launcher", "Emulator Launcher", "Primary emulator home shell."),
            ["com.uncube.launcher3"] = new("BlueStacks Desktop Launcher", "Emulator Launcher", "Primary BlueStacks 5 / MSI App Player launcher."),
            ["com.bluestacks.setup"] = new("Emulator Setup Provider", "Emulator Framework", "Initial instance provisioning."),
            ["com.bluestacks.apps.services"] = new("BlueStacks Device Services", "Emulator Framework", "Emulator runtime device bridge.")
        };

        private static readonly Dictionary<string, CatalogEntry> SafeBloatExact = new(StringComparer.OrdinalIgnoreCase)
        {
            // BlueStacks / MSI Promotional & Telemetry Bloat
            ["com.bluestacks.gamecenter"] = new("BlueStacks Game Center", "Promotional Bloat", "Optional bundled game store frontend."),
            ["com.bluestacks.appmart"] = new("BlueStacks App Store", "Promotional Bloat", "Redundant bundled app store."),
            ["com.bluestacks.searchapp"] = new("BlueStacks Search App", "Promotional Bloat", "Promotional launcher search widget."),
            ["com.bluestacks.telemetry"] = new("BlueStacks Guest Telemetry", "Telemetry", "Optional guest analytics reporter."),
            ["com.bluestacks.quest"] = new("Play & Win / Quests", "Promotional Bloat", "Optional promotional rewards client."),
            ["com.bluestacks.nowgg"] = new("now.gg Cloud Promo", "Promotional Bloat", "Optional cloud promo launcher."),
            ["com.bluestacks.AppSync"] = new("App Sync Promo", "Promotional Bloat", "Optional cloud sync promo prompt."),
            ["gg.now.accounts"] = new("now.gg Accounts", "Promotional Bloat", "Optional now.gg cloud account overlay."),
            ["gg.now.billing.interceptor"] = new("now.gg Billing Interceptor", "Promotional Bloat", "Optional now.gg billing hook."),
            ["gg.now.billing.service"] = new("now.gg Billing Service", "Promotional Bloat", "Optional now.gg in-app billing service."),
            ["gg.now.billing.service2"] = new("now.gg Billing Service v2", "Promotional Bloat", "Optional now.gg secondary billing service."),
            ["com.uncube.gamevantage"] = new("Promo Ads Overlay", "Promotional Bloat", "Bundled MSI / BlueStacks ad promo overlay."),

            // Known OEM / Social / Promo Preload Bloatware
            ["com.facebook.system"] = new("Facebook App Installer", "Preload Bloatware", "Background Facebook preload stub."),
            ["com.facebook.appmanager"] = new("Facebook App Manager", "Preload Bloatware", "Background Facebook update stub."),
            ["com.facebook.services"] = new("Facebook Services", "Preload Bloatware", "Background Meta push/analytics stub."),
            ["com.LogiaGroup.LogiaDeck"] = new("Mobile Services Manager", "Promotional Bloat", "Promotional carrier/app installer stub."),
            ["com.aura.oobe.samsung"] = new("App Recommendations", "Promotional Bloat", "Promotional recommendation engine."),
            ["com.ironsource.appcloud.oobe"] = new("AppCloud Recommendations", "Promotional Bloat", "Promotional app recommendation installer."),
            ["com.android.egg"] = new("Android Easter Egg", "Bundled Stock App", "Optional Android version easter egg."),
            ["com.android.dreams.basic"] = new("Basic Daydreams", "Customization Bloat", "Unused idle screensaver service."),
            ["com.android.dreams.phototable"] = new("Photo Screensavers", "Customization Bloat", "Unused screensaver service."),

            // Non-essential Stock AOSP Apps on Desktop Emulators
            ["com.android.calendar"] = new("Calendar", "Bundled Stock App", "Optional AOSP calendar app."),
            ["com.android.providers.calendar"] = new("Calendar Storage", "Bundled Stock App", "Optional calendar sync storage."),
            ["com.android.deskclock"] = new("Clock", "Bundled Stock App", "Optional alarm/timer app."),
            ["com.android.calculator2"] = new("Calculator", "Bundled Stock App", "Optional stock calculator."),
            ["com.android.camera2"] = new("Camera", "Bundled Stock App", "Stock camera frontend."),
            ["com.android.gallery3d"] = new("Gallery", "Bundled Stock App", "Legacy stock gallery app."),
            ["com.android.email"] = new("Email", "Bundled Stock App", "Legacy stock email client."),
            ["com.android.dialer"] = new("Phone Dialer", "Bundled Stock App", "Unused voice dialer UI."),
            ["com.android.contacts"] = new("Contacts", "Bundled Stock App", "Optional stock contacts app."),
            ["com.android.providers.contacts"] = new("Contacts Storage", "Bundled Stock App", "Optional contacts database."),
            ["com.android.providers.blockednumber"] = new("Blocked Number Storage", "Bundled Stock App", "Unused call blocking provider."),
            ["com.android.providers.userdictionary"] = new("User Dictionary", "Bundled Stock App", "Optional predictive dictionary."),
            ["com.android.printspooler"] = new("Print Spooler", "Unused Print Service", "Unused printer queue service."),
            ["com.android.bips"] = new("Default Print Service", "Unused Print Service", "Unused IPP print plugin."),
            ["com.android.printservice.recommendation"] = new("Print Recommendation", "Unused Print Service", "Unused print plugin recommender."),
            ["com.android.bookmarkprovider"] = new("Bookmark Provider", "Bundled Stock App", "Optional stock bookmark storage."),
            ["com.android.wallpaperpicker"] = new("Wallpaper Picker", "Customization Bloat", "Optional wallpaper UI."),
            ["com.android.wallpaper.livepicker"] = new("Live Wallpaper Picker", "Customization Bloat", "Unused live wallpaper picker."),
            ["com.android.wallpapercropper"] = new("Wallpaper Cropper", "Customization Bloat", "Optional wallpaper helper."),
            ["com.android.htmlviewer"] = new("HTML Viewer", "Bundled Utility", "Legacy local HTML viewer."),
            ["com.android.backupconfirm"] = new("Backup Confirm", "Legacy Backup", "Legacy ADB full-backup confirmation."),
            ["com.android.sharedstoragebackup"] = new("Shared Storage Backup", "Legacy Backup", "Legacy backup helper."),
            ["com.android.simappdialog"] = new("SIM App Dialog", "Unused Carrier App", "Physical SIM dialog unused in emulator."),
            ["com.android.carrierconfig"] = new("Carrier Config", "Unused Carrier App", "Carrier provisioning unused on emulator."),
            ["com.android.carrierdefaultapp"] = new("Carrier Default App", "Unused Carrier App", "Carrier provisioning stub unused on emulator."),
            ["com.android.statementservice"] = new("Intent Filter Verification", "Bundled Stock App", "Optional app-link verification helper."),
            ["com.android.cts.priv.ctsshim"] = new("CTS Privileged Shim", "Test & Telemetry Stub", "Android compatibility test shim stub."),
            ["com.android.cts.ctsshim"] = new("CTS Compatibility Shim", "Test & Telemetry Stub", "Android compatibility test shim stub."),
            ["com.android.internal.display.cutout.emulation.corner"] = new("Corner Cutout Overlay", "Customization Bloat", "Unused display notch cutout emulation overlay."),
            ["com.android.internal.display.cutout.emulation.double"] = new("Double Cutout Overlay", "Customization Bloat", "Unused display notch cutout emulation overlay."),
            ["com.android.internal.display.cutout.emulation.tall"] = new("Tall Cutout Overlay", "Customization Bloat", "Unused display notch cutout emulation overlay."),
            ["com.android.companiondevicemanager"] = new("Companion Device Manager", "Unused Peripheral", "Wearable/companion pairing stub unused on desktop emulator."),
            ["com.android.tracer"] = new("System Tracing UI", "Test & Telemetry Stub", "Unused Perfetto/ftrace UI recorder."),
            ["com.android.traceur"] = new("System Traceur UI", "Test & Telemetry Stub", "Unused Android 9+ Perfetto tracing UI."),
            ["com.android.settings.intelligence"] = new("Settings Intelligence", "Test & Telemetry Stub", "Settings search suggestions and analytics stub."),
            ["com.android.storagemanager"] = new("Storage Manager UI", "Bundled Stock App", "Optional smart storage cleanup UI."),
            ["com.android.provision"] = new("Device Provisioner", "Setup Stub", "Completed first-boot provisioning stub."),
            ["com.android.onetimeinitializer"] = new("AOSP One-Time Init", "Setup Stub", "Completed first-boot AOSP setup initializer."),
            ["com.google.android.onetimeinitializer"] = new("Google One-Time Init", "Setup Stub", "Completed Google first-boot setup initializer."),
            ["com.google.android.syncadapters.contacts"] = new("Google Contacts Sync", "Background Sync", "Background Google Contacts sync adapter."),
            ["com.google.android.syncadapters.calendar"] = new("Google Calendar Sync", "Background Sync", "Background Google Calendar sync adapter."),
            ["com.google.android.partnersetup"] = new("Google Partner Setup", "Setup Stub", "Google OEM partner setup and telemetry stub."),
            ["com.google.android.backuptransport"] = new("Google Backup Transport", "Legacy Backup", "Background Google cloud backup transport.")
        };

        private static readonly Dictionary<string, CatalogEntry> ReviewRequiredExact = new(StringComparer.OrdinalIgnoreCase)
        {
            ["com.google.android.play.games"] = new("Google Play Games", "Gaming Optional", "Optional for offline play; keep if games use Play Games cloud saves."),
            ["com.android.vpndialogs"] = new("VPN Confirmation Dialogs", "Networking Optional", "Optional system VPN consent UI; keep if running VPN apps inside emulator.")
        };

        public PackageClassificationResult Classify(
            string packageId,
            bool isSystemApp,
            IReadOnlyCollection<string>? userProtectedPackages = null)
        {
            if (string.IsNullOrWhiteSpace(packageId))
            {
                return new PackageClassificationResult(
                    EmulatorSafetyTier.Protected,
                    "Unknown",
                    "Invalid",
                    "Empty package ID fails closed as Protected.",
                    false,
                    false);
            }

            string id = packageId.Trim();

            if (userProtectedPackages != null && ContainsIgnoreCase(userProtectedPackages, id))
            {
                return new PackageClassificationResult(
                    EmulatorSafetyTier.Protected,
                    id,
                    "User Protected",
                    "Protected by user selection.",
                    false,
                    false);
            }

            if (ProtectedExact.TryGetValue(id, out var prot))
            {
                return new PackageClassificationResult(
                    EmulatorSafetyTier.Protected,
                    prot.FriendlyName,
                    prot.Category,
                    prot.Reason,
                    false,
                    false);
            }

            // Protect critical system prefixes unconditionally unless explicitly listed in SafeBloatExact
            if (!SafeBloatExact.ContainsKey(id))
            {
                if (id.StartsWith("com.bluestacks.Bst", StringComparison.OrdinalIgnoreCase) ||
                    id.StartsWith("com.uncube.", StringComparison.OrdinalIgnoreCase))
                {
                    return new PackageClassificationResult(
                        EmulatorSafetyTier.Protected,
                        id,
                        "Emulator Framework",
                        "Core emulator launcher or host-guest bridge component.",
                        false,
                        false);
                }

                if (id.StartsWith("com.android.internal.", StringComparison.OrdinalIgnoreCase))
                {
                    return new PackageClassificationResult(
                        EmulatorSafetyTier.Protected,
                        id,
                        "System Framework",
                        "Internal Android overlay/framework resource.",
                        false,
                        false);
                }
            }

            if (SafeBloatExact.TryGetValue(id, out var bloat))
            {
                return new PackageClassificationResult(
                    EmulatorSafetyTier.SafeToDisable,
                    bloat.FriendlyName,
                    bloat.Category,
                    bloat.Reason,
                    EligibleForSafeDisable: true,
                    EligibleForAggressiveUninstall: true);
            }

            if (ReviewRequiredExact.TryGetValue(id, out var rev))
            {
                return new PackageClassificationResult(
                    EmulatorSafetyTier.ReviewRequired,
                    rev.FriendlyName,
                    rev.Category,
                    rev.Reason,
                    EligibleForSafeDisable: false,
                    EligibleForAggressiveUninstall: !isSystemApp);
            }

            // User-installed third-party applications are preserved by automatic Bulk Disable and Bulk Uninstall
            // unless explicitly targeted by package ID.
            if (!isSystemApp)
            {
                return new PackageClassificationResult(
                    EmulatorSafetyTier.ReviewRequired,
                    id,
                    "User Installed App",
                    "User-installed application (preserved by One-Click Bulk Disable/Uninstall; only removable when explicitly specified).",
                    EligibleForSafeDisable: false,
                    EligibleForAggressiveUninstall: false);
            }

            // Unlisted system packages default conservatively to ReviewRequired -> NEVER auto-removed silently
            return new PackageClassificationResult(
                EmulatorSafetyTier.ReviewRequired,
                id,
                "System App (Unclassified)",
                "Unverified system component; requires explicit user review.",
                EligibleForSafeDisable: false,
                EligibleForAggressiveUninstall: false);
        }

        private static bool ContainsIgnoreCase(IReadOnlyCollection<string> set, string val)
        {
            foreach (var s in set)
            {
                if (s.Equals(val, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }
}
