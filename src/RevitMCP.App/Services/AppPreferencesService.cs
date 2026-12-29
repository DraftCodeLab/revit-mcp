using System;
using System.Collections.Generic;
using System.IO;
using RevitMCP.Shared;

namespace RevitMCP.App.Services
{
    public static class AppPreferencesService
    {
        public static string FormatCacheStats()
        {
            long bytes = 0;
            int files = 0;

            CountDirectoryFiles(McpStorageContext.CacheDirectory, ref bytes, ref files);
            foreach (string legacyDir in GetLegacyTempCacheDirectories())
            {
                CountDirectoryFiles(legacyDir, ref bytes, ref files);
            }

            double mb = bytes / (1024.0 * 1024.0);
            return $"{mb:0.00} MB ({files} files)";
        }

        public static void ClearAllCaches()
        {
            TryClearDirectory(McpStorageContext.CacheDirectory, removeRootIfEmpty: false);
            foreach (string legacyDir in GetLegacyTempCacheDirectories())
            {
                TryClearDirectory(legacyDir, removeRootIfEmpty: true);
            }
        }

        public static string[] GetLegacyTempCacheDirectories()
        {
            string tempRoot = Path.GetTempPath();
            string tempBase = Path.Combine(tempRoot, McpStorageContext.McpName);
            var dirs = new List<string>
            {
                Path.Combine(tempBase, "db"),
                Path.Combine(tempBase, "db-dumps"),
                Path.Combine(tempBase, "scripts"),
                Path.Combine(tempBase, "outputs")
            };

            if (string.Equals(McpStorageContext.McpName, McpStorageContext.DefaultMcpName, StringComparison.OrdinalIgnoreCase))
            {
                dirs.Add(Path.Combine(tempRoot, "RevitMCP_Dxf"));
                dirs.Add(Path.Combine(tempRoot, "RevitMCP_Images"));
            }

            return dirs.ToArray();
        }

        private static void CountDirectoryFiles(string dir, ref long bytes, ref int files)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        bytes += new FileInfo(f).Length;
                        files++;
                    }
                    catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("AppPreferencesService", caughtEx); }
                }
            }
            catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("AppPreferencesService", caughtEx); }
        }

        private static void TryClearDirectory(string dir, bool removeRootIfEmpty)
        {
            if (!Directory.Exists(dir)) return;
            try
            {
                foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                {
                    try { File.Delete(f); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("AppPreferencesService", caughtEx); }
                }

                string[] subDirs = Directory.GetDirectories(dir, "*", SearchOption.AllDirectories);
                Array.Sort(subDirs, (a, b) => b.Length.CompareTo(a.Length));
                foreach (string sub in subDirs)
                {
                    try
                    {
                        if (Directory.Exists(sub) &&
                            Directory.GetFiles(sub).Length == 0 &&
                            Directory.GetDirectories(sub).Length == 0)
                        {
                            Directory.Delete(sub, false);
                        }
                    }
                    catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("AppPreferencesService", caughtEx); }
                }

                if (removeRootIfEmpty &&
                    Directory.Exists(dir) &&
                    Directory.GetFiles(dir).Length == 0 &&
                    Directory.GetDirectories(dir).Length == 0)
                {
                    Directory.Delete(dir, false);
                }
            }
            catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("AppPreferencesService", caughtEx); }
        }
    }
}
