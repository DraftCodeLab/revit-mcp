using System.Collections.Generic;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Shared.Commands
{
    public class ManageProjectParametersRequest : IAgentTransactionAction
    {
        /// <summary>
        /// Action: 'inspect_bindings' | 'inspect_shared_file' | 'bind' | 'update_binding' | 'remove_binding'.
        /// </summary>
        public string Action { get; set; } = "inspect_bindings";

        // --- Shared Parameters File (read-only) ---
        /// <summary>
        /// Optional path to a Shared Parameters .txt file. If omitted, uses Revit's current Application.SharedParametersFilename.
        /// Read-only: never creates or modifies the file; restores original SharedParametersFilename in finally.
        /// </summary>
        public string? SharedParametersFile { get; set; }

        // --- Filters for inspect_bindings / inspect_shared_file ---
        public string? NameFilter { get; set; }
        public string? GroupFilter { get; set; }
        public string? Guid { get; set; }
        public string? Category { get; set; }
        public bool SharedOnly { get; set; }
        public bool IncludeUnboundShared { get; set; }
        public bool IncludeBindableCategories { get; set; }
        public int Limit { get; set; } = 200;

        // --- Single-item fields for bind / update_binding / remove_binding ---
        public string? Name { get; set; }
        public string? GroupName { get; set; }
        /// <summary>'instance' or 'type' (for 'bind' only; changing bindingKind on existing bindings is forbidden).</summary>
        public string? BindingKind { get; set; }
        /// <summary>Categories to bind (BuiltInCategory name, localized name, category ID string, or 'all_model').</summary>
        public List<string>? Categories { get; set; }
        /// <summary>Categories to add for 'update_binding'.</summary>
        public List<string>? AddCategories { get; set; }
        /// <summary>Categories to remove for 'update_binding'.</summary>
        public List<string>? RemoveCategories { get; set; }
        /// <summary>Exact category list to replace existing categories for 'update_binding'.</summary>
        public List<string>? SetCategories { get; set; }
        /// <summary>Parameter group (e.g. 'Data', 'IdentityData', 'Text', 'Constraints', 'PG_DATA', or ForgeTypeId).</summary>
        public string? ParameterGroup { get; set; }
        /// <summary>Allow values to vary by group instance (InstanceBinding only).</summary>
        public bool? VariesAcrossGroups { get; set; }
        /// <summary>For 'bind': if already bound with the same bindingKind, merge missing categories via ReInsert (default true).</summary>
        public bool MergeCategories { get; set; } = true;
        /// <summary>Required true for 'remove_binding' because removing a project parameter binding deletes its stored values.</summary>
        public bool ConfirmDelete { get; set; }

        /// <summary>Optional batch items for 'bind' or 'update_binding' executed in a single Revit Transaction.</summary>
        public List<ProjectParameterBindingItem>? Items { get; set; }

        public string? TransactionName { get; set; }
        public string? ActionSummary { get; set; }
        public string? AgentName { get; set; }
    }

    public class ProjectParameterBindingItem
    {
        public string? Name { get; set; }
        public string? Guid { get; set; }
        public string? GroupName { get; set; }
        public string? BindingKind { get; set; }
        public List<string>? Categories { get; set; }
        public List<string>? AddCategories { get; set; }
        public List<string>? RemoveCategories { get; set; }
        public List<string>? SetCategories { get; set; }
        public string? ParameterGroup { get; set; }
        public bool? VariesAcrossGroups { get; set; }
        public bool? MergeCategories { get; set; }
    }

    public class ProjectParameterBindingInfo
    {
        public string Name { get; set; } = string.Empty;
        public long DefinitionId { get; set; }
        public bool IsShared { get; set; }
        public string? Guid { get; set; }
        public string BindingKind { get; set; } = string.Empty;
        public string? ParameterGroup { get; set; }
        public string? DataType { get; set; }
        public bool? VariesAcrossGroups { get; set; }
        public int CategoryCount { get; set; }
        public List<ProjectCategoryRef> Categories { get; set; } = new List<ProjectCategoryRef>();
    }

    public class ProjectCategoryRef
    {
        public long CategoryId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string? BuiltInCategory { get; set; }
    }

    public class UnboundSharedParameterInfo
    {
        public long ElementId { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Guid { get; set; } = string.Empty;
        public string? DataType { get; set; }
    }

    public class SharedFileDefinitionInfo
    {
        public string Name { get; set; } = string.Empty;
        public string GroupName { get; set; } = string.Empty;
        public string Guid { get; set; } = string.Empty;
        public string? DataType { get; set; }
        public string? Description { get; set; }
        public bool Visible { get; set; }
        public bool UserModifiable { get; set; }
        public bool AlreadyInProject { get; set; }
        public bool AlreadyBound { get; set; }
    }

    public class ProjectParameterActionOutcome
    {
        public string Name { get; set; } = string.Empty;
        public string? Guid { get; set; }
        /// <summary>'bound' | 'updated' | 'merged' | 'unchanged' | 'removed' | 'failed'.</summary>
        public string Status { get; set; } = string.Empty;
        public string? BindingKind { get; set; }
        public string? ParameterGroup { get; set; }
        public int CategoryCount { get; set; }
        public int AddedCategoryCount { get; set; }
        public int RemovedCategoryCount { get; set; }
        public string? Message { get; set; }
    }

    public class ManageProjectParametersResult : IRevitCommandResult
    {
        public bool Success { get; set; }
        public string Action { get; set; } = string.Empty;
        public string? SharedParametersFile { get; set; }
        public int TotalCount { get; set; }
        public int ReturnedCount { get; set; }
        public bool Truncated { get; set; }

        public List<ProjectParameterBindingInfo>? Bindings { get; set; }
        public List<UnboundSharedParameterInfo>? UnboundSharedParameters { get; set; }
        public List<ProjectCategoryRef>? BindableCategories { get; set; }
        public List<string>? SharedFileGroups { get; set; }
        public List<SharedFileDefinitionInfo>? SharedFileDefinitions { get; set; }
        public List<ProjectParameterActionOutcome>? Outcomes { get; set; }

        public List<long>? AffectedElementIds { get; set; }
        public string? Message { get; set; }
        public string? ErrorMessage { get; set; }
        public List<WarningRecord>? Warnings { get; set; }
    }
}
