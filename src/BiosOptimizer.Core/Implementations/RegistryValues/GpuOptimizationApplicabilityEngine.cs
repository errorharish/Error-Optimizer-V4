#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.V4.Architecture;

namespace BiosOptimizer.Core.Implementations.RegistryValues
{
    public enum GpuVendorScope
    {
        Universal,
        Nvidia,
        Amd,
        Diagnostic
    }

    public class GpuGroupSummary
    {
        public GpuVendorScope Scope { get; set; }
        public string GroupName { get; set; } = string.Empty;
        public string Subtitle { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public string StatusBadge { get; set; } = "OPTIMIZED";
        public bool IsDetected { get; set; }
        public int TotalCandidates { get; set; }
        public int ApplicableCount { get; set; }
        public int OptimizedCount { get; set; }
        public int PendingCount { get; set; }
        public int NotApplicableCount { get; set; }

        public bool CanOptimize => PendingCount > 0;
        public string ButtonText => PendingCount > 0 ? $"Optimize ({PendingCount})" : "Optimal";
        public string BadgeBrushKey => PendingCount > 0 ? "AccentBrush" : "SuccessBrush";
        public double CardOpacity => IsDetected || TotalCandidates > 0 ? 1.0 : 0.45;
    }

    public class GpuOptimizationPlan
    {
        public HardwareSnapshot Hardware { get; set; } = new();
        public GpuGroupSummary UniversalGroup { get; set; } = new() { Scope = GpuVendorScope.Universal, GroupName = "UNIVERSAL GPU", IsDetected = true };
        public GpuGroupSummary NvidiaGroup { get; set; } = new() { Scope = GpuVendorScope.Nvidia, GroupName = "NVIDIA GPU" };
        public GpuGroupSummary AmdGroup { get; set; } = new() { Scope = GpuVendorScope.Amd, GroupName = "AMD GPU" };

        public List<GpuRegistryItem> AllCandidates { get; set; } = new();
        public List<GpuRegistryItem> UniversalCandidates { get; set; } = new();
        public List<GpuRegistryItem> NvidiaCandidates { get; set; } = new();
        public List<GpuRegistryItem> AmdCandidates { get; set; } = new();
    }

    public class GpuOptimizationApplicabilityEngine
    {
        private static readonly Lazy<GpuOptimizationApplicabilityEngine> _instance = new(() => new GpuOptimizationApplicabilityEngine());
        public static GpuOptimizationApplicabilityEngine Instance => _instance.Value;

        public GpuOptimizationPlan BuildPlan(HardwareSnapshot hw, string profileMode = "NORMAL", bool forceRescan = false)
        {
            var items = GpuRegistryValueEngine.Instance.ScanAllGpuOptimizations(profileMode, forceRescan);
            var gpuInfo = GpuRegistryValueEngine.Instance.DetectGpuHardware(false);

            var plan = new GpuOptimizationPlan
            {
                Hardware = hw,
                AllCandidates = items,
                UniversalCandidates = items.Where(i => i.Category is GpuRegistryCategory.Universal or GpuRegistryCategory.Diagnostic).ToList(),
                NvidiaCandidates = items.Where(i => i.Category == GpuRegistryCategory.NvidiaSpecific).ToList(),
                AmdCandidates = items.Where(i => i.Category == GpuRegistryCategory.AmdSpecific).ToList()
            };

            PopulateGroup(plan.UniversalGroup, plan.UniversalCandidates, detected: true);
            PopulateGroup(plan.NvidiaGroup, plan.NvidiaCandidates, detected: gpuInfo.VendorType == GpuVendorType.Nvidia);
            PopulateGroup(plan.AmdGroup, plan.AmdCandidates, detected: gpuInfo.VendorType == GpuVendorType.Amd);
            return plan;
        }

        private static void PopulateGroup(GpuGroupSummary summary, List<GpuRegistryItem> items, bool detected)
        {
            summary.IsDetected = detected;
            summary.TotalCandidates = items.Count;
            summary.ApplicableCount = items.Count(i => i.IsApplicable);
            summary.OptimizedCount = items.Count(i => i.Status == RegistryValueStatus.AlreadyConfigured);
            summary.PendingCount = items.Count(i => i.CanApply);
            summary.NotApplicableCount = items.Count(i => !i.IsApplicable);
            summary.StatusBadge = !detected && items.Count == 0
                ? "NOT DETECTED"
                : summary.PendingCount > 0 ? "ELIGIBLE" : "OPTIMIZED";
        }

        public (int Succeeded, int Failed, List<string> Logs) ApplyGroup(GpuVendorScope scope, HardwareSnapshot hw)
        {
            var plan = BuildPlan(hw, "Normal", forceRescan: true);
            var targetItems = scope switch
            {
                GpuVendorScope.Universal => plan.UniversalCandidates,
                GpuVendorScope.Nvidia => plan.NvidiaCandidates,
                GpuVendorScope.Amd => plan.AmdCandidates,
                _ => new List<GpuRegistryItem>()
            };
            return ApplyItems(targetItems);
        }

        public (int Succeeded, int Failed, List<string> Logs) ApplySelected(IEnumerable<string> selectedIds, HardwareSnapshot hw)
        {
            var idSet = new HashSet<string>(selectedIds ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var items = GpuRegistryValueEngine.Instance.ScanAllGpuOptimizations("Normal", forceRescan: true)
                .Where(i => idSet.Contains(i.Id))
                .ToList();
            return ApplyItems(items);
        }

        private static (int Succeeded, int Failed, List<string> Logs) ApplyItems(List<GpuRegistryItem> items)
        {
            int okCount = 0;
            int failCount = 0;
            var logs = new List<string>();
            foreach (var item in items)
            {
                if (!item.CanApply)
                {
                    logs.Add($"{item.Id}: {item.StatusText} ({item.WhyApplicable})");
                    continue;
                }
                var (ok, msg) = GpuRegistryValueEngine.Instance.ApplyOptimization(item);
                if (ok) okCount++;
                else failCount++;
                logs.Add($"{item.Id}: {msg}");
            }
            return (okCount, failCount, logs);
        }
    }
}
