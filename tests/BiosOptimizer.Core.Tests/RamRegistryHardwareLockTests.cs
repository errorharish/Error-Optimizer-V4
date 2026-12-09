using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BiosOptimizer.Core.Common;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Implementations.RegistryValues;
using Microsoft.Win32;
using Xunit;

namespace BiosOptimizer.Core.Tests;

[Collection("RamRegistrySerial")]
public class RamRegistryHardwareLockTests : IDisposable
{
    private const string SubKey = @"SYSTEM\CurrentControlSet\Control";
    private const string ValueName = "SvcHostSplitThresholdInKB";
    private readonly object? _origRegVal;
    private readonly string _snapshotFile;
    private readonly string? _origSnapshotJson;

    public RamRegistryHardwareLockTests()
    {
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = baseKey.OpenSubKey(SubKey, false);
            _origRegVal = key?.GetValue(ValueName);
        }
        catch { }

        _snapshotFile = Path.Combine(AppEnvironment.ResolveWritableDataDirectory("RegistryValues"), "RegistryValueSnapshots.json");
        _origSnapshotJson = File.Exists(_snapshotFile) ? File.ReadAllText(_snapshotFile) : null;
    }

    public void Dispose()
    {
        MachineRegistryValueEngine.Instance.SetHardwareProfileProvider(null);
        if (BiosOptimizer.Tests.Isolation.LiveTests.Enabled) // writes HKLM
        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var writeKey = baseKey.CreateSubKey(SubKey, RegistryKeyPermissionCheck.ReadWriteSubTree);
            if (writeKey != null)
            {
                if (_origRegVal != null)
                    writeKey.SetValue(ValueName, Convert.ToInt32(_origRegVal), RegistryValueKind.DWord);
                else
                    writeKey.DeleteValue(ValueName, false);
            }
        }
        catch { }

        try
        {
            if (_origSnapshotJson != null)
                File.WriteAllText(_snapshotFile, _origSnapshotJson);
            else if (File.Exists(_snapshotFile))
                File.Delete(_snapshotFile);
        }
        catch { }
    }

    private static HardwareProfile MakeProfile(double installedGb, double? usableGb = null) => new()
    {
        InstalledRamGb = installedGb,
        RamTotalGb = usableGb ?? Math.Max(0, installedGb - 0.2),
        CpuPhysicalCores = 8,
        CpuLogicalCores = 16,
        WindowsVersion = "Windows 11",
        StorageType = "Fixed Storage"
    };

    [Theory]
    [InlineData(8, 0x00800000L)]
    [InlineData(16, 0x01000000L)]
    [InlineData(24, 0x01800000L)]
    [InlineData(32, 0x02000000L)]
    [InlineData(64, 0x04000000L)]
    public void MockedHardwareProfile_SelectsExactTier_MarksAllOthersIneligible_AndRejectsAllMismatches(
        long ramGb,
        long expectedKb)
    {
        var engine = new MachineRegistryValueEngine(() => MakeProfile(ramGb));
        var item = engine.ScanAllValues().Single(i => i.Id == "val.svchost.split_threshold");

        Assert.True(item.HardwareDetectionAvailable);
        Assert.Equal("DETECTED", item.HardwareDetectionStatus);
        Assert.Equal(ramGb, item.EligibleRamTierGb);
        Assert.Equal(ramGb, item.RecommendedRamTierGb);
        Assert.Equal(expectedKb, item.RecommendedSplitThresholdKb);
        Assert.Equal((uint)expectedKb, Convert.ToUInt32(item.CandidateValueRaw));

        Assert.Equal(MachineRegistryValueEngine.SupportedRamTiersGb.Length, item.RamTierOptions.Count);
        var eligibleOptions = item.RamTierOptions.Where(o => o.IsEligible).ToList();
        var eligibleSingle = Assert.Single(eligibleOptions);
        Assert.Equal(ramGb, eligibleSingle.TierGb);
        Assert.Equal("ELIGIBLE", eligibleSingle.EligibilityState);

        foreach (var opt in item.RamTierOptions.Where(o => o.TierGb != ramGb))
        {
            Assert.False(opt.IsEligible);
            Assert.Equal("INELIGIBLE", opt.EligibilityState);

            // Reject mismatched ramGbOverride (both lower and higher)
            bool okTier = engine.ApplyRegistryValueWithSelection("val.svchost.split_threshold", null, opt.TierGb, out _, out string tierMsg);
            Assert.False(okTier);
            Assert.Contains("INELIGIBLE", tierMsg, StringComparison.OrdinalIgnoreCase);

            // Reject mismatched kbOverride (simulating tampered IPC request)
            bool okKb = engine.ApplyRegistryValueWithSelection("val.svchost.split_threshold", opt.ThresholdKb, null, out _, out string kbMsg);
            Assert.False(okKb);
            Assert.Contains("INELIGIBLE", kbMsg, StringComparison.OrdinalIgnoreCase);

            // Reject direct item tampering against ApplyRegistryValue
            item.CandidateValueRaw = (uint)opt.ThresholdKb;
            bool okDirect = engine.ApplyRegistryValue(item, out string directMsg);
            Assert.False(okDirect);
            Assert.Contains("INELIGIBLE", directMsg, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData(0.0)]   // Unavailable
    [InlineData(20.0)]  // Ambiguous between 16 and 24 GB
    public void UnavailableOrAmbiguousHardware_DisablesMutationAndReportsUnavailable(double badRamGb)
    {
        var engine = new MachineRegistryValueEngine(() => MakeProfile(badRamGb, badRamGb));
        var item = engine.ScanAllValues().Single(i => i.Id == "val.svchost.split_threshold");

        Assert.False(item.HardwareDetectionAvailable);
        Assert.Equal("HARDWARE DETECTION UNAVAILABLE", item.HardwareDetectionStatus);
        Assert.Null(item.EligibleRamTierGb);
        Assert.Equal(RegistryValueStatus.NotApplicable, item.Status);
        Assert.False(item.IsApplicable);
        Assert.Contains("HARDWARE DETECTION UNAVAILABLE", item.WhyApplicable);
        Assert.All(item.RamTierOptions, o =>
        {
            Assert.False(o.IsEligible);
            Assert.Equal("INELIGIBLE", o.EligibilityState);
        });

        bool applyOk = engine.ApplyRegistryValueWithSelection("val.svchost.split_threshold", null, 16, out _, out string applyMsg);
        Assert.False(applyOk);
        Assert.Contains("HARDWARE DETECTION UNAVAILABLE", applyMsg);

        bool rollbackOk = engine.RollbackRegistryValue(item, out string rbMsg);
        Assert.False(rollbackOk);
        Assert.Contains("HARDWARE DETECTION UNAVAILABLE", rbMsg);
    }

    [BiosOptimizer.Tests.Isolation.LiveFact]
    public void RealApplyBackupReadbackAndRollback_WorkForDetectedHardwareTier()
    {
        var engine = new MachineRegistryValueEngine();
        Assert.True(engine.TryResolveCurrentRamTier(out _, out long detectedTier, out uint expectedDword, out _));

        // 1. Apply strictly for detected tier
        bool ok = engine.ApplyRegistryValueWithSelection("val.svchost.split_threshold", expectedDword, detectedTier, out var appliedItem, out string msg);
        Assert.True(ok, $"Expected Apply to succeed for detected {detectedTier} GB tier, got: {msg}");
        Assert.NotNull(appliedItem);
        Assert.Equal(expectedDword, Convert.ToUInt32(appliedItem!.CandidateValueRaw));

        using (var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
        using (var verifyKey = baseKey.OpenSubKey(SubKey, false))
        {
            Assert.NotNull(verifyKey);
            Assert.Equal(RegistryValueKind.DWord, verifyKey!.GetValueKind(ValueName));
            Assert.Equal(expectedDword, Convert.ToUInt32(verifyKey.GetValue(ValueName)));
        }

        // 2. Rollback only if a pre-existing backup snapshot was captured during this test run or prior run
        var scanned = engine.ScanAllValues().Single(i => i.Id == "val.svchost.split_threshold");
        if (scanned.HasBackup)
        {
            bool rbOk = engine.RollbackRegistryValue(scanned, out string rbMsg);
            Assert.True(rbOk, $"Expected rollback to succeed, got: {rbMsg}");
        }
    }
}
