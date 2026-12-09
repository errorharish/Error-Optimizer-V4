using BiosOptimizer.Core.Interfaces;

namespace BiosOptimizer.Core.Implementations;

public class ActionRegistry : IActionRegistry
{
    private readonly Dictionary<string, IActionHandler> _handlers = new(StringComparer.OrdinalIgnoreCase);

    public IActionHandler? GetHandler(string actionName)
    {
        if (string.IsNullOrWhiteSpace(actionName)) return null;
        if (_handlers.TryGetValue(actionName, out var handler))
            return handler;

        // Canonical alias resolution to guarantee cross-profile compatibility
        string alias = actionName.ToLowerInvariant() switch
        {
            "powerplanoptimization" or "setpowerplan" or "powerplan" => "SetPowerPlan",
            "purgestandbylist" or "purgestandby" or "cleanstandbylist" => "PurgeStandbyList",
            "setforegroundpriority" or "foregroundpriority" => "SetForegroundPriority",
            "sethags" or "hagsconfiguration" or "hags" => "SetHags",
            "setprocesspriority" or "processpriority" => "SetProcessPriority",
            "setpagefile" or "pagefileoptimization" or "pagefile" => "SetPagefile",
            "setcpuaffinity" or "cpuaffinity" => "SetCpuAffinity",
            "setcpuparking" or "cpuparking" or "cpuparkinghandler" => "SetCpuParking",
            "setgpuperformance" or "gpuperformance" => "SetGpuPerformance",
            "setsvchostsplitthreshold" or "svchostsplitthreshold" => "SetSvchostSplitThreshold",
            _ => actionName
        };

        _handlers.TryGetValue(alias, out handler);
        return handler;
    }

    public void RegisterHandler(IActionHandler handler)
    {
        _handlers[handler.ActionName] = handler;
    }
}
