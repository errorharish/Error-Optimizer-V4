using System;
using System.Threading.Tasks;
using BiosOptimizer.Core.Implementations.Tools;
using Xunit;

namespace BiosOptimizer.Core.Tests;

public class ToolsBackendIntegrationTests
{
    [Theory]
    [InlineData("Temporary File Cleanup", "temp-cleanup")]
    [InlineData("Cache Cleanup", "cache-cleanup")]
    [InlineData("Component Store Cleanup", "dism-cleanup")]
    [InlineData("Memory Diagnostics Scheduler", "memory-diagnostic")]
    [InlineData("Clean Standby Memory", "standby-memory")]
    [InlineData("Reset Windows Update Cache", "reset-windows-update")]
    [InlineData("Rebuild Icon Cache", "rebuild-icon-cache")]
    [InlineData("Rebuild Thumbnail Cache", "rebuild-thumbnail-cache")]
    [InlineData("Reset Network Stack (Winsock)", "reset-winsock")]
    [InlineData("Flush DNS Resolver Cache", "flush-dns")]
    [InlineData("System File Checker (SFC)", "sfc")]
    [InlineData("DISM Component Store Repair", "dism-repair")]
    [InlineData("Restart Graphics Driver", "restart-gpu")]
    [InlineData("Clear DirectX Shader Cache", "shader-cache")]
    [InlineData("Check Disk (Read-Only Scan)", "chkdsk-scan")]
    [InlineData("Battery & Energy Report", "battery-energy-report")]
    [InlineData("Re-register Microsoft Store Apps", "reregister-store-apps")]
    [InlineData("Reboot to UEFI Firmware", "uefi-reboot")]
    public void NormalizeToolId_MapsAllEighteenFrontendToolsToRealHandlers(string frontendName, string expectedId)
    {
        Assert.Equal(expectedId, SystemToolsOrchestrator.NormalizeToolId(frontendName));
    }

    [Fact]
    public async Task ExecuteToolAsync_RejectsUnknownToolWithoutFakeSuccess()
    {
        var outcome = await SystemToolsOrchestrator.Instance.ExecuteToolAsync("nonexistent-fake-tool", confirmed: true);
        Assert.False(outcome.Success);
        Assert.Contains("Unknown tool", outcome.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteToolAsync_UnconfirmedHighRiskOperationDoesNotExecute()
    {
        var outcome = await SystemToolsOrchestrator.Instance.ExecuteToolAsync("Reboot to UEFI Firmware", confirmed: false);
        Assert.False(outcome.Success);
    }
}
