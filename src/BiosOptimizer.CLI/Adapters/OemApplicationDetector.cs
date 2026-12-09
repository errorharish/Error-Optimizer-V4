using System;
using System.Collections.Generic;
using System.Linq;
using BiosOptimizer.Core.Interfaces;
using Microsoft.Win32;

namespace BiosOptimizer.CLI.Adapters;

public class OemApplicationDetector : IOemApplicationDetector
{
    private static readonly string[] KnownOemKeywords =
    {
        "Armoury Crate", "MyASUS", "ASUS", "Dell SupportAssist", "SupportAssist",
        "HP JumpStart", "HP Support Assistant", "Lenovo Vantage", "Alienware Command Center",
        "MSI Center", "Dragon Center", "Nahimic", "McAfee"
    };

    public List<string> DetectOemApplications()
    {
        var oemApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] uninstallPaths =
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        };

        foreach (var path in uninstallPaths)
        {
            try
            {
                using var root = Registry.LocalMachine.OpenSubKey(path);
                if (root == null) continue;
                foreach (var subName in root.GetSubKeyNames())
                {
                    using var sub = root.OpenSubKey(subName);
                    string? displayName = sub?.GetValue("DisplayName")?.ToString();
                    if (string.IsNullOrWhiteSpace(displayName)) continue;
                    if (KnownOemKeywords.Any(k => displayName.Contains(k, StringComparison.OrdinalIgnoreCase)))
                    {
                        oemApps.Add(displayName.Trim());
                    }
                }
            }
            catch { }
        }

        return oemApps.OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();
    }
}
