#nullable enable
using System;
using System.IO;

namespace BiosOptimizer.Core.Common
{
    /// <summary>
    /// Test isolation switches. Only the test assemblies (InternalsVisibleTo) can set them; nothing in
    /// configuration, the registry or the environment can, so production behaviour never changes.
    /// </summary>
    public static class HostIsolation
    {
        internal static string? DataRootOverride { get; set; }
        internal static bool BlockHostMutations { get; set; }

        /// <summary>%ProgramData%, or a temporary stand-in while tests are isolated.</summary>
        public static string CommonAppData => Resolve(Environment.SpecialFolder.CommonApplicationData, "ProgramData");

        /// <summary>%LocalAppData%, or a temporary stand-in while tests are isolated.</summary>
        public static string LocalAppData => Resolve(Environment.SpecialFolder.LocalApplicationData, "LocalAppData");

        /// <summary>Call immediately before changing real Windows state. Throws only while tests are isolated.</summary>
        public static void DemandHostMutation(string operation)
        {
            if (BlockHostMutations)
                throw new InvalidOperationException($"Unmocked host mutation blocked by test isolation: {operation}");
        }

        private static string Resolve(Environment.SpecialFolder folder, string standIn) =>
            DataRootOverride is { } root ? Path.Combine(root, standIn) : Environment.GetFolderPath(folder);
    }
}
