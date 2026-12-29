using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace RevitMCP.Shared
{
    internal static class LegacyStorageMigrator
    {
        private static readonly string[] LegacyDataFiles =
        {
            "settings.json",
            "update-state.json",
            "pending-install.json",
            "activity.jsonl"
        };

        private static readonly string[] LegacyDataDirectories =
        {
            "knowledge",
            "tools",
            "logs",
            "sessions"
        };

        private static readonly string[] LegacyCacheDirectories =
        {
            "scratch",
            "updates"
        };

        public static void Migrate(string rootDirectory)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory) || !Directory.Exists(rootDirectory))
                return;

            if (!HasAnyLegacyEntries(rootDirectory))
                return;

            string mutexName = BuildMigrationMutexName(rootDirectory);
            using var mutex = new Mutex(false, mutexName);
            bool acquired = false;
            try
            {
                try
                {
                    acquired = mutex.WaitOne(TimeSpan.FromSeconds(5));
                }
                catch (AbandonedMutexException)
                {
                    acquired = true;
                }

                if (!acquired)
                    return;

                string dataDir = McpStorageContext.GetDataDirectory(rootDirectory);
                string cacheDir = McpStorageContext.GetCacheDirectory(rootDirectory);

                foreach (string fileName in LegacyDataFiles)
                {
                    string src = Path.Combine(rootDirectory, fileName);
                    if (!File.Exists(src)) continue;

                    Directory.CreateDirectory(dataDir);
                    string dst = Path.Combine(dataDir, fileName);
                    TryMoveFilePreservingDestination(src, dst);
                }

                foreach (string dirName in LegacyDataDirectories)
                {
                    string src = Path.Combine(rootDirectory, dirName);
                    if (!Directory.Exists(src)) continue;

                    Directory.CreateDirectory(dataDir);
                    string dst = Path.Combine(dataDir, dirName);
                    TryMoveOrMergeDirectory(src, dst);
                }

                foreach (string dirName in LegacyCacheDirectories)
                {
                    string src = Path.Combine(rootDirectory, dirName);
                    if (!Directory.Exists(src)) continue;

                    Directory.CreateDirectory(cacheDir);
                    string dst = Path.Combine(cacheDir, dirName);
                    TryMoveOrMergeDirectory(src, dst);
                }
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("LegacyStorageMigrator", caughtEx);
                // Best-effort migration.
            }
            finally
            {
                if (acquired)
                {
                    try { mutex.ReleaseMutex(); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("LegacyStorageMigrator", caughtEx); }
                }
            }
        }

        private static bool HasAnyLegacyEntries(string rootDirectory)
        {
            foreach (string fileName in LegacyDataFiles)
            {
                if (File.Exists(Path.Combine(rootDirectory, fileName)))
                    return true;
            }

            foreach (string dirName in LegacyDataDirectories)
            {
                if (Directory.Exists(Path.Combine(rootDirectory, dirName)))
                    return true;
            }

            foreach (string dirName in LegacyCacheDirectories)
            {
                if (Directory.Exists(Path.Combine(rootDirectory, dirName)))
                    return true;
            }

            return false;
        }

        private static void TryMoveFilePreservingDestination(string src, string dst)
        {
            try
            {
                if (!File.Exists(src) || File.Exists(dst))
                    return;

                string? dstDir = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dstDir))
                    Directory.CreateDirectory(dstDir);

                File.Move(src, dst);
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("LegacyStorageMigrator", caughtEx);
                // File may be locked by another process; leave it for next startup.
            }
        }

        private static void TryMoveOrMergeDirectory(string src, string dst)
        {
            try
            {
                if (!Directory.Exists(src))
                    return;

                if (!Directory.Exists(dst))
                {
                    try
                    {
                        Directory.Move(src, dst);
                        return;
                    }
                    catch (Exception caughtEx)
                    {
                        RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("LegacyStorageMigrator", caughtEx);
                        Directory.CreateDirectory(dst);
                    }
                }

                foreach (string file in Directory.GetFiles(src))
                {
                    string targetFile = Path.Combine(dst, Path.GetFileName(file));
                    TryMoveFilePreservingDestination(file, targetFile);
                }

                foreach (string subDir in Directory.GetDirectories(src))
                {
                    string targetSubDir = Path.Combine(dst, Path.GetFileName(subDir));
                    TryMoveOrMergeDirectory(subDir, targetSubDir);
                }

                TryDeleteEmptyDirectory(src);
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("LegacyStorageMigrator", caughtEx);
                // Best-effort per directory.
            }
        }

        private static void TryDeleteEmptyDirectory(string dir)
        {
            try
            {
                if (Directory.Exists(dir) &&
                    Directory.GetFiles(dir).Length == 0 &&
                    Directory.GetDirectories(dir).Length == 0)
                {
                    Directory.Delete(dir, false);
                }
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("LegacyStorageMigrator", caughtEx);
                // Ignore if still in use or non-empty.
            }
        }

        private static string BuildMigrationMutexName(string rootDirectory)
        {
            string normalized = Path.GetFullPath(rootDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .ToLowerInvariant();
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(normalized));
            var sb = new StringBuilder("Local\\RevitMCP-Migrate-", 48);
            for (int i = 0; i < 8; i++)
            {
                sb.Append(hash[i].ToString("x2"));
            }
            return sb.ToString();
        }
    }
}
