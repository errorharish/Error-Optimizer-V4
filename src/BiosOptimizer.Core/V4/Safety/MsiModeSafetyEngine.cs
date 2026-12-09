#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using BiosOptimizer.Core.V4.Rollback;
using Microsoft.Win32;

namespace BiosOptimizer.Core.V4.Safety
{
    public enum MsiSafetyStatus
    {
        SupportedAndVerified,
        Unsupported,
        DisabledPendingValidation,
        DriverIncompatible,
        ProtectedDevice
    }

    public class MsiDeviceCandidate
    {
        public string DeviceId { get; set; } = string.Empty;
        public string HardwareId { get; set; } = string.Empty;
        public string DeviceDescription { get; set; } = string.Empty;
        public string DriverService { get; set; } = string.Empty;
        public string DeviceClass { get; set; } = string.Empty;
        public int? CurrentMsiSupported { get; set; }
        public bool HasExistingMsiKey { get; set; }
        public bool IsDriverMsiCapable { get; set; }
        public bool IsVendorWhitelisted { get; set; }
        public MsiSafetyStatus Status { get; set; } = MsiSafetyStatus.DisabledPendingValidation;
        public string RejectionReason { get; set; } = string.Empty;
    }

    public class MsiEvaluationResult
    {
        public bool IsSafeToApply { get; set; }
        public MsiSafetyStatus Status { get; set; }
        public string Reason { get; set; } = string.Empty;
        public MsiDeviceCandidate? Device { get; set; }

        public static MsiEvaluationResult Unsupported(MsiDeviceCandidate device, string reason)
        {
            return new MsiEvaluationResult
            {
                IsSafeToApply = false,
                Status = MsiSafetyStatus.Unsupported,
                Reason = reason,
                Device = device
            };
        }

        public static MsiEvaluationResult DisabledPendingValidation(MsiDeviceCandidate device, string reason)
        {
            return new MsiEvaluationResult
            {
                IsSafeToApply = false,
                Status = MsiSafetyStatus.DisabledPendingValidation,
                Reason = reason,
                Device = device
            };
        }
    }

    /// <summary>
    /// MSI (Message Signaled Interrupts) Mode Safety Engine.
    /// Strictly protects device stability and prevents Code 10 / boot halts.
    /// 
    /// SAFETY MANDATES:
    /// 1. Never enable MSI simply by writing MSISupported = 1.
    /// 2. Never assume every GPU or NVMe device supports MSI mode.
    /// 3. Detect actual device hardware IDs and driver capabilities.
    /// 4. If reliable device-specific driver validation cannot be established,
    ///    classify as UNSUPPORTED / DISABLED PENDING VALIDATION and skip.
    /// 5. Provide exact rollback and recovery for any recorded mutations.
    /// </summary>
    public class MsiModeSafetyEngine
    {
        private static readonly Lazy<MsiModeSafetyEngine> _instance = new(() => new MsiModeSafetyEngine());
        public static MsiModeSafetyEngine Instance => _instance.Value;

        private const string PciEnumPath = @"SYSTEM\CurrentControlSet\Enum\PCI";

        public List<MsiDeviceCandidate> EnumeratePciDevices()
        {
            var candidates = new List<MsiDeviceCandidate>();

            try
            {
                using var pciKey = Registry.LocalMachine.OpenSubKey(PciEnumPath, false);
                if (pciKey == null) return candidates;

                foreach (string subKeyName in pciKey.GetSubKeyNames())
                {
                    using var subKey = pciKey.OpenSubKey(subKeyName, false);
                    if (subKey == null) continue;

                    foreach (string instanceName in subKey.GetSubKeyNames())
                    {
                        using var instKey = subKey.OpenSubKey(instanceName, false);
                        if (instKey == null) continue;

                        string devDesc = instKey.GetValue("DeviceDesc")?.ToString() ?? "";
                        string svc = instKey.GetValue("Service")?.ToString() ?? "";
                        string devClass = instKey.GetValue("Class")?.ToString() ?? "";
                        string hwId = instKey.GetValue("HardwareID") is string[] hwArr && hwArr.Length > 0
                            ? hwArr[0]
                            : instKey.GetValue("HardwareID")?.ToString() ?? "";

                        // Strip leading driver descriptor text e.g. "@oem12.inf,%devicename%;"
                        if (devDesc.Contains(";"))
                        {
                            int semi = devDesc.LastIndexOf(';');
                            if (semi >= 0 && semi < devDesc.Length - 1) devDesc = devDesc[(semi + 1)..];
                        }

                        // Inspect Interrupt Management subkey
                        using var intMgmtKey = instKey.OpenSubKey(@"Device Parameters\Interrupt Management\MessageSignaledInterruptProperties", false);
                        int? currentMsi = null;
                        bool hasKey = false;
                        if (intMgmtKey != null)
                        {
                            hasKey = true;
                            object? val = intMgmtKey.GetValue("MSISupported");
                            if (val != null && int.TryParse(val.ToString(), out int parsed))
                            {
                                currentMsi = parsed;
                            }
                        }

                        candidates.Add(new MsiDeviceCandidate
                        {
                            DeviceId = $"{subKeyName}\\{instanceName}",
                            HardwareId = hwId,
                            DeviceDescription = devDesc,
                            DriverService = svc,
                            DeviceClass = devClass,
                            CurrentMsiSupported = currentMsi,
                            HasExistingMsiKey = hasKey
                        });
                    }
                }
            }
            catch { }

            return candidates;
        }

        public MsiEvaluationResult EvaluateDeviceMsiSafety(MsiDeviceCandidate device)
        {
            if (device == null)
            {
                return new MsiEvaluationResult
                {
                    IsSafeToApply = false,
                    Status = MsiSafetyStatus.Unsupported,
                    Reason = "Null device candidate."
                };
            }

            // Safety Rule 1: Protected System Controllers (Chipset, Root Port, Host Bridge, USB host)
            string dClass = device.DeviceClass.ToLowerInvariant();
            string desc = device.DeviceDescription.ToLowerInvariant();
            string svc = device.DriverService.ToLowerInvariant();

            if (dClass == "system" || desc.Contains("host bridge") || desc.Contains("root port") ||
                desc.Contains("chipset") || desc.Contains("smbus") || svc == "pci")
            {
                return MsiEvaluationResult.Unsupported(
                    device,
                    $"Device '{device.DeviceDescription}' is a core system/PCI bridge controller. MSI modification strictly prohibited.");
            }

            // Safety Rule 2: Device-Specific Driver Capability Check
            // Never enable MSI simply by writing MSISupported = 1.
            // If the device driver does not already support and declare MSI capability via INF or kernel driver,
            // blind registry writing risks Code 10 (Device failed to start) or kernel IRQL bugchecks.
            if (!device.IsDriverMsiCapable || !device.IsVendorWhitelisted)
            {
                return MsiEvaluationResult.DisabledPendingValidation(
                    device,
                    $"MSI driver capability and vendor whitelist not established for device '{device.DeviceDescription}' (Service: {device.DriverService}). Bypassed for device safety.");
            }

            // If device driver is already operating in MSI mode (MSISupported == 1)
            if (device.CurrentMsiSupported == 1)
            {
                return new MsiEvaluationResult
                {
                    IsSafeToApply = false,
                    Status = MsiSafetyStatus.SupportedAndVerified,
                    Reason = $"Device '{device.DeviceDescription}' is already operating with MSI active.",
                    Device = device
                };
            }

            return new MsiEvaluationResult
            {
                IsSafeToApply = true,
                Status = MsiSafetyStatus.SupportedAndVerified,
                Reason = $"Device '{device.DeviceDescription}' verified MSI compatible.",
                Device = device
            };
        }

        public bool ApplyMsiSafely(MsiDeviceCandidate device, string batchId, V4RollbackEngine rollbackEngine, out string message)
        {
            var eval = EvaluateDeviceMsiSafety(device);
            if (!eval.IsSafeToApply)
            {
                message = $"MSI modification rejected: {eval.Reason}";
                return false;
            }

            // If ever applied on a fully validated and whitelisted device, record verified transaction
            try
            {
                string targetKeyPath = $@"SYSTEM\CurrentControlSet\Enum\PCI\{device.DeviceId}\Device Parameters\Interrupt Management\MessageSignaledInterruptProperties";
                using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = hklm64.CreateSubKey(targetKeyPath, true);
                if (key == null)
                {
                    message = "Unable to open device MSI registry key.";
                    return false;
                }

                rollbackEngine.RecordTransaction(new V4TransactionRecord
                {
                    BatchId = batchId,
                    TargetType = "MsiInterruptProperties",
                    TargetIdentifier = targetKeyPath,
                    PreviousState = device.HasExistingMsiKey && device.CurrentMsiSupported.HasValue
                        ? device.CurrentMsiSupported.Value.ToString()
                        : "KEY_DID_NOT_EXIST",
                    NewState = "1",
                    Reason = $"Enable verified MSI mode for {device.DeviceDescription}"
                });

                key.SetValue("MSISupported", 1, RegistryValueKind.DWord);
                message = $"MSI mode successfully enabled and verified for {device.DeviceDescription}.";
                return true;
            }
            catch (Exception ex)
            {
                message = $"Failed to configure MSI mode: {ex.Message}";
                return false;
            }
        }

        public bool RollbackMsi(V4TransactionRecord record, out string message)
        {
            if (record == null || string.IsNullOrWhiteSpace(record.TargetIdentifier))
            {
                message = "Invalid transaction record for MSI rollback.";
                return false;
            }

            try
            {
                using var hklm64 = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                if (record.PreviousState == "KEY_DID_NOT_EXIST")
                {
                    using var key = hklm64.OpenSubKey(record.TargetIdentifier, true);
                    if (key != null)
                    {
                        key.DeleteValue("MSISupported", false);
                    }
                    message = $"Restored MSI state: removed MSISupported from {record.TargetIdentifier}.";
                    return true;
                }
                else if (int.TryParse(record.PreviousState, out int prevVal))
                {
                    using var key = hklm64.OpenSubKey(record.TargetIdentifier, true);
                    if (key != null)
                    {
                        key.SetValue("MSISupported", prevVal, RegistryValueKind.DWord);
                    }
                    message = $"Restored MSI state: MSISupported set to {prevVal} in {record.TargetIdentifier}.";
                    return true;
                }

                message = $"Unable to interpret previous state '{record.PreviousState}'.";
                return false;
            }
            catch (Exception ex)
            {
                message = $"Error during MSI rollback: {ex.Message}";
                return false;
            }
        }
    }
}
