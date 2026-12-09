using BiosOptimizer.Core.Interfaces;

namespace BiosOptimizer.Core.Implementations.Startup;

public class AutorunEntry
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string RegistryKey { get; set; } = string.Empty;
}

public class AutorunManager
{
    private readonly IRegistryManager _registryManager;

    public AutorunManager(IRegistryManager registryManager)
    {
        _registryManager = registryManager;
    }

    public List<AutorunEntry> GetAutoruns()
    {
        var list = new List<AutorunEntry>();
        try
        {
            using var hklm = Microsoft.Win32.RegistryKey.OpenBaseKey(Microsoft.Win32.RegistryHive.LocalMachine, Microsoft.Win32.RegistryView.Registry64);
            using var key = hklm.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false);
            if (key != null)
            {
                foreach (var valueName in key.GetValueNames())
                {
                    var val = key.GetValue(valueName)?.ToString();
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        list.Add(new AutorunEntry
                        {
                            Name = valueName,
                            Path = val,
                            RegistryKey = @"HKLM\Software\Microsoft\Windows\CurrentVersion\Run"
                        });
                    }
                }
            }
        }
        catch { }

        return list;
    }
}
