using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using BiosOptimizer.Core.Implementations;
using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;
using Xunit;

namespace BiosOptimizer.Core.Tests
{
    /// <summary>
    /// Catalog integrity: every shipped V3 profile entry must resolve to a registered
    /// IActionHandler (no disconnected / fake entries) and be structurally valid. Pure
    /// static verification (no host mutation, no OS access).
    /// </summary>
    public sealed class ProfileCatalogIntegrityTests
    {
        private static string FindProfilesDir()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, "profiles");
                if (Directory.Exists(candidate) && Directory.GetFiles(candidate, "*.json").Length > 0)
                    return candidate;
                dir = dir.Parent;
            }
            throw new DirectoryNotFoundException("profiles directory not found above " + AppContext.BaseDirectory);
        }

        /// <summary>Registry built from the production handler types (not constructed; only ActionName is read), mirroring host DI registration.</summary>
        private static ActionRegistry BuildRegistry()
        {
            var registry = new ActionRegistry();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Type t in typeof(IActionHandler).Assembly.GetTypes()
                         .Where(t => t.IsClass && !t.IsAbstract && typeof(IActionHandler).IsAssignableFrom(t)))
            {
                var inst = (IActionHandler)RuntimeHelpers.GetUninitializedObject(t);
                Assert.False(string.IsNullOrWhiteSpace(inst.ActionName), t.Name + " has empty ActionName");
                Assert.True(seen.Add(inst.ActionName), "duplicate handler for action " + inst.ActionName);
                registry.RegisterHandler(inst);
            }
            return registry;
        }

        private static List<(string File, OptimizationEntry Entry)> LoadAllEntries()
        {
            string dir = FindProfilesDir();
            var repo = new ProfileRepository(dir);
            var all = new List<(string, OptimizationEntry)>();
            foreach (string file in Directory.GetFiles(dir, "*.json"))
            {
                var profile = repo.LoadProfile(Path.GetFileNameWithoutExtension(file));
                if (profile == null) continue;
                foreach (var e in profile.Entries) all.Add((Path.GetFileName(file), e));
            }
            return all;
        }

        [Fact]
        public void EveryProfileEntry_ResolvesToARegisteredHandler()
        {
            var registry = BuildRegistry();
            var entries = LoadAllEntries();
            Assert.NotEmpty(entries);

            var unresolved = entries
                .Where(x => registry.GetHandler(x.Entry.Action) == null)
                .Select(x => $"{x.File}:{x.Entry.Id} -> '{x.Entry.Action}'")
                .ToList();

            Assert.True(unresolved.Count == 0,
                "Profile entries with no backing handler (would be disconnected/fake):\n" + string.Join("\n", unresolved));
        }

        /// <summary>
        /// The second (delegate-driven) catalog, OptimizationCatalog, backs the non-primary presets. Every active
        /// mutating item must carry real Execute + Verify + readback delegates and a rollback when it claims support;
        /// read-only diagnostics must not claim a mutation path.
        /// </summary>
        [Fact]
        public void EveryActiveCatalogItem_IsFullyWiredForExecuteVerifyReadback()
        {
            var problems = new List<string>();
            var items = OptimizationCatalog.Instance.GetAll();
            Assert.NotEmpty(items);
            Assert.Equal(items.Count, items.Select(i => i.OptimizationId).Distinct(StringComparer.OrdinalIgnoreCase).Count());

            foreach (var m in items.Where(i => i.IsActive))
            {
                bool readOnly = string.Equals(m.ExecutionMethod, "DiagnosticReadOnly", StringComparison.OrdinalIgnoreCase);
                if (string.IsNullOrWhiteSpace(m.Name)) problems.Add($"{m.OptimizationId}: empty name");
                if (m.ReadCurrentState == null) problems.Add($"{m.OptimizationId}: no ReadCurrentState (cannot report real state)");
                if (readOnly) continue;
                if (m.Execute == null) problems.Add($"{m.OptimizationId}: no Execute delegate (disconnected)");
                if (m.Verify == null) problems.Add($"{m.OptimizationId}: no Verify delegate (cannot read back)");
                if (m.RollbackSupport && m.Rollback == null) problems.Add($"{m.OptimizationId}: claims RollbackSupport but has no Rollback delegate");
            }
            Assert.True(problems.Count == 0, string.Join("\n", problems));
        }

        [Fact]
        public void EveryProfileEntry_HasRequiredFieldsAndIsUniquePerProfile()
        {
            var entries = LoadAllEntries();
            var problems = new List<string>();
            foreach (var (file, e) in entries)
            {
                if (string.IsNullOrWhiteSpace(e.Id)) problems.Add($"{file}: entry with empty id");
                if (string.IsNullOrWhiteSpace(e.Action)) problems.Add($"{file}:{e.Id}: empty action");
                if (string.IsNullOrWhiteSpace(e.DisplayName)) problems.Add($"{file}:{e.Id}: empty displayName");
            }
            foreach (var group in entries.GroupBy(x => x.File))
            {
                foreach (var dup in group.GroupBy(x => x.Entry.Id).Where(g => g.Count() > 1))
                    problems.Add($"{group.Key}: duplicate id {dup.Key}");
            }
            Assert.True(problems.Count == 0, string.Join("\n", problems));
        }
    }
}

