using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Plugin.Commands
{
    internal static class ApplyParameterValueWriter
    {
        public enum SetOutcome { Applied, Unchanged, Failed }

        public static SetOutcome SetTypedOrAutoParameter(
            Document doc,
            Parameter param,
            StagedParamUpdateItem item,
            bool strictTyped,
            out string? errCode,
            out string? errMsg)
        {
            errCode = null;
            errMsg = null;

            switch (param.StorageType)
            {
                case StorageType.String:
                {
                    string newVal = item.NewValueText
                        ?? (item.NewValueNum.HasValue ? item.NewValueNum.Value.ToString(CultureInfo.InvariantCulture) : string.Empty);
                    string? curVal = param.HasValue ? param.AsString() : null;
                    if (string.Equals(curVal ?? string.Empty, newVal, StringComparison.Ordinal))
                    {
                        return SetOutcome.Unchanged;
                    }
                    return param.Set(newVal) ? SetOutcome.Applied : Fail("set_failed", "Parameter.Set(string) returned false.", out errCode, out errMsg);
                }

                case StorageType.Integer:
                {
                    int targetInt;
                    if (item.NewValueNum.HasValue)
                    {
                        targetInt = (int)Math.Round(item.NewValueNum.Value);
                    }
                    else if (!string.IsNullOrWhiteSpace(item.NewValueText))
                    {
                        string raw = item.NewValueText!.Trim();
                        if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                        {
                            targetInt = parsed;
                        }
                        else if (raw.Equals("true", StringComparison.OrdinalIgnoreCase) || raw.Equals("yes", StringComparison.OrdinalIgnoreCase) || raw.Equals("да", StringComparison.OrdinalIgnoreCase))
                        {
                            targetInt = 1;
                        }
                        else if (raw.Equals("false", StringComparison.OrdinalIgnoreCase) || raw.Equals("no", StringComparison.OrdinalIgnoreCase) || raw.Equals("нет", StringComparison.OrdinalIgnoreCase))
                        {
                            targetInt = 0;
                        }
                        else if (!strictTyped)
                        {
                            if (string.Equals(SafeAsValueString(param), raw, StringComparison.Ordinal))
                                return SetOutcome.Unchanged;
                            return param.SetValueString(raw) ? SetOutcome.Applied : Fail("type_mismatch", $"Cannot parse integer or apply SetValueString('{raw}').", out errCode, out errMsg);
                        }
                        else
                        {
                            return Fail("type_mismatch", $"Cannot parse '{raw}' as Integer.", out errCode, out errMsg);
                        }
                    }
                    else
                    {
                        return Fail("type_mismatch", "No integer value provided.", out errCode, out errMsg);
                    }

                    if (param.HasValue && param.AsInteger() == targetInt)
                    {
                        return SetOutcome.Unchanged;
                    }
                    return param.Set(targetInt) ? SetOutcome.Applied : Fail("set_failed", $"Parameter.Set({targetInt}) returned false.", out errCode, out errMsg);
                }

                case StorageType.Double:
                {
                    if (item.NewValueNum.HasValue)
                    {
                        double internalVal = ConvertToInternal(item.NewValueNum.Value, item.UnitTypeId, param);
                        if (param.HasValue && Math.Abs(param.AsDouble() - internalVal) < 1e-9)
                        {
                            return SetOutcome.Unchanged;
                        }
                        return param.Set(internalVal) ? SetOutcome.Applied : Fail("set_failed", $"Parameter.Set({internalVal}) returned false.", out errCode, out errMsg);
                    }

                    if (!string.IsNullOrWhiteSpace(item.NewValueText))
                    {
                        string raw = item.NewValueText!.Trim();
                        if (!strictTyped)
                        {
                            if (string.Equals(SafeAsValueString(param), raw, StringComparison.Ordinal))
                                return SetOutcome.Unchanged;
                            if (param.SetValueString(raw))
                                return SetOutcome.Applied;
                        }

                        if (double.TryParse(raw.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed))
                        {
                            double internalVal = ConvertToInternal(parsed, item.UnitTypeId, param);
                            if (param.HasValue && Math.Abs(param.AsDouble() - internalVal) < 1e-9)
                                return SetOutcome.Unchanged;
                            return param.Set(internalVal) ? SetOutcome.Applied : Fail("set_failed", $"Parameter.Set({internalVal}) returned false.", out errCode, out errMsg);
                        }

                        return Fail("type_mismatch", $"Cannot parse '{raw}' as Double or apply via SetValueString.", out errCode, out errMsg);
                    }

                    return Fail("type_mismatch", "No numeric value provided for Double parameter.", out errCode, out errMsg);
                }

                case StorageType.ElementId:
                {
                    ElementId? targetId = null;

                    if (!string.IsNullOrWhiteSpace(item.NewElementUniqueId))
                    {
                        Element? targetElem = doc.GetElement(item.NewElementUniqueId!);
                        if (targetElem != null)
                        {
                            targetId = targetElem.Id;
                        }
                        else if (doc.IsWorkshared && Guid.TryParse(item.NewElementUniqueId, out Guid wsGuid))
                        {
                            foreach (Workset ws in new FilteredWorksetCollector(doc).OfKind(WorksetKind.UserWorkset))
                            {
                                if (ws.UniqueId == wsGuid)
                                {
                                    targetId = ElementIdExtensions.FromLongId(ws.Id.IntegerValue);
                                    break;
                                }
                            }
                        }

                        if (targetId == null)
                        {
                            return Fail("not_found", $"Referenced element '{item.NewElementUniqueId}' not found.", out errCode, out errMsg);
                        }
                    }
                    else if (item.NewElementId.HasValue)
                    {
                        targetId = item.NewElementId.Value < 0
                            ? ElementId.InvalidElementId
                            : ElementIdExtensions.FromLongId(item.NewElementId.Value);
                    }
                    else if (!string.IsNullOrWhiteSpace(item.NewValueText) && !strictTyped)
                    {
                        string raw = item.NewValueText!.Trim();
                        if (string.Equals(SafeAsValueString(param), raw, StringComparison.Ordinal))
                            return SetOutcome.Unchanged;
                        return param.SetValueString(raw) ? SetOutcome.Applied : Fail("set_failed", $"SetValueString('{raw}') failed for ElementId parameter.", out errCode, out errMsg);
                    }
                    else
                    {
                        return Fail("type_mismatch", "No ElementId or unique_id provided for ElementId parameter.", out errCode, out errMsg);
                    }

                    ElementId? curId = param.HasValue ? param.AsElementId() : null;
                    long curLong = curId != null ? curId.ToLongId() : -1L;
                    long targetLong = targetId.ToLongId();
                    if (curLong == targetLong)
                    {
                        return SetOutcome.Unchanged;
                    }

                    return param.Set(targetId) ? SetOutcome.Applied : Fail("set_failed", $"Parameter.Set(ElementId({targetLong})) returned false.", out errCode, out errMsg);
                }

                default:
                    return Fail("type_mismatch", $"Unsupported StorageType '{param.StorageType}'.", out errCode, out errMsg);
            }
        }

        private static SetOutcome Fail(string code, string message, out string? errCode, out string? errMsg)
        {
            errCode = code;
            errMsg = message;
            return SetOutcome.Failed;
        }

        public static bool ClearParameter(Parameter param)
        {
            switch (param.StorageType)
            {
                case StorageType.String:
                    return param.Set(string.Empty);
                case StorageType.ElementId:
                    return param.Set(ElementId.InvalidElementId);
                case StorageType.Integer:
                    return param.Set(0);
                case StorageType.Double:
                    return param.Set(0.0);
                default:
                    return false;
            }
        }

        public static bool IsParameterEmpty(Parameter param)
        {
            if (!param.HasValue) return true;
            switch (param.StorageType)
            {
                case StorageType.String:
                    return string.IsNullOrEmpty(param.AsString());
                case StorageType.ElementId:
                    ElementId eid = param.AsElementId();
                    return eid == null || eid == ElementId.InvalidElementId;
                default:
                    return false;
            }
        }

        public static Parameter? FindParameter(Element elem, StagedParamUpdateItem item)
        {
            if (!string.IsNullOrWhiteSpace(item.ParamGuid) && Guid.TryParse(item.ParamGuid, out Guid guid))
            {
                Parameter? p = elem.get_Parameter(guid);
                if (p != null) return p;
            }

            if (!string.IsNullOrWhiteSpace(item.BuiltInParam) &&
                Enum.TryParse<BuiltInParameter>(item.BuiltInParam, true, out BuiltInParameter bip) &&
                bip != BuiltInParameter.INVALID)
            {
                Parameter? p = elem.get_Parameter(bip);
                if (p != null) return p;
            }

            foreach (Parameter p in elem.Parameters)
            {
                if (p != null && p.Id.ToLongId() == item.ParamId)
                {
                    return p;
                }
            }

            if (!string.IsNullOrWhiteSpace(item.ParamName))
            {
                Parameter? p = elem.LookupParameter(item.ParamName);
                if (p != null) return p;
            }

            return null;
        }

        public static bool IsCheckedOutByOther(Document doc, ElementId elementId)
        {
            if (!doc.IsWorkshared) return false;
            try
            {
                return WorksharingUtils.GetCheckoutStatus(doc, elementId) == CheckoutStatus.OwnedByOtherUser;
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ApplyChangesHandler", caughtEx);
                return false;
            }
        }

        private static double ConvertToInternal(double displayValue, string? unitTypeId, Parameter param)
        {
#if REVIT_2019 || REVIT_2020
            if (!string.IsNullOrWhiteSpace(unitTypeId) && Enum.TryParse<DisplayUnitType>(unitTypeId, true, out DisplayUnitType parsedDut))
            {
                try { return UnitUtils.ConvertToInternalUnits(displayValue, parsedDut); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ApplyChangesHandler", caughtEx); }
            }
            try
            {
                return UnitUtils.ConvertToInternalUnits(displayValue, param.DisplayUnitType);
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ApplyChangesHandler", caughtEx);
                return displayValue;
            }
#else
            if (!string.IsNullOrWhiteSpace(unitTypeId))
            {
                try
                {
                    var ut = new ForgeTypeId(unitTypeId);
                    if (!ut.Empty())
                    {
                        return UnitUtils.ConvertToInternalUnits(displayValue, ut);
                    }
                }
                catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ApplyChangesHandler", caughtEx); }
            }

            try
            {
                ForgeTypeId ut = param.GetUnitTypeId();
                if (ut != null && !ut.Empty())
                {
                    return UnitUtils.ConvertToInternalUnits(displayValue, ut);
                }
            }
            catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ApplyChangesHandler", caughtEx); }

            return displayValue;
#endif
        }

        public static AppliedParamSnapshot ReadParamSnapshot(string targetUniqueId, long paramId, Parameter param, Units docUnits)
        {
            var snap = new AppliedParamSnapshot
            {
                TargetUniqueId = targetUniqueId,
                ParamId = paramId,
                IsReadOnly = param.IsReadOnly
            };

            if (!param.HasValue) return snap;

            switch (param.StorageType)
            {
                case StorageType.String:
                    snap.ValueText = param.AsString() ?? SafeAsValueString(param);
                    break;

                case StorageType.Integer:
                    int iv = param.AsInteger();
                    snap.ValueNum = iv;
                    snap.ValueText = SafeAsValueString(param) ?? iv.ToString(CultureInfo.InvariantCulture);
                    break;

                case StorageType.Double:
                    double raw = param.AsDouble();
                    double conv = ConvertFromInternalForSnapshot(raw, param, docUnits);
                    if (!double.IsNaN(conv) && !double.IsInfinity(conv)) snap.ValueNum = conv;
                    snap.ValueText = SafeAsValueString(param);
                    break;

                case StorageType.ElementId:
                    ElementId eid = param.AsElementId();
                    long idLong = eid != null ? eid.ToLongId() : -1L;
                    if (idLong != -1L) snap.ValueElementId = idLong;
                    snap.ValueText = SafeAsValueString(param);
                    break;
            }

            return snap;
        }

        private static double ConvertFromInternalForSnapshot(double raw, Parameter param, Units docUnits)
        {
#if REVIT_2019 || REVIT_2020
            try { return UnitUtils.ConvertFromInternalUnits(raw, param.DisplayUnitType); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ApplyChangesHandler", caughtEx); return raw; }
#elif REVIT_2021
            try
            {
                ForgeTypeId ut = param.GetUnitTypeId();
                return (ut != null && !ut.Empty()) ? UnitUtils.ConvertFromInternalUnits(raw, ut) : raw;
            }
            catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ApplyChangesHandler", caughtEx); return raw; }
#else
            try
            {
                ForgeTypeId? dt = param.Definition?.GetDataType();
                if (dt != null && !dt.Empty() && UnitUtils.IsMeasurableSpec(dt))
                {
                    ForgeTypeId ut = docUnits.GetFormatOptions(dt).GetUnitTypeId();
                    if (ut != null && !ut.Empty())
                    {
                        return UnitUtils.ConvertFromInternalUnits(raw, ut);
                    }
                }
            }
            catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ApplyChangesHandler", caughtEx); }
            return raw;
#endif
        }

        public static string? SafeAsValueString(Parameter param)
        {
            try { return param.AsValueString(); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ApplyChangesHandler", caughtEx); return null; }
        }

    }
}
