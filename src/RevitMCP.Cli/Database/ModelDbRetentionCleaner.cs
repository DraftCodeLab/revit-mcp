using System;
using System.Collections.Generic;
using System.IO;
using RevitMCP.Shared;

namespace RevitMCP.Cli.Database
{
    internal sealed class ModelDbRetentionCleaner
    {
        private readonly string _rootDirectory;
        private readonly Func<string?> _getLastSyncedDocKey;
        private readonly Func<string, string> _sanitizePathSegment;
        private readonly TimeSpan _cleanupInterval;
        private readonly TimeSpan _dbMaxAge;
        private readonly int _maxDbCount;
        private readonly long _maxTotalBytes;
        private readonly TimeSpan _orphanDumpMaxAge;

        private readonly object _cleanupLock = new();
        private DateTime _lastCleanupUtc = DateTime.MinValue;

        public ModelDbRetentionCleaner(
            string rootDirectory,
            Func<string?> getLastSyncedDocKey,
            Func<string, string> sanitizePathSegment,
            TimeSpan cleanupInterval,
            TimeSpan dbMaxAge,
            int maxDbCount,
            long maxTotalBytes,
            TimeSpan orphanDumpMaxAge)
        {
            _rootDirectory = rootDirectory;
            _getLastSyncedDocKey = getLastSyncedDocKey;
            _sanitizePathSegment = sanitizePathSegment;
            _cleanupInterval = cleanupInterval;
            _dbMaxAge = dbMaxAge;
            _maxDbCount = maxDbCount;
            _maxTotalBytes = maxTotalBytes;
            _orphanDumpMaxAge = orphanDumpMaxAge;
        }

        public int TryCleanupIfDue(string? protectedDocKey = null, DateTime? utcNow = null)
        {
            DateTime now = utcNow ?? DateTime.UtcNow;
            lock (_cleanupLock)
            {
                if (_lastCleanupUtc != DateTime.MinValue && (now - _lastCleanupUtc) < _cleanupInterval)
                {
                    return 0;
                }
                _lastCleanupUtc = now;
            }

            return CleanupStaleDatabases(
                _dbMaxAge,
                _maxDbCount,
                _maxTotalBytes,
                protectedDocKey,
                now);
        }

        public int CleanupStaleDatabases(
            TimeSpan? maxAge = null,
            int? maxCount = null,
            long? maxTotalBytes = null,
            string? protectedDocKey = null,
            DateTime? utcNow = null,
            string? dumpsDirectory = null)
        {
            DateTime now = utcNow ?? DateTime.UtcNow;
            TimeSpan ageLimit = maxAge ?? _dbMaxAge;
            int countLimit = maxCount ?? _maxDbCount;
            long sizeLimit = maxTotalBytes ?? _maxTotalBytes;

            string? activeKey = !string.IsNullOrWhiteSpace(protectedDocKey) ? protectedDocKey : _getLastSyncedDocKey();
            string? protectedFolderName = !string.IsNullOrWhiteSpace(activeKey) ? _sanitizePathSegment(activeKey!) : null;

            int removed = 0;

            try
            {
                if (Directory.Exists(_rootDirectory))
                {
                    var entries = new List<(string Path, string Name, DateTime LastWriteUtc, long Bytes, bool IsProtected)>();
                    foreach (string dir in Directory.GetDirectories(_rootDirectory))
                    {
                        string name = Path.GetFileName(dir);
                        bool isProtected = protectedFolderName != null &&
                                           string.Equals(name, protectedFolderName, StringComparison.OrdinalIgnoreCase);

                        DateTime lastWrite = Directory.GetLastWriteTimeUtc(dir);
                        long bytes = 0;
                        try
                        {
                            foreach (string file in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                            {
                                var fi = new FileInfo(file);
                                bytes += fi.Length;
                                if (fi.LastWriteTimeUtc > lastWrite)
                                {
                                    lastWrite = fi.LastWriteTimeUtc;
                                }
                            }
                        }
                        catch (Exception caughtEx)
                        {
                            RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ModelDbRetentionCleaner", caughtEx);
                            // Best-effort size/timestamp scan
                        }

                        entries.Add((dir, name, lastWrite, bytes, isProtected));
                    }

                    entries.Sort((a, b) => b.LastWriteUtc.CompareTo(a.LastWriteUtc));

                    var kept = new List<(string Path, string Name, DateTime LastWriteUtc, long Bytes, bool IsProtected)>(entries.Count);
                    foreach (var entry in entries)
                    {
                        if (!entry.IsProtected && (now - entry.LastWriteUtc) > ageLimit)
                        {
                            if (TryDeleteDirectory(entry.Path))
                            {
                                removed++;
                                continue;
                            }
                        }
                        kept.Add(entry);
                    }

                    long runningBytes = 0;
                    for (int i = 0; i < kept.Count; i++)
                    {
                        runningBytes += kept[i].Bytes;
                    }

                    int remainingCount = kept.Count;
                    for (int i = kept.Count - 1; i >= 0 && (remainingCount > countLimit || runningBytes > sizeLimit); i--)
                    {
                        var candidate = kept[i];
                        if (candidate.IsProtected) continue;

                        if (TryDeleteDirectory(candidate.Path))
                        {
                            removed++;
                            remainingCount--;
                            runningBytes -= candidate.Bytes;
                        }
                    }
                }
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ModelDbRetentionCleaner", caughtEx);
                // Best-effort cleanup; never fail MCP operations
            }

            try
            {
                string dumpDir = !string.IsNullOrWhiteSpace(dumpsDirectory)
                    ? dumpsDirectory!
                    : McpStorageContext.DbDumpsDirectory;

                if (Directory.Exists(dumpDir))
                {
                    foreach (string file in Directory.GetFiles(dumpDir, "sync_*.ndjson"))
                    {
                        try
                        {
                            if ((now - File.GetLastWriteTimeUtc(file)) > _orphanDumpMaxAge)
                            {
                                File.Delete(file);
                                removed++;
                            }
                        }
                        catch (Exception caughtEx)
                        {
                            RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ModelDbRetentionCleaner", caughtEx);
                            // File may be in use by an active sync
                        }
                    }
                }
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ModelDbRetentionCleaner", caughtEx);
                // Best-effort
            }

            return removed;
        }

        private static bool TryDeleteDirectory(string path)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return true;
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ModelDbRetentionCleaner", caughtEx);
                return false;
            }
        }
    }
}
