using System;
using System.IO;
using System.Linq;
using BiosOptimizer.Core.Implementations.Cleaners;
using BiosOptimizer.Core.Implementations.Storage;
using Xunit;

namespace BiosOptimizer.Core.Tests;

public class StorageBackendIntegrationTests
{
    [Fact]
    public void GetDrives_ReturnsRealWindowsFixedDrivesWithValidCapacities()
    {
        var drives = new StorageEngine().GetDrives();
        Assert.NotEmpty(drives);

        var sys = drives.FirstOrDefault(d => d.IsSystemDrive) ?? drives.First();
        Assert.False(string.IsNullOrWhiteSpace(sys.Letter));
        Assert.True(sys.TotalGb > 0);
        Assert.True(sys.FreeGb >= 0);
        Assert.True(sys.UsedGb >= 0);
        Assert.InRange(sys.UsagePercentage, 0, 100);
    }

    [Fact]
    public void StorageCleanerEngine_BuildAndScanCategories_CoversAllNineExpectedIds()
    {
        var cleaner = new StorageCleanerEngine();
        var categories = StorageCleanerEngine.BuildCategories();

        var expectedIds = new[]
        {
            "temp-files",
            "windows-update-cache",
            "delivery-opt-cache",
            "thumbnail-cache",
            "browser-cache",
            "crash-dumps",
            "log-files",
            "temp-appdata",
            "shader-cache"
        };

        foreach (var id in expectedIds)
        {
            var cat = categories.FirstOrDefault(c => c.Id == id);
            Assert.NotNull(cat);
            cleaner.ScanCategory(cat!);
            Assert.True(cat!.IsScanned);
            Assert.True(cat.DetectedBytes >= 0);
            Assert.True(cat.FileCount >= 0);
        }
    }

    [Fact]
    public void DeleteStorageFiles_DeletesIsolatedTempFileAndBlocksProtectedSystemPaths()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"eo_storage_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string tempFile = Path.Combine(tempDir, "sample_cleanup_target.tmp");
        File.WriteAllBytes(tempFile, new byte[4096]);

        try
        {
            var cleaner = new StorageCleanerEngine();

            // 1. Real controlled temp file deletion (permanent=true to avoid polluting Recycle Bin)
            var delResult = cleaner.DeleteStorageFiles(new[] { tempFile }, moveToRecycleBin: false);
            Assert.True(delResult.Success);
            Assert.Equal(1, delResult.DeletedCount);
            Assert.True(delResult.ReclaimedBytes >= 4096);
            Assert.False(File.Exists(tempFile));

            // 2. Protected system file path must be blocked by SecureStoragePathValidator
            string winExe = Path.Combine(Environment.SystemDirectory, "notepad.exe");
            var blockedResult = cleaner.DeleteStorageFiles(new[] { winExe }, moveToRecycleBin: false);
            Assert.Equal(0, blockedResult.DeletedCount);
            Assert.True(blockedResult.SkippedCount > 0 || blockedResult.FailedCount > 0);
            Assert.True(File.Exists(winExe));
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void FindLargeFiles_ScansIsolatedTempDirectoryAndReturnsValidDtoFields()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"eo_large_scan_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        string bigFile = Path.Combine(tempDir, "large_sample.bin");
        File.WriteAllBytes(bigFile, new byte[2 * 1024 * 1024]);

        try
        {
            var cleaner = new StorageCleanerEngine();
            var found = cleaner.FindLargeFiles(tempDir, 1024 * 1024, default);
            Assert.Contains(found, f => string.Equals(f.FullPath, bigFile, StringComparison.OrdinalIgnoreCase) && f.SizeBytes >= 2 * 1024 * 1024);
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }
}
