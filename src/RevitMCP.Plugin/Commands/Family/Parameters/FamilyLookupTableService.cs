using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Utils;

namespace RevitMCP.Plugin.Commands
{
    internal static class FamilyLookupTableService
    {
        public static List<LookupTableInfo> CollectLookupTables(Document doc)
        {
            var tables = new List<LookupTableInfo>();
            if (doc == null || !doc.IsFamilyDocument) return tables;

            try
            {
                ElementId famId = doc.OwnerFamily?.Id ?? ElementId.InvalidElementId;
                if (famId == ElementId.InvalidElementId) return tables;

                FamilySizeTableManager? mgr = FamilySizeTableManager.GetFamilySizeTableManager(doc, famId);
                if (mgr == null) return tables;

                foreach (string name in mgr.GetAllSizeTableNames().OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
                {
                    FamilySizeTable? tbl = mgr.GetSizeTable(name);
                    if (tbl == null) continue;

                    var cols = new List<LookupTableColumnInfo>();
                    int colCount = tbl.NumberOfColumns;
                    for (int c = 0; c < colCount; c++)
                    {
                        try
                        {
                            FamilySizeTableColumn? col = tbl.GetColumnHeader(c);
                            if (col == null) continue;
                            string? dt = null;
                            try
                            {
#if REVIT_2019 || REVIT_2020
                                dt = col.UnitType.ToString();
#else
                                dt = col.GetSpecTypeId()?.TypeId;
#endif
                            }
                            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyLookupTableService", caughtEx); }
                            cols.Add(new LookupTableColumnInfo { Name = col.Name ?? $"Col{c}", DataType = dt });
                        }
                        catch (Exception caughtEx) { ExceptionTrace.Log("FamilyLookupTableService", caughtEx); }
                    }

                    tables.Add(new LookupTableInfo { Name = name, RowCount = tbl.NumberOfRows, ColumnCount = colCount, Columns = cols });
                }
            }
            catch (Exception caughtEx) { ExceptionTrace.Log("FamilyLookupTableService", caughtEx); }

            return tables;
        }

        public static void ExecuteImport(Document doc, FamilyManager familyManager, FamilyParametersRequest request, FamilyParametersResult result)
        {
            if (string.IsNullOrWhiteSpace(request.CsvPath))
            {
                result.Success = false;
                result.ErrorMessage = "'csvPath' is required for 'import_lookup_table'.";
                return;
            }

            string sourceCsv = Path.GetFullPath(request.CsvPath!.Trim());
            if (!File.Exists(sourceCsv))
            {
                result.Success = false;
                result.ErrorMessage = $"CSV file not found: '{sourceCsv}'.";
                return;
            }

            string desiredName = !string.IsNullOrWhiteSpace(request.TableName)
                ? Path.GetFileNameWithoutExtension(request.TableName!.Trim())
                : Path.GetFileNameWithoutExtension(sourceCsv);

            string importPath = sourceCsv;
            string? tempDir = null;
            if (!string.Equals(Path.GetFileNameWithoutExtension(sourceCsv), desiredName, StringComparison.OrdinalIgnoreCase))
            {
                tempDir = Path.Combine(Path.GetTempPath(), "RevitMCP_Lookup_" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(tempDir);
                importPath = Path.Combine(tempDir, desiredName + ".csv");
                File.Copy(sourceCsv, importPath, overwrite: true);
            }

            try
            {
                ElementId famId = doc.OwnerFamily?.Id ?? ElementId.InvalidElementId;
                if (famId == ElementId.InvalidElementId)
                {
                    result.Success = false;
                    result.ErrorMessage = "Cannot resolve OwnerFamily for this family document.";
                    return;
                }

                string txName = HumanFriendlyNaming.ResolveTransactionName(
                    request.TransactionName, request.ActionSummary, $"Import lookup table '{desiredName}'");

                using (var tx = RevitTransactionHandle.Start(doc, txName))
                {
                    FamilySizeTableManager? mgr = FamilySizeTableManager.GetFamilySizeTableManager(doc, famId);
                    if (mgr == null)
                    {
                        FamilySizeTableManager.CreateFamilySizeTableManager(doc, famId);
                        mgr = FamilySizeTableManager.GetFamilySizeTableManager(doc, famId);
                    }

                    if (mgr == null)
                    {
                        tx.RollBack();
                        result.Success = false;
                        result.ErrorMessage = "Failed to initialize FamilySizeTableManager for this family.";
                        return;
                    }

                    if (mgr.HasSizeTable(desiredName))
                    {
                        if (!request.Overwrite)
                        {
                            tx.RollBack();
                            result.Success = false;
                            result.ErrorMessage = $"Lookup table '{desiredName}' already exists (pass overwrite=true to replace it).";
                            return;
                        }
                        mgr.RemoveSizeTable(desiredName);
                    }

                    var errInfo = new FamilySizeTableErrorInfo();
                    if (!mgr.ImportSizeTable(doc, importPath, errInfo))
                    {
                        tx.RollBack();
                        result.Success = false;
                        result.ErrorMessage =
                            $"ImportSizeTable failed ({errInfo.FamilySizeTableErrorType}, row={errInfo.InvalidRowIndex}, col={errInfo.InvalidColumnIndex}, header='{errInfo.InvalidHeaderText}'). " +
                            "Check CSV header format (e.g. ',Col1##OTHER##,h##LENGTH##MILLIMETERS'), comma delimiter, and UTF-8/ANSI encoding.";
                        return;
                    }

                    if (!string.IsNullOrWhiteSpace(request.CreateNameParameter))
                    {
                        string paramName = request.CreateNameParameter!.Trim();
                        FamilyParameterHelpers.EnsureCurrentFamilyType(familyManager);

                        FamilyParameter? existing = familyManager.get_Parameter(paramName);
                        if (existing == null)
                        {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
                            existing = familyManager.AddParameter(paramName, BuiltInParameterGroup.PG_DATA, ParameterType.Text, false);
#elif REVIT_2022 || REVIT_2023
                            existing = familyManager.AddParameter(paramName, BuiltInParameterGroup.PG_DATA, SpecTypeId.String.Text, false);
#else
                            existing = familyManager.AddParameter(paramName, GroupTypeId.Data, SpecTypeId.String.Text, false);
#endif
                        }
                        if (existing != null && existing.StorageType == StorageType.String && !existing.IsDeterminedByFormula)
                        {
                            familyManager.Set(existing, desiredName);
                        }
                    }

                    tx.Commit();
                }

                result.LookupTables = CollectLookupTables(doc);
                result.TotalApplied = 1;
                result.Success = true;
                result.Message = $"Imported lookup table '{desiredName}' into family '{doc.Title}'.";
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
            }
            finally
            {
                if (tempDir != null)
                {
                    try { Directory.Delete(tempDir, true); }
                    catch (Exception caughtEx) { ExceptionTrace.Log("FamilyLookupTableService", caughtEx); }
                }
            }
        }

        public static void ExecuteExport(Document doc, FamilyParametersRequest request, FamilyParametersResult result)
        {
            if (string.IsNullOrWhiteSpace(request.TableName) || string.IsNullOrWhiteSpace(request.CsvPath))
            {
                result.Success = false;
                result.ErrorMessage = "'tableName' and 'csvPath' are required for 'export_lookup_table'.";
                return;
            }

            try
            {
                ElementId famId = doc.OwnerFamily?.Id ?? ElementId.InvalidElementId;
                FamilySizeTableManager? mgr = FamilySizeTableManager.GetFamilySizeTableManager(doc, famId);
                string tblName = request.TableName!.Trim();
                if (mgr == null || !mgr.HasSizeTable(tblName))
                {
                    result.Success = false;
                    result.ErrorMessage = $"Lookup table '{tblName}' not found in family.";
                    return;
                }

                string outPath = Path.GetFullPath(request.CsvPath!.Trim());
                string? dir = Path.GetDirectoryName(outPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                bool ok = mgr.ExportSizeTable(tblName, outPath);
                result.Success = ok;
                result.Message = ok ? $"Exported lookup table '{tblName}' to '{outPath}'." : $"ExportSizeTable returned false for '{tblName}'.";
                if (!ok) result.ErrorMessage = result.Message;
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
            }
        }

        public static void ExecuteRemove(Document doc, FamilyParametersRequest request, FamilyParametersResult result)
        {
            if (string.IsNullOrWhiteSpace(request.TableName))
            {
                result.Success = false;
                result.ErrorMessage = "'tableName' is required for 'remove_lookup_table'.";
                return;
            }

            try
            {
                ElementId famId = doc.OwnerFamily?.Id ?? ElementId.InvalidElementId;
                FamilySizeTableManager? mgr = FamilySizeTableManager.GetFamilySizeTableManager(doc, famId);
                string tblName = request.TableName!.Trim();
                if (mgr == null || !mgr.HasSizeTable(tblName))
                {
                    result.Success = false;
                    result.ErrorMessage = $"Lookup table '{tblName}' not found in family.";
                    return;
                }

                string txName = HumanFriendlyNaming.ResolveTransactionName(
                    request.TransactionName, request.ActionSummary, $"Remove lookup table '{tblName}'");

                using (var tx = RevitTransactionHandle.Start(doc, txName))
                {
                    if (!mgr.RemoveSizeTable(tblName))
                    {
                        tx.RollBack();
                        result.Success = false;
                        result.ErrorMessage = $"Failed to remove lookup table '{tblName}'.";
                        return;
                    }
                    tx.Commit();
                }

                result.LookupTables = CollectLookupTables(doc);
                result.TotalApplied = 1;
                result.Success = true;
                result.Message = $"Removed lookup table '{tblName}'.";
            }
            catch (Exception ex)
            {
                result.Success = false;
                result.ErrorMessage = $"{ex.GetType().Name}: {ex.Message}";
            }
        }
    }
}
