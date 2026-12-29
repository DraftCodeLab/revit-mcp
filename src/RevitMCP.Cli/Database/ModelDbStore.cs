using System;
using System.Collections.Generic;
using System.IO;
using RevitMCP.Shared;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Cli.Database
{
    /// <summary>
    /// Thin facade managing local SQLite model snapshots (model.db) and staged changes (staging.db)
    /// per Revit document key in RevitMCP.Cli.
    /// </summary>
    public class ModelDbStore : IModelDbStore
    {
        public const int DefaultQueryLimit = 200;
        public const int MaxQueryLimit = 1000;
        internal const int QueryTimeoutSeconds = 15;

        public static readonly TimeSpan DefaultDbMaxAge = TimeSpan.FromDays(7);
        public const int DefaultMaxDbCount = 10;
        public const long DefaultMaxTotalBytes = 1024L * 1024L * 1024L; // 1 GB
        private static readonly TimeSpan DefaultCleanupInterval = TimeSpan.FromHours(1);
        private static readonly TimeSpan OrphanDumpMaxAge = TimeSpan.FromHours(1);

        private readonly string _rootDirectory;
        private readonly object _syncLock = new();
        private readonly ModelDbRetentionCleaner _retentionCleaner;
        private string? _lastSyncedDocKey;

        public ModelDbStore(string? rootDirectory = null)
        {
            _rootDirectory = string.IsNullOrWhiteSpace(rootDirectory)
                ? McpStorageContext.DbDirectory
                : rootDirectory!;
            _retentionCleaner = new ModelDbRetentionCleaner(
                _rootDirectory,
                () => LastSyncedDocKey,
                ModelDbMetaHelpers.SanitizePathSegment,
                DefaultCleanupInterval,
                DefaultDbMaxAge,
                DefaultMaxDbCount,
                DefaultMaxTotalBytes,
                OrphanDumpMaxAge);
        }

        public string? LastSyncedDocKey
        {
            get { lock (_syncLock) { return _lastSyncedDocKey; } }
        }

        public string GetModelDbPath(string docKey)
        {
            if (string.IsNullOrWhiteSpace(docKey))
                throw new ArgumentException("docKey must not be empty.", nameof(docKey));
            return Path.Combine(_rootDirectory, ModelDbMetaHelpers.SanitizePathSegment(docKey), "model.db");
        }

        public string GetStagingDbPath(string docKey)
        {
            if (string.IsNullOrWhiteSpace(docKey))
                throw new ArgumentException("docKey must not be empty.", nameof(docKey));
            return Path.Combine(_rootDirectory, ModelDbMetaHelpers.SanitizePathSegment(docKey), "staging.db");
        }

        public SyncDbResult ImportDump(SyncDbPluginResult pluginResult, bool forceFull = false, bool deleteDumpFile = true)
        {
            if (pluginResult == null) throw new ArgumentNullException(nameof(pluginResult));

            if (!pluginResult.Success)
            {
                return new SyncDbResult
                {
                    Success = false,
                    ErrorCode = pluginResult.ErrorCode ?? "SYNC_DB_EXPORT_FAILED",
                    ErrorMessage = pluginResult.ErrorMessage ?? "Revit plugin failed to export model dump."
                };
            }

            if (string.IsNullOrWhiteSpace(pluginResult.DocKey))
            {
                return new SyncDbResult
                {
                    Success = false,
                    ErrorCode = "INVALID_DOC_KEY",
                    ErrorMessage = "Plugin returned an empty docKey."
                };
            }

            string dbPath = GetModelDbPath(pluginResult.DocKey);

            if (string.Equals(pluginResult.SyncMode, "up_to_date", StringComparison.OrdinalIgnoreCase))
                return ModelDbDeltaImporter.BuildUpToDateResult(dbPath, pluginResult, _syncLock, key => _lastSyncedDocKey = key);

            if (string.Equals(pluginResult.SyncMode, "delta", StringComparison.OrdinalIgnoreCase) &&
                !forceFull && File.Exists(dbPath))
                return ModelDbDeltaImporter.ImportDeltaDump(dbPath, pluginResult, deleteDumpFile, _syncLock, key => _lastSyncedDocKey = key);

            if (string.IsNullOrWhiteSpace(pluginResult.DumpFilePath) || !File.Exists(pluginResult.DumpFilePath))
            {
                return new SyncDbResult
                {
                    Success = false,
                    ErrorCode = "DUMP_FILE_NOT_FOUND",
                    ErrorMessage = $"Dump file not found: {pluginResult.DumpFilePath}"
                };
            }

            return ModelDbFullImporter.Import(dbPath, pluginResult, forceFull, deleteDumpFile, _syncLock, key =>
            {
                _lastSyncedDocKey = key;
                TryCleanupIfDue(key);
            });
        }

        public SyncDbKnownState? TryReadKnownState(string? docKey = null)
        {
            string? targetDocKey = !string.IsNullOrWhiteSpace(docKey) ? docKey : LastSyncedDocKey;
            return ModelDbDeltaImporter.TryReadKnownState(_rootDirectory, targetDocKey, GetModelDbPath, _syncLock);
        }

        public QuerySqlResult QuerySql(QuerySqlRequest request)
            => ModelDbQueryExecutor.Execute(
                request,
                LastSyncedDocKey,
                GetModelDbPath,
                GetStagingDbPath,
                ModelDbMetaHelpers.ReadMetaString,
                ModelDbMetaHelpers.ReadMetaLong,
                ModelDbStagingStore.AttachStagingReadOnly);

        public static bool TryValidateReadOnlySql(string sql, out string? error)
            => ModelDbQueryExecutor.TryValidateReadOnlySql(sql, out error);

        public StageSqlResult StageSql(StageSqlRequest request)
            => ModelDbStagingStore.StageSql(request, LastSyncedDocKey, GetModelDbPath, GetStagingDbPath, _syncLock);

        public bool TryBuildPendingChangesPackage(
            ApplyChangesRequest request,
            out ApplyChangesPluginRequest? pluginRequest,
            out string? resolvedDocKey,
            out List<StagedChangeOutcome> preRejectedOutcomes,
            out string? errorCode,
            out string? errorMessage)
            => ModelDbStagingStore.TryBuildPendingChangesPackage(
                request, LastSyncedDocKey, GetModelDbPath, GetStagingDbPath, _syncLock,
                out pluginRequest, out resolvedDocKey, out preRejectedOutcomes, out errorCode, out errorMessage);

        public ApplyChangesResult CommitApplyResults(
            string docKey,
            ApplyChangesRequest request,
            ApplyChangesPluginResult pluginResult,
            List<StagedChangeOutcome> preRejectedOutcomes)
            => ModelDbStagingCommitter.CommitApplyResults(
                docKey, request, pluginResult, preRejectedOutcomes,
                GetStagingDbPath(docKey), GetModelDbPath(docKey), _syncLock);

        public int TryCleanupIfDue(string? protectedDocKey = null, DateTime? utcNow = null)
            => _retentionCleaner.TryCleanupIfDue(protectedDocKey, utcNow);

        public int CleanupStaleDatabases(
            TimeSpan? maxAge = null,
            int? maxCount = null,
            long? maxTotalBytes = null,
            string? protectedDocKey = null,
            DateTime? utcNow = null,
            string? dumpsDirectory = null)
            => _retentionCleaner.CleanupStaleDatabases(maxAge, maxCount, maxTotalBytes, protectedDocKey, utcNow, dumpsDirectory);
    }
}
