using System;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Plugin.Commands
{
    internal static class ApplyOperationExecutors
    {
        public static bool ApplyTypeChange(Document doc, StagedTypeChangeItem item, ApplyChunkContext ctx)
        {
            Element? elem = doc.GetElement(item.TargetUniqueId);
            if (elem == null)
            {
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("type", item.ChangeId, item.TargetUniqueId, null, "failed", "not_found", $"Element '{item.TargetUniqueId}' not found in active document."), -1));
                return false;
            }

            long eidLong = elem.Id.ToLongId();
            if (ApplyParameterValueWriter.IsCheckedOutByOther(doc, elem.Id))
            {
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("type", item.ChangeId, item.TargetUniqueId, null, "failed", "checked_out", "Element is checked out by another user."), eidLong));
                return false;
            }

            ElementType? newType = doc.GetElement(item.NewTypeUniqueId) as ElementType;
            if (newType == null)
            {
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("type", item.ChangeId, item.TargetUniqueId, null, "failed", "not_found", $"Target ElementType '{item.NewTypeUniqueId}' not found."), eidLong));
                return false;
            }

            if (elem.GetTypeId() == newType.Id)
            {
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("type", item.ChangeId, item.TargetUniqueId, null, "skipped", "unchanged", null), eidLong));
                return true;
            }

            if (!elem.IsValidType(newType.Id))
            {
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("type", item.ChangeId, item.TargetUniqueId, null, "failed", "type_mismatch", $"ElementType '{newType.Name}' is not valid for element {eidLong}."), eidLong));
                return false;
            }

            try
            {
                elem.ChangeTypeId(newType.Id);
                string? famName = null;
                try { famName = newType.FamilyName; } catch (Exception caughtEx) { ExceptionTrace.Log("ApplyOperationExecutors", caughtEx); }

                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("type", item.ChangeId, item.TargetUniqueId, null, "applied", null, null), eidLong));
                ctx.UpdatedTypes.Add(new AppliedTypeSnapshot
                {
                    TargetUniqueId = item.TargetUniqueId,
                    NewTypeUniqueId = item.NewTypeUniqueId,
                    FamilyName = famName,
                    TypeName = newType.Name
                });
                return true;
            }
            catch (Exception ex)
            {
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("type", item.ChangeId, item.TargetUniqueId, null, "failed", "set_failed", ex.Message), eidLong));
                return false;
            }
        }

        public static bool ApplyParamUpdate(Document doc, Units docUnits, StagedParamUpdateItem item, bool onlyEmpty, ApplyChunkContext ctx)
        {
            Element? elem = doc.GetElement(item.TargetUniqueId);
            if (elem == null)
            {
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "failed", "not_found", $"Element '{item.TargetUniqueId}' not found in active document."), -1));
                return false;
            }

            long eidLong = elem.Id.ToLongId();
            if (ApplyParameterValueWriter.IsCheckedOutByOther(doc, elem.Id))
            {
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "failed", "checked_out", "Element is checked out by another user."), eidLong));
                return false;
            }

            Parameter? param = ApplyParameterValueWriter.FindParameter(elem, item);
            if (param == null)
            {
                // Check if parameter exists on ElementType instead — do NOT silently mutate the type
                ElementId typeId = elem.GetTypeId();
                if (typeId != null && typeId != ElementId.InvalidElementId && doc.GetElement(typeId) is ElementType et)
                {
                    if (ApplyParameterValueWriter.FindParameter(et, item) != null)
                    {
                        ctx.Entries.Add((ApplyChunkRunner.MakeOutcome(
                            "param",
                            item.ChangeId,
                            item.TargetUniqueId,
                            item.ParamId,
                            "failed",
                            "is_type_param_use_type_id",
                            $"Parameter is a type parameter; use type unique_id '{et.UniqueId}' (owner_unique_id from v_element_params) as target_unique_id."), eidLong));
                        return false;
                    }
                }

                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "failed", "param_not_found", $"Parameter (id={item.ParamId}, name='{item.ParamName}') not found on element."), eidLong));
                return false;
            }

            if (param.IsReadOnly)
            {
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "skipped", "readonly", "Parameter is read-only."), eidLong));
                return true;
            }

            if (onlyEmpty && !ApplyParameterValueWriter.IsParameterEmpty(param))
            {
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "skipped", "already_filled", null), eidLong));
                return true;
            }

            string mode = (item.ValueMode ?? "auto").Trim().ToLowerInvariant();
            try
            {
                if (mode == "clear")
                {
                    if (ApplyParameterValueWriter.IsParameterEmpty(param))
                    {
                        ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "skipped", "unchanged", null), eidLong));
                        return true;
                    }

                    bool cleared = ApplyParameterValueWriter.ClearParameter(param);
                    if (!cleared)
                    {
                        ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "failed", "set_failed", "Failed to clear parameter value."), eidLong));
                        return false;
                    }
                }
                else if (mode == "value_string")
                {
                    string targetStr = item.NewValueText ?? string.Empty;
                    string? currentStr = ApplyParameterValueWriter.SafeAsValueString(param);
                    if (string.Equals(currentStr, targetStr, StringComparison.Ordinal))
                    {
                        ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "skipped", "unchanged", null), eidLong));
                        return true;
                    }

                    if (!param.SetValueString(targetStr))
                    {
                        ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "failed", "set_failed", $"SetValueString('{targetStr}') returned false."), eidLong));
                        return false;
                    }
                }
                else
                {
                    var setStatus = ApplyParameterValueWriter.SetTypedOrAutoParameter(doc, param, item, mode == "typed", out string? errCode, out string? errMsg);
                    if (setStatus == ApplyParameterValueWriter.SetOutcome.Unchanged)
                    {
                        ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "skipped", "unchanged", null), eidLong));
                        return true;
                    }
                    if (setStatus == ApplyParameterValueWriter.SetOutcome.Failed)
                    {
                        ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "failed", errCode ?? "set_failed", errMsg), eidLong));
                        return false;
                    }
                }

                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "applied", null, null), eidLong));
                ctx.UpdatedParams.Add(ApplyParameterValueWriter.ReadParamSnapshot(item.TargetUniqueId, item.ParamId, param, docUnits));
                return true;
            }
            catch (Exception ex)
            {
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("param", item.ChangeId, item.TargetUniqueId, item.ParamId, "failed", "set_failed", ex.Message), eidLong));
                return false;
            }
        }

        public static bool ApplyDelete(Document doc, StagedDeleteItem item, ApplyChunkContext ctx)
        {
            Element? elem = doc.GetElement(item.TargetUniqueId);
            if (elem == null)
            {
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("delete", item.ChangeId, item.TargetUniqueId, null, "failed", "not_found", $"Element '{item.TargetUniqueId}' not found."), -1));
                return false;
            }

            long eidLong = elem.Id.ToLongId();
            if (ApplyParameterValueWriter.IsCheckedOutByOther(doc, elem.Id))
            {
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("delete", item.ChangeId, item.TargetUniqueId, null, "failed", "checked_out", "Element is checked out by another user."), eidLong));
                return false;
            }

            try
            {
                doc.Delete(elem.Id);
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("delete", item.ChangeId, item.TargetUniqueId, null, "applied", null, null), eidLong));
                ctx.DeletedUniqueIds.Add(item.TargetUniqueId);
                return true;
            }
            catch (Exception ex)
            {
                ctx.Entries.Add((ApplyChunkRunner.MakeOutcome("delete", item.ChangeId, item.TargetUniqueId, null, "failed", "set_failed", ex.Message), eidLong));
                return false;
            }
        }
    }
}
