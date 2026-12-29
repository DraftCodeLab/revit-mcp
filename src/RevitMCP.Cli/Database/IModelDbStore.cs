using System;
using System.Collections.Generic;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Cli.Database
{
    public interface IModelDbStore
    {
        string? LastSyncedDocKey { get; }
        string GetModelDbPath(string docKey);
        string GetStagingDbPath(string docKey);
        SyncDbResult ImportDump(SyncDbPluginResult pluginResult, bool forceFull = false, bool deleteDumpFile = true);
        SyncDbKnownState? TryReadKnownState(string? docKey = null);
        QuerySqlResult QuerySql(QuerySqlRequest request);
        StageSqlResult StageSql(StageSqlRequest request);
        bool TryBuildPendingChangesPackage(
            ApplyChangesRequest request,
            out ApplyChangesPluginRequest? pluginRequest,
            out string? resolvedDocKey,
            out List<StagedChangeOutcome> preRejectedOutcomes,
            out string? errorCode,
            out string? errorMessage);
        ApplyChangesResult CommitApplyResults(
            string docKey,
            ApplyChangesRequest request,
            ApplyChangesPluginResult pluginResult,
            List<StagedChangeOutcome> preRejectedOutcomes);
        int TryCleanupIfDue(string? protectedDocKey = null, DateTime? utcNow = null);
        int CleanupStaleDatabases(
            TimeSpan? maxAge = null,
            int? maxCount = null,
            long? maxTotalBytes = null,
            string? protectedDocKey = null,
            DateTime? utcNow = null,
            string? dumpsDirectory = null);
    }
}
