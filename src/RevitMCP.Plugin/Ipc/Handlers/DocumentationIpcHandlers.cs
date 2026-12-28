using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Plugin.Commands;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Ipc;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Ipc.Handlers
{
    public class ManageTagsIpcHandler : IIpcHandler
    {
        private readonly IpcContext _context;

        public ManageTagsIpcHandler(IpcContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public string Method => "manage_tags";
        public bool RequiresIdleUi => true;

        public async Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<ManageTagsRequest>(request, Method, out var req, out var errorResponse))
            {
                return errorResponse!;
            }

            int itemCount = req.ElementIds?.Count ?? req.TagIds?.Count ?? req.MultiReference?.ElementIds?.Count ?? 0;
            string summary = HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "tags", itemCount);
            string agent = HumanFriendlyNaming.ResolveAgentName(req.AgentName);

            return await IpcRequestHelper.DispatchWithActivityAsync(
                _context,
                request.Id,
                agent,
                summary,
                app => new ManageTagsHandler().Execute(app, req),
                res =>
                {
                    List<long>? affected = res.CreatedTagIds ?? res.UpdatedTagIds ?? res.DeletedTagIds;
                    return (res.Success, affected, res.ErrorMessage);
                },
                cancellationToken).ConfigureAwait(false);
        }
    }

    public class ManageAnnotationsIpcHandler : IIpcHandler
    {
        private readonly IpcContext _context;

        public ManageAnnotationsIpcHandler(IpcContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public string Method => "manage_annotations";
        public bool RequiresIdleUi => true;

        public async Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<ManageAnnotationsRequest>(request, Method, out var req, out var errorResponse))
            {
                return errorResponse!;
            }

            int itemCount = req.ElementIds?.Count ?? req.OuterLoop?.Count ?? 1;
            string summary = HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "annotations", itemCount);
            string agent = HumanFriendlyNaming.ResolveAgentName(req.AgentName);

            return await IpcRequestHelper.DispatchWithActivityAsync(
                _context,
                request.Id,
                agent,
                summary,
                app => new ManageAnnotationsHandler().Execute(app, req),
                res =>
                {
                    List<long>? affected = res.CreatedElementIds ?? res.DeletedElementIds;
                    return (res.Success, affected, res.ErrorMessage);
                },
                cancellationToken).ConfigureAwait(false);
        }
    }

    public class ManageSheetsIpcHandler : IIpcHandler
    {
        private readonly IpcContext _context;

        public ManageSheetsIpcHandler(IpcContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public string Method => "manage_sheets";
        public bool RequiresIdleUi => true;

        public async Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<ManageSheetsRequest>(request, Method, out var req, out var errorResponse))
            {
                return errorResponse!;
            }

            int itemCount = req.ViewportIds?.Count ?? req.ElementIds?.Count ?? 1;
            string summary = HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "sheets", itemCount);
            string agent = HumanFriendlyNaming.ResolveAgentName(req.AgentName);

            return await IpcRequestHelper.DispatchWithActivityAsync(
                _context,
                request.Id,
                agent,
                summary,
                app => new ManageSheetsHandler().Execute(app, req),
                res => (res.Success, res.AffectedElementIds, res.ErrorMessage),
                cancellationToken).ConfigureAwait(false);
        }
    }

    public class ManageFamilyGeometryIpcHandler : IIpcHandler
    {
        private readonly IpcContext _context;

        public ManageFamilyGeometryIpcHandler(IpcContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public string Method => "manage_family_geometry";
        public bool RequiresIdleUi => true;

        public async Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<ManageFamilyGeometryRequest>(request, Method, out var req, out var errorResponse))
            {
                return errorResponse!;
            }

            int itemCount = req.Planes?.Count ?? req.Loops?.Count ?? req.Alignments?.Count ?? req.Associations?.Count ?? req.ElementIds?.Count ?? 1;
            string summary = HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "family_geometry", itemCount);
            string agent = HumanFriendlyNaming.ResolveAgentName(req.AgentName);

            return await IpcRequestHelper.DispatchWithActivityAsync(
                _context,
                request.Id,
                agent,
                summary,
                app => new ManageFamilyGeometryHandler().Execute(app, req),
                res => (res.Success, res.AffectedElementIds ?? res.CreatedElementIds, res.ErrorMessage),
                cancellationToken).ConfigureAwait(false);
        }
    }

    public class ManageProjectParametersIpcHandler : IIpcHandler
    {
        private readonly IpcContext _context;

        public ManageProjectParametersIpcHandler(IpcContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public string Method => "manage_project_parameters";
        public bool RequiresIdleUi => true;

        public async Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<ManageProjectParametersRequest>(request, Method, out var req, out var errorResponse))
            {
                return errorResponse!;
            }

            string action = (req.Action ?? "inspect_bindings").Trim().ToLowerInvariant();
            bool readOnly = action == "inspect_bindings" || action == "inspect_shared_file";
            int itemCount = req.Items?.Count ?? 1;
            string summary = HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, req.Action, "project_parameters", itemCount);
            string agent = HumanFriendlyNaming.ResolveAgentName(req.AgentName);

            return await IpcRequestHelper.DispatchWithActivityAsync(
                _context,
                request.Id,
                agent,
                summary,
                app => ManageProjectParametersHandler.Execute(app, req),
                res => (res.Success, res.AffectedElementIds, res.ErrorMessage),
                cancellationToken,
                readOnly: readOnly).ConfigureAwait(false);
        }
    }

    public class ExportModelIpcHandler : IIpcHandler
    {
        private readonly IpcContext _context;

        public ExportModelIpcHandler(IpcContext context)
        {
            _context = context ?? throw new ArgumentNullException(nameof(context));
        }

        public string Method => "export_model";
        public bool RequiresIdleUi => true;

        public async Task<JsonRpcResponse> HandleAsync(JsonRpcRequest request, CancellationToken cancellationToken)
        {
            if (!IpcRequestHelper.TryParseParams<ExportModelRequest>(request, Method, out var req, out var errorResponse))
            {
                return errorResponse!;
            }

            string action = (req.Action ?? "export").Trim().ToLowerInvariant();
            bool readOnly = action == "list_setups";
            string target = string.IsNullOrWhiteSpace(req.Format) ? "model" : req.Format!.ToUpperInvariant();
            int count = req.ViewIds?.Count ?? req.SheetNumbers?.Count ?? 1;
            string summary = HumanFriendlyNaming.ResolveActivitySummary(req.ActionSummary, $"{action}_{target}", "export", count);
            string agent = HumanFriendlyNaming.ResolveAgentName(req.AgentName);

            return await IpcRequestHelper.DispatchWithActivityAsync(
                _context,
                request.Id,
                agent,
                summary,
                app => ExportModelHandler.Execute(app, req),
                res => (res.Success, null, res.ErrorMessage),
                cancellationToken,
                readOnly: readOnly).ConfigureAwait(false);
        }
    }
}
