#nullable enable
using System;
using System.IO;
using BiosOptimizer.Core.Implementations;
using Xunit;

namespace BiosOptimizer.Core.Tests
{
    public sealed class WorkloadCustomAppTests : IDisposable
    {
        private readonly string _tempDir;

        public WorkloadCustomAppTests()
        {
            _tempDir = Path.Combine(Path.GetTempPath(), $"eo_custom_app_cfg_{Guid.NewGuid():N}");
            Directory.CreateDirectory(_tempDir);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempDir))
                    Directory.Delete(_tempDir, recursive: true);
            }
            catch { }
        }

        private string CreateDummyExe(string fileName)
        {
            string full = Path.Combine(_tempDir, fileName);
            File.WriteAllBytes(full, new byte[] { 0x4D, 0x5A, 0x90, 0x00 }); // MZ header
            return full;
        }

        [Fact]
        public void InspectCustomExecutable_AcceptsValidExe_AndRejectsInvalidMissingInaccessibleAndProtectedPaths()
        {
            string validExe = CreateDummyExe("UnrealCustomClient.exe");
            var ok = WorkloadOptimizationEngine.InspectCustomExecutable(validExe);
            Assert.True(ok.IsValid);
            Assert.Equal(Path.GetFullPath(validExe), ok.NormalizedPath);
            Assert.Equal("UnrealCustomClient.exe", ok.ExecutableFileName);
            Assert.Equal("UnrealCustomClient", ok.DisplayName);
            Assert.Equal("GAMES", ok.CategoryLabel);

            // Empty / whitespace / invalid chars / relative path / non-.exe / directory / missing
            Assert.False(WorkloadOptimizationEngine.InspectCustomExecutable("").IsValid);
            Assert.False(WorkloadOptimizationEngine.InspectCustomExecutable(@"relative\app.exe").IsValid);
            string nonExe = Path.Combine(_tempDir, "script.bat");
            File.WriteAllText(nonExe, "@echo off");
            Assert.False(WorkloadOptimizationEngine.InspectCustomExecutable(nonExe).IsValid);
            Assert.False(WorkloadOptimizationEngine.InspectCustomExecutable(_tempDir).IsValid);
            Assert.False(WorkloadOptimizationEngine.InspectCustomExecutable(Path.Combine(_tempDir, "missing_game.exe")).IsValid);

            // Windows system directory / critical executable blocked by safety policy
            string winNotepad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "notepad.exe");
            if (File.Exists(winNotepad))
            {
                var sysRes = WorkloadOptimizationEngine.InspectCustomExecutable(winNotepad);
                Assert.False(sysRes.IsValid);
                Assert.Contains("protected Windows OS", sysRes.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }

            // Locked / inaccessible executable rejected cleanly
            string lockedExe = CreateDummyExe("LockedBinary.exe");
            using (var exclusive = new FileStream(lockedExe, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var lockedRes = WorkloadOptimizationEngine.InspectCustomExecutable(lockedExe);
                Assert.False(lockedRes.IsValid);
                Assert.Contains("cannot be accessed", lockedRes.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Fact]
        public void RegisterCustomApplication_HandlesRegistrationDuplicatesUpdateRemoval_AndPersistsAcrossRestart()
        {
            string configPath = Path.Combine(_tempDir, "workload_optimizer_config.json");
            string gameExe = CreateDummyExe("SpaceSimEngine.exe");
            string creativeExe = CreateDummyExe("ColorGradeStudio.exe");

            var engine1 = new WorkloadOptimizationEngine(configPath, autoStartMonitor: false);

            // Invalid registration must never register anything
            var bad = engine1.RegisterCustomApplication(null, "Broken App", Path.Combine(_tempDir, "absent.exe"), "GAMES");
            Assert.False(bad.Success);
            Assert.DoesNotContain(engine1.CustomProfiles, p => p.ApplicationName == "Broken App");

            // Valid registration populates inventory + CustomProfiles + persists on disk
            var reg = engine1.RegisterCustomApplication(null, "Space Sim Client", gameExe, "GAMES");
            Assert.True(reg.Success, reg.Error);
            Assert.NotNull(reg.Item);
            Assert.NotNull(reg.Profile);
            Assert.Equal(Path.GetFullPath(gameExe), reg.Item!.InstallationPath);
            Assert.True(reg.Item.IsCustomPath);
            Assert.Equal(WorkloadType.Gaming, reg.Item.Type);

            // Duplicate path or duplicate exe rejected safely
            var dupPath = engine1.RegisterCustomApplication(null, "Duplicate Name", gameExe, "GAMES");
            Assert.False(dupPath.Success);
            Assert.Contains("already", dupPath.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // Update existing entry cleanly
            var upd = engine1.RegisterCustomApplication(reg.Profile!.Id, "Space Sim Studio", gameExe, "CREATIVE", isUpdate: true);
            Assert.True(upd.Success, upd.Error);
            Assert.Equal("Space Sim Studio", upd.Item!.DisplayName);
            Assert.Equal(WorkloadType.Creative, upd.Item.Type);

            // Add second app
            var reg2 = engine1.RegisterCustomApplication(null, "Color Grade", creativeExe, "VIDEO AI");
            Assert.True(reg2.Success, reg2.Error);

            // Simulate application restart: fresh instance loading same JSON config
            var engineAfterRestart = new WorkloadOptimizationEngine(configPath, autoStartMonitor: false);
            var persisted1 = Assert.Single(engineAfterRestart.CustomProfiles, p => p.Id == reg.Profile.Id);
            Assert.Equal("Space Sim Studio", persisted1.ApplicationName);
            Assert.Equal(WorkloadType.Creative, persisted1.Type);
            Assert.Equal(Path.GetFullPath(gameExe), persisted1.InstallationPath);

            var persistedInv1 = Assert.Single(engineAfterRestart.InstalledInventory, i => i.IsCustomPath && i.Id == reg.Profile.Id);
            Assert.Equal("Space Sim Studio", persistedInv1.DisplayName);
            Assert.Equal(WorkloadType.Creative, persistedInv1.Type);

            Assert.Single(engineAfterRestart.CustomProfiles, p => p.ApplicationName == "Color Grade");

            // Remove second app & confirm removal persists after restart
            var rem = engineAfterRestart.RemoveCustomApplication(reg2.Profile!.Id, null, null);
            Assert.True(rem.Removed);

            var engineAfterSecondRestart = new WorkloadOptimizationEngine(configPath, autoStartMonitor: false);
            Assert.DoesNotContain(engineAfterSecondRestart.CustomProfiles, p => p.ApplicationName == "Color Grade");
            Assert.Single(engineAfterSecondRestart.CustomProfiles, p => p.Id == reg.Profile.Id);
        }

        [Fact]
        public void RegisterCustomApplication_AllowsDistinctDirectoriesSharingExeName_AndPreservesAcrossRestart()
        {
            string configPath = Path.Combine(_tempDir, "workload_shared_exe_config.json");
            string dirA = Path.Combine(_tempDir, "CustomA");
            string dirB = Path.Combine(_tempDir, "CustomB");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);

            string exeA = Path.Combine(dirA, "HD-Player.exe");
            string exeB = Path.Combine(dirB, "HD-Player.exe");
            File.WriteAllBytes(exeA, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });
            File.WriteAllBytes(exeB, new byte[] { 0x4D, 0x5A, 0x90, 0x00 });

            var engine = new WorkloadOptimizationEngine(configPath, autoStartMonitor: false);
            var regA = engine.RegisterCustomApplication(null, "Emulator Instance A", exeA, "EMULATORS");
            var regB = engine.RegisterCustomApplication(null, "Emulator Instance B", exeB, "EMULATORS");

            Assert.True(regA.Success, regA.Error);
            Assert.True(regB.Success, regB.Error);
            Assert.NotEqual(regA.Profile!.Id, regB.Profile!.Id);
            Assert.NotEqual(regA.Item!.CanonicalAppId, regB.Item!.CanonicalAppId);

            // Normalized same path must still be rejected as duplicate
            string altSlashA = exeA.Replace('\\', '/');
            var dupSamePath = engine.RegisterCustomApplication(null, "Duplicate Path A", altSlashA, "EMULATORS");
            Assert.False(dupSamePath.Success);
            Assert.Contains("already", dupSamePath.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);

            // Verify persistence and InstallationRoot across fresh restart
            var restarted = new WorkloadOptimizationEngine(configPath, autoStartMonitor: false);
            var restoredA = Assert.Single(restarted.InstalledInventory, i => i.IsCustomPath && i.Id == regA.Profile.Id);
            var restoredB = Assert.Single(restarted.InstalledInventory, i => i.IsCustomPath && i.Id == regB.Profile.Id);
            Assert.Equal(Path.GetFullPath(dirA), restoredA.InstallationRoot);
            Assert.Equal(Path.GetFullPath(dirB), restoredB.InstallationRoot);
        }

        [Fact]
        public void MatchesProcess_StrictlyDistinguishesMsiAppPlayer5FromBlueStacks5_AndSeparatesHelpers()
        {
            var msiItem = new InstalledWorkloadItem
            {
                CanonicalAppId = CanonicalWorkloadIds.MsiAppPlayer,
                DisplayName = "MSI App Player / MSI 5",
                Type = WorkloadType.Emulator,
                ExecutableName = "HD-Player",
                ExecutableAliases = new List<string> { "HD-Player", "BlueStacks" },
                InstallationPath = @"C:\Program Files\BlueStacks_msi5\HD-Player.exe",
                InstallationRoot = @"C:\Program Files\BlueStacks_msi5"
            };

            var bs5Item = new InstalledWorkloadItem
            {
                CanonicalAppId = CanonicalWorkloadIds.BlueStacks5,
                DisplayName = "BlueStacks 5",
                Type = WorkloadType.Emulator,
                ExecutableName = "HD-Player",
                ExecutableAliases = new List<string> { "HD-Player", "BlueStacks" },
                InstallationPath = @"D:\Apps\BlueStacks_nxt\HD-Player.exe",
                InstallationRoot = @"D:\Apps\BlueStacks_nxt"
            };

            Assert.True(WorkloadOptimizationEngine.MatchesProcess(msiItem, @"c:\program files\bluestacks_msi5\hd-player.exe", "hd-player", ""));
            Assert.False(WorkloadOptimizationEngine.MatchesProcess(msiItem, @"d:\apps\bluestacks_nxt\hd-player.exe", "hd-player", ""));

            Assert.True(WorkloadOptimizationEngine.MatchesProcess(bs5Item, @"d:\apps\bluestacks_nxt\hd-player.exe", "hd-player", ""));
            Assert.False(WorkloadOptimizationEngine.MatchesProcess(bs5Item, @"c:\program files\bluestacks_msi5\hd-player.exe", "hd-player", ""));

            // Helper / ADB / MultiInstance executables must not match player binaries
            Assert.False(WorkloadOptimizationEngine.MatchesProcess(bs5Item, @"d:\apps\bluestacks_nxt\hd-adb.exe", "hd-adb", ""));
            Assert.False(WorkloadOptimizationEngine.MatchesProcess(msiItem, @"c:\program files\bluestacks_msi5\bstksvc.exe", "bstksvc", ""));
        }
    }
}
