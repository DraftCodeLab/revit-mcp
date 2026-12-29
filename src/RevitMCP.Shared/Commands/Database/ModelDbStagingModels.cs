using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RevitMCP.Shared.Commands
{
    // ==================== Stage 3: Staged Apply ====================

    public class StageSqlRequest
    {
        [JsonPropertyName("sql")]
        public string Sql { get; set; } = string.Empty;

        [JsonPropertyName("docKey")]
        public string? DocKey { get; set; }
    }

    public class StagedQueueCounts
    {
        [JsonPropertyName("paramUpdates")]
        public int ParamUpdates { get; set; }

        [JsonPropertyName("typeChanges")]
        public int TypeChanges { get; set; }

        [JsonPropertyName("deletes")]
        public int Deletes { get; set; }

        [JsonPropertyName("totalPending")]
        public int TotalPending => ParamUpdates + TypeChanges + Deletes;
    }

    public class StageSqlResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("docKey")]
        public string? DocKey { get; set; }

        [JsonPropertyName("affectedRows")]
        public int AffectedRows { get; set; }

        [JsonPropertyName("pending")]
        public StagedQueueCounts Pending { get; set; } = new StagedQueueCounts();

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }
    }

    public class ApplyChangesRequest
    {
        [JsonPropertyName("actionSummary")]
        public string? ActionSummary { get; set; }

        [JsonPropertyName("transactionName")]
        public string TransactionName { get; set; } = string.Empty;

        [JsonPropertyName("errorPolicy")]
        public string ErrorPolicy { get; set; } = "best_effort";

        [JsonPropertyName("dryRun")]
        public bool DryRun { get; set; }

        [JsonPropertyName("chunkSize")]
        public int ChunkSize { get; set; } = 500;

        [JsonPropertyName("onlyEmpty")]
        public bool OnlyEmpty { get; set; }

        [JsonPropertyName("clearApplied")]
        public bool ClearApplied { get; set; } = true;

        [JsonPropertyName("docKey")]
        public string? DocKey { get; set; }
    }

    public class StagedTypeChangeItem
    {
        [JsonPropertyName("changeId")]
        public long ChangeId { get; set; }

        [JsonPropertyName("targetUniqueId")]
        public string TargetUniqueId { get; set; } = string.Empty;

        [JsonPropertyName("newTypeUniqueId")]
        public string NewTypeUniqueId { get; set; } = string.Empty;
    }

    public class StagedParamUpdateItem
    {
        [JsonPropertyName("changeId")]
        public long ChangeId { get; set; }

        [JsonPropertyName("targetUniqueId")]
        public string TargetUniqueId { get; set; } = string.Empty;

        [JsonPropertyName("paramId")]
        public long ParamId { get; set; }

        [JsonPropertyName("paramName")]
        public string? ParamName { get; set; }

        [JsonPropertyName("paramGuid")]
        public string? ParamGuid { get; set; }

        [JsonPropertyName("builtInParam")]
        public string? BuiltInParam { get; set; }

        [JsonPropertyName("storageType")]
        public string? StorageType { get; set; }

        [JsonPropertyName("unitTypeId")]
        public string? UnitTypeId { get; set; }

        [JsonPropertyName("newValueText")]
        public string? NewValueText { get; set; }

        [JsonPropertyName("newValueNum")]
        public double? NewValueNum { get; set; }

        [JsonPropertyName("newElementId")]
        public long? NewElementId { get; set; }

        [JsonPropertyName("newElementUniqueId")]
        public string? NewElementUniqueId { get; set; }

        [JsonPropertyName("valueMode")]
        public string ValueMode { get; set; } = "auto";
    }

    public class StagedDeleteItem
    {
        [JsonPropertyName("changeId")]
        public long ChangeId { get; set; }

        [JsonPropertyName("targetUniqueId")]
        public string TargetUniqueId { get; set; } = string.Empty;
    }

    public class ApplyChangesPluginRequest : IAgentTransactionAction
    {
        [JsonPropertyName("actionSummary")]
        public string? ActionSummary { get; set; }

        [JsonPropertyName("agentName")]
        public string? AgentName { get; set; }

        [JsonPropertyName("expectedDocKey")]
        public string ExpectedDocKey { get; set; } = string.Empty;

        [JsonPropertyName("transactionName")]
        public string? TransactionName { get; set; } = string.Empty;

        [JsonPropertyName("errorPolicy")]
        public string ErrorPolicy { get; set; } = "best_effort";

        [JsonPropertyName("dryRun")]
        public bool DryRun { get; set; }

        [JsonPropertyName("chunkSize")]
        public int ChunkSize { get; set; } = 500;

        [JsonPropertyName("onlyEmpty")]
        public bool OnlyEmpty { get; set; }

        [JsonPropertyName("typeChanges")]
        public List<StagedTypeChangeItem> TypeChanges { get; set; } = new List<StagedTypeChangeItem>();

        [JsonPropertyName("paramUpdates")]
        public List<StagedParamUpdateItem> ParamUpdates { get; set; } = new List<StagedParamUpdateItem>();

        [JsonPropertyName("deletes")]
        public List<StagedDeleteItem> Deletes { get; set; } = new List<StagedDeleteItem>();
    }

    public class ApplyChangesSummary
    {
        [JsonPropertyName("applied")]
        public int Applied { get; set; }

        [JsonPropertyName("skippedReadonly")]
        public int SkippedReadonly { get; set; }

        [JsonPropertyName("skippedCheckedOut")]
        public int SkippedCheckedOut { get; set; }

        [JsonPropertyName("skippedNonEmpty")]
        public int SkippedNonEmpty { get; set; }

        [JsonPropertyName("skippedUnchanged")]
        public int SkippedUnchanged { get; set; }

        [JsonPropertyName("skippedNotFound")]
        public int SkippedNotFound { get; set; }

        [JsonPropertyName("skippedLinked")]
        public int SkippedLinked { get; set; }

        [JsonPropertyName("failed")]
        public int Failed { get; set; }
    }

    public class StagedChangeOutcome
    {
        [JsonPropertyName("queue")]
        public string Queue { get; set; } = string.Empty; // "type" | "param" | "delete"

        [JsonPropertyName("changeId")]
        public long ChangeId { get; set; }

        [JsonPropertyName("targetUniqueId")]
        public string TargetUniqueId { get; set; } = string.Empty;

        [JsonPropertyName("paramId")]
        public long? ParamId { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = string.Empty; // "applied" | "skipped" | "failed"

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }
    }

    public class ApplyChangeWarning
    {
        [JsonPropertyName("message")]
        public string Message { get; set; } = string.Empty;

        [JsonPropertyName("elementCount")]
        public int ElementCount { get; set; }

        [JsonPropertyName("elementIds")]
        public List<long>? ElementIds { get; set; }

        [JsonPropertyName("truncated")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool Truncated { get; set; }
    }

    public class AppliedParamSnapshot
    {
        [JsonPropertyName("targetUniqueId")]
        public string TargetUniqueId { get; set; } = string.Empty;

        [JsonPropertyName("paramId")]
        public long ParamId { get; set; }

        [JsonPropertyName("valueText")]
        public string? ValueText { get; set; }

        [JsonPropertyName("valueNum")]
        public double? ValueNum { get; set; }

        [JsonPropertyName("valueElementId")]
        public long? ValueElementId { get; set; }

        [JsonPropertyName("isReadOnly")]
        public bool IsReadOnly { get; set; }
    }

    public class AppliedTypeSnapshot
    {
        [JsonPropertyName("targetUniqueId")]
        public string TargetUniqueId { get; set; } = string.Empty;

        [JsonPropertyName("newTypeUniqueId")]
        public string NewTypeUniqueId { get; set; } = string.Empty;

        [JsonPropertyName("familyName")]
        public string? FamilyName { get; set; }

        [JsonPropertyName("typeName")]
        public string? TypeName { get; set; }
    }

    public class ApplyChangesPluginResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = "error"; // "ok" | "partial" | "rolled_back" | "error"

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("dryRun")]
        public bool DryRun { get; set; }

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }

        [JsonPropertyName("summary")]
        public ApplyChangesSummary Summary { get; set; } = new ApplyChangesSummary();

        [JsonPropertyName("outcomes")]
        public List<StagedChangeOutcome> Outcomes { get; set; } = new List<StagedChangeOutcome>();

        [JsonPropertyName("warnings")]
        public List<ApplyChangeWarning> Warnings { get; set; } = new List<ApplyChangeWarning>();

        [JsonPropertyName("updatedParams")]
        public List<AppliedParamSnapshot> UpdatedParams { get; set; } = new List<AppliedParamSnapshot>();

        [JsonPropertyName("updatedTypes")]
        public List<AppliedTypeSnapshot> UpdatedTypes { get; set; } = new List<AppliedTypeSnapshot>();

        [JsonPropertyName("deletedUniqueIds")]
        public List<string> DeletedUniqueIds { get; set; } = new List<string>();

        [JsonPropertyName("affectedElementIds")]
        public List<long>? AffectedElementIds { get; set; }
    }

    public class ApplyChangeErrorSample
    {
        [JsonPropertyName("changeId")]
        public long ChangeId { get; set; }

        [JsonPropertyName("queue")]
        public string Queue { get; set; } = string.Empty;

        [JsonPropertyName("targetUniqueId")]
        public string TargetUniqueId { get; set; } = string.Empty;

        [JsonPropertyName("paramId")]
        public long? ParamId { get; set; }

        [JsonPropertyName("message")]
        public string? Message { get; set; }
    }

    public class ApplyChangeErrorGroup
    {
        [JsonPropertyName("errorCode")]
        public string ErrorCode { get; set; } = string.Empty;

        [JsonPropertyName("count")]
        public int Count { get; set; }

        [JsonPropertyName("samples")]
        public List<ApplyChangeErrorSample> Samples { get; set; } = new List<ApplyChangeErrorSample>();
    }

    public class ApplyChangesResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("status")]
        public string Status { get; set; } = "error";

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("docKey")]
        public string? DocKey { get; set; }

        [JsonPropertyName("dryRun")]
        public bool DryRun { get; set; }

        [JsonPropertyName("dbRevision")]
        public long DbRevision { get; set; }

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }

        [JsonPropertyName("summary")]
        public ApplyChangesSummary Summary { get; set; } = new ApplyChangesSummary();

        [JsonPropertyName("warnings")]
        public List<ApplyChangeWarning>? Warnings { get; set; }

        [JsonPropertyName("errors")]
        public List<ApplyChangeErrorGroup>? Errors { get; set; }

        [JsonPropertyName("remainingPending")]
        public StagedQueueCounts RemainingPending { get; set; } = new StagedQueueCounts();

        [JsonPropertyName("batchesExecuted")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int BatchesExecuted { get; set; }
    }
}
