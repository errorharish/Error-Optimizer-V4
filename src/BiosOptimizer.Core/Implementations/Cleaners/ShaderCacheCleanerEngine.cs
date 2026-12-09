using BiosOptimizer.Core.Interfaces;
using BiosOptimizer.Core.Models;

namespace BiosOptimizer.Core.Implementations.Cleaners;

public class ShaderCacheCleanerEngine : ICleanerEngine
{
    public string EngineId => "shader-cache";
    public string DisplayName => "Shader Cache Cleanup";

    private static List<string> ResolveShaderCacheDirectories()
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var profileRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string currentLocal = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(currentLocal))
        {
            foreach (var rel in new[]
            {
                "D3DSCache",
                Path.Combine("NVIDIA", "DXCache"),
                Path.Combine("NVIDIA", "GLCache"),
                Path.Combine("AMD", "DxCache"),
                Path.Combine("Intel", "ShaderCache")
            })
            {
                dirs.Add(Path.Combine(currentLocal, rel));
            }
        }

        try
        {
            string usersRoot = Path.Combine(Path.GetPathRoot(Environment.SystemDirectory) ?? @"C:\", "Users");
            if (Directory.Exists(usersRoot))
            {
                foreach (var dir in Directory.EnumerateDirectories(usersRoot))
                {
                    string name = Path.GetFileName(dir);
                    if (name.Equals("Public", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Default", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("Default User", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("All Users", StringComparison.OrdinalIgnoreCase))
                        continue;
                    profileRoots.Add(dir);
                }
            }
        }
        catch { }

        foreach (var profile in profileRoots)
        {
            string local = Path.Combine(profile, "AppData", "Local");
            foreach (var rel in new[]
            {
                "D3DSCache",
                Path.Combine("NVIDIA", "DXCache"),
                Path.Combine("NVIDIA", "GLCache"),
                Path.Combine("AMD", "DxCache"),
                Path.Combine("Intel", "ShaderCache")
            })
            {
                dirs.Add(Path.Combine(local, rel));
            }
        }

        return dirs.ToList();
    }

    public CleanupScanDto Scan()
    {
        var scan = new CleanupScanDto
        {
            Category = "Shader Cache",
            IsSafeToClean = true
        };

        foreach (var dir in ResolveShaderCacheDirectories())
        {
            if (Directory.Exists(dir))
            {
                try
                {
                    foreach (var f in SafeEnumerateFiles(dir))
                    {
                        try
                        {
                            var info = new FileInfo(f);
                            scan.TotalSizeInBytes += info.Length;
                            scan.FileCount++;
                        }
                        catch { }
                    }
                    scan.ScannedPaths.Add(dir);
                }
                catch { }
            }
        }

        return scan;
    }

    public (long CleanedBytes, int DeletedFiles, int SkippedFiles) CleanDetailed(CancellationToken ct = default)
    {
        long cleanedBytes = 0;
        int deletedFiles = 0;
        int skippedFiles = 0;

        foreach (var dir in ResolveShaderCacheDirectories())
        {
            if (ct.IsCancellationRequested) break;
            if (!Directory.Exists(dir)) continue;

            try
            {
                foreach (var f in SafeEnumerateFiles(dir))
                {
                    if (ct.IsCancellationRequested) break;
                    try
                    {
                        var info = new FileInfo(f);
                        var len = info.Length;
                        if ((info.Attributes & FileAttributes.ReadOnly) != 0)
                            info.Attributes &= ~FileAttributes.ReadOnly;
                        File.Delete(f);
                        if (!File.Exists(f))
                        {
                            cleanedBytes += len;
                            deletedFiles++;
                        }
                        else
                        {
                            skippedFiles++;
                        }
                    }
                    catch
                    {
                        skippedFiles++;
                    }
                }
            }
            catch { }
        }

        return (cleanedBytes, deletedFiles, skippedFiles);
    }

    public long Clean() => CleanDetailed().CleanedBytes;

    private static IEnumerable<string> SafeEnumerateFiles(string rootPath)
    {
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath)) yield break;

        var stack = new Stack<string>();
        stack.Push(rootPath);

        while (stack.Count > 0)
        {
            string current = stack.Pop();

            string[] subDirs;
            try
            {
                subDirs = Directory.GetDirectories(current);
            }
            catch
            {
                continue;
            }

            foreach (var sd in subDirs)
            {
                stack.Push(sd);
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(current);
            }
            catch
            {
                continue;
            }

            foreach (var f in files)
            {
                yield return f;
            }
        }
    }
}
