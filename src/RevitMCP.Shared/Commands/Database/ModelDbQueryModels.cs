using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace RevitMCP.Shared.Commands
{
    public class QuerySqlRequest
    {
        [JsonPropertyName("sql")]
        public string Sql { get; set; } = string.Empty;

        [JsonPropertyName("limit")]
        public int Limit { get; set; } = 200;

        [JsonPropertyName("docKey")]
        public string? DocKey { get; set; }
    }

    public class QuerySqlResult
    {
        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("errorCode")]
        public string? ErrorCode { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("docKey")]
        public string? DocKey { get; set; }

        [JsonPropertyName("docTitle")]
        public string? DocTitle { get; set; }

        [JsonPropertyName("dbRevision")]
        public long DbRevision { get; set; }

        [JsonPropertyName("columns")]
        public List<string> Columns { get; set; } = new List<string>();

        [JsonPropertyName("rows")]
        public List<object?[]> Rows { get; set; } = new List<object?[]>();

        [JsonPropertyName("rowCount")]
        public int RowCount { get; set; }

        [JsonPropertyName("truncated")]
        public bool Truncated { get; set; }

        [JsonPropertyName("hint")]
        public string? Hint { get; set; }

        [JsonPropertyName("durationMs")]
        public long DurationMs { get; set; }
    }

    public class LogActivityRequest
    {
        [JsonPropertyName("agentName")]
        public string? AgentName { get; set; }

        [JsonPropertyName("summary")]
        public string Summary { get; set; } = string.Empty;

        [JsonPropertyName("status")]
        public string Status { get; set; } = "Success";

        [JsonPropertyName("durationMs")]
        public double DurationMs { get; set; }

        [JsonPropertyName("affectedElementIds")]
        public List<long>? AffectedElementIds { get; set; }

        [JsonPropertyName("errorMessage")]
        public string? ErrorMessage { get; set; }
    }
}
