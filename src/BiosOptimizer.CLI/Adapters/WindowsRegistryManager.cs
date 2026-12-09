using System;
using System.Runtime.Versioning;
using System.Security.Principal;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Services;
using Microsoft.Win32;

namespace BiosOptimizer.CLI.Adapters;

[SupportedOSPlatform("windows")]
public class WindowsRegistryManager : IRegistryManager
{
    public RegistryValueData? ReadValue(string hive, string path, string valueName)
    {
        using var ownedHive = OpenHive(hive, writable: false, out var borrowedHive);
        var root = ownedHive ?? borrowedHive;
        if (root == null) return null;

        using var key = root.OpenSubKey(path, false);
        if (key == null) return null;

        var val = key.GetValue(valueName);
        if (val == null) return null;

        var kind = key.GetValueKind(valueName);
        return new RegistryValueData
        {
            Hive = hive,
            Path = path,
            ValueName = valueName,
            Value = val,
            ValueType = MapToType(kind)
        };
    }

    public bool WriteValue(string hive, string path, string valueName, object value, RegistryValueType type)
    {
        using var ownedHive = OpenHive(hive, writable: true, out var borrowedHive);
        var root = ownedHive ?? borrowedHive;
        if (root == null) throw new ArgumentException($"Invalid registry hive '{hive}'.");

        using var key = root.CreateSubKey(path, true);
        if (key == null) throw new InvalidOperationException($"Failed to create or open registry key path '{hive}\\{path}'.");

        key.SetValue(valueName, value, MapToKind(type));
        return true;
    }

    public bool DeleteValue(string hive, string path, string valueName)
    {
        using var ownedHive = OpenHive(hive, writable: true, out var borrowedHive);
        var root = ownedHive ?? borrowedHive;
        if (root == null) throw new ArgumentException($"Invalid registry hive '{hive}'.");

        using var key = root.OpenSubKey(path, true);
        if (key == null) return true; // already gone

        key.DeleteValue(valueName, false);
        return true;
    }

    public bool BackupValue(string hive, string path, string valueName, string backupFilePath)
    {
        // Snapshot is handled at the ActionHandler level now.
        // We return true because the snapshot is built in the engine.
        return true;
    }

    public bool RestoreValue(string backupFilePath)
    {
        return true;
    }

    private static RegistryKey? OpenHive(string hiveString, bool writable, out RegistryKey? borrowedHive)
    {
        borrowedHive = null;
        switch (hiveString.ToUpperInvariant())
        {
            case "HKCU":
            case "HKEY_CURRENT_USER":
                {
                    bool isSystem = false;
                    try { isSystem = WindowsIdentity.GetCurrent().IsSystem; } catch { }
                    if (isSystem)
                    {
                        var activeUser = InteractiveUserResolver.ResolveActiveUser();
                        if (!activeUser.IsAvailable || string.IsNullOrWhiteSpace(activeUser.UserSid))
                        {
                            if (writable)
                                throw new InvalidOperationException("No active interactive user session (SID) available in Session 0 for HKCU registry write.");
                            return null;
                        }

                        using var usersRoot = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
                        var userKey = usersRoot.OpenSubKey(activeUser.UserSid, writable);
                        if (userKey == null && writable)
                            throw new UnauthorizedAccessException($"Cannot open writable registry hive HKEY_USERS\\{activeUser.UserSid}.");
                        return userKey;
                    }

                    return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
                }
            case "HKLM":
            case "HKEY_LOCAL_MACHINE":
                return RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            case "HKU":
            case "HKEY_USERS":
                return RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
            case "HKCR":
            case "HKEY_CLASSES_ROOT":
                return RegistryKey.OpenBaseKey(RegistryHive.ClassesRoot, RegistryView.Registry64);
            case "HKCC":
            case "HKEY_CURRENT_CONFIG":
                borrowedHive = Registry.CurrentConfig;
                return null;
            default:
                return null;
        }
    }

    private RegistryValueType MapToType(RegistryValueKind kind)
    {
        return kind switch
        {
            RegistryValueKind.String => RegistryValueType.String,
            RegistryValueKind.ExpandString => RegistryValueType.String,
            RegistryValueKind.DWord => RegistryValueType.DWord,
            RegistryValueKind.QWord => RegistryValueType.QWord,
            RegistryValueKind.MultiString => RegistryValueType.MultiString,
            RegistryValueKind.Binary => RegistryValueType.Binary,
            _ => RegistryValueType.Unknown
        };
    }

    private RegistryValueKind MapToKind(RegistryValueType type)
    {
        return type switch
        {
            RegistryValueType.String => RegistryValueKind.String,
            RegistryValueType.DWord => RegistryValueKind.DWord,
            RegistryValueType.QWord => RegistryValueKind.QWord,
            RegistryValueType.MultiString => RegistryValueKind.MultiString,
            RegistryValueType.Binary => RegistryValueKind.Binary,
            _ => RegistryValueKind.Unknown
        };
    }
}
