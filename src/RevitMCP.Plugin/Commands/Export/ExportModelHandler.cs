using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Scripting;

namespace RevitMCP.Plugin.Commands
{
    public class ExportModelHandler
    {
        public ExportModelResult Execute(UIApplication uiApp, ExportModelRequest request)
            => Execute(uiApp, request, null);

        public ExportModelResult Execute(UIApplication uiApp, ExportModelRequest request, Document? docOverride)
        {
            request ??= new ExportModelRequest();
            string action = (request.Action ?? "export").Trim().ToLowerInvariant();
            var result = new ExportModelResult
            {
                Action = action,
                Format = request.Format?.Trim().ToLowerInvariant()
            };

            try
            {
                Document? doc = docOverride ?? uiApp.ActiveUIDocument?.Document;
                if (doc == null)
                {
                    return Fail(result, "No active Revit document is open.");
                }

                if (action == "list_setups")
                {
                    return HandleListSetups(doc, result);
                }

                if (action != "export")
                {
                    return Fail(result, $"Unknown action '{request.Action}'. Supported: 'export', 'list_setups'.");
                }

                string format = (request.Format ?? string.Empty).Trim().ToLowerInvariant();
                if (string.IsNullOrEmpty(format))
                {
                    return Fail(result, "Missing 'format' parameter. Supported: 'pdf', 'dwg', 'dxf', 'ifc', 'nwc'.");
                }

                if (string.IsNullOrWhiteSpace(request.OutputDirectory) || !Path.IsPathRooted(request.OutputDirectory))
                {
                    return Fail(result, "An absolute 'outputDirectory' path is required.");
                }

                string outputDir = Path.GetFullPath(request.OutputDirectory!.Trim());
                Directory.CreateDirectory(outputDir);
                result.OutputDirectory = outputDir;
                result.Format = format;

                return format switch
                {
                    "pdf" => HandleExportPdf(doc, request, outputDir, result),
                    "dwg" => HandleExportDwg(doc, request, outputDir, result),
                    "dxf" => HandleExportDxf(doc, request, outputDir, result),
                    "ifc" => HandleExportIfc(doc, request, outputDir, result),
                    "nwc" => HandleExportNwc(doc, request, outputDir, result),
                    _ => Fail(result, $"Unsupported export format '{format}'. Supported: 'pdf', 'dwg', 'dxf', 'ifc', 'nwc'.")
                };
            }
            catch (Exception ex)
            {
                return Fail(result, $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        // ------------------------------------------------------------------
        // list_setups
        // ------------------------------------------------------------------
        private static ExportModelResult HandleListSetups(Document doc, ExportModelResult result)
        {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
            result.PdfNativeAvailable = false;
            result.PdfSetups = new List<ExportSetupInfo>();
#else
            result.PdfNativeAvailable = true;
            result.PdfSetups = new FilteredElementCollector(doc)
                .OfClass(typeof(ExportPDFSettings))
                .Cast<ExportPDFSettings>()
                .Select(s => new ExportSetupInfo { Id = s.Id.ToLongId(), Name = s.Name, Kind = "pdf" })
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
#endif

            result.DwgSetups = new FilteredElementCollector(doc)
                .OfClass(typeof(ExportDWGSettings))
                .Cast<ExportDWGSettings>()
                .Select(s => new ExportSetupInfo { Id = s.Id.ToLongId(), Name = s.Name, Kind = "dwg" })
                .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            result.IfcAvailable = SafeCheck(() => OptionalFunctionalityUtils.IsIFCAvailable());
            result.NwcAvailable = SafeCheck(() => OptionalFunctionalityUtils.IsNavisworksExporterAvailable());
            result.Success = true;
            result.Message = $"Export setups: {result.PdfSetups.Count} PDF, {result.DwgSetups.Count} DWG. " +
                             $"Exporters: pdfNative={result.PdfNativeAvailable}, ifc={result.IfcAvailable}, nwc={result.NwcAvailable}.";
            return result;
        }

        // ------------------------------------------------------------------
        // PDF (native vector API on Revit 2022+)
        // ------------------------------------------------------------------
        private static ExportModelResult HandleExportPdf(
            Document doc,
            ExportModelRequest req,
            string outputDir,
            ExportModelResult result)
        {
#if REVIT_2019 || REVIT_2020 || REVIT_2021
            return Fail(result,
                "Native vector PDF export (PDFExportOptions) requires Revit 2022 or newer. " +
                "On Revit 2019-2021, use 'dwg'/'dxf'/'ifc'/'nwc' or export view images with export_view_image.");
#else
            List<ElementId> viewIds = ResolveTargetViewIds(doc, req, out List<WarningRecord> warnings);
            if (viewIds.Count == 0)
            {
                return Fail(result, "No printable views or sheets resolved for PDF export (provide viewIds, sheetNumbers, viewId, or viewName).");
            }

            PDFExportOptions opts = BuildPdfOptions(doc, req, warnings);
            if (!string.IsNullOrWhiteSpace(req.FileName))
            {
                opts.FileName = SanitizeFileName(Path.GetFileNameWithoutExtension(req.FileName!));
            }

            var before = SnapshotFiles(outputDir, "*.pdf");
            bool ok = doc.Export(outputDir, viewIds, opts);
            var files = CollectOutputFiles(outputDir, "*.pdf", before);

            result.ExportedViewCount = viewIds.Count;
            result.OutputFiles = files;
            result.Warnings = warnings.Count > 0 ? warnings : null;

            if (!ok || files.Count == 0)
            {
                return Fail(result, $"Revit PDF export returned {ok} with {files.Count} output file(s).");
            }

            result.Success = true;
            result.Message = $"Exported {viewIds.Count} view(s)/sheet(s) to {files.Count} PDF file(s) in '{outputDir}'.";
            return result;
#endif
        }

#if !(REVIT_2019 || REVIT_2020 || REVIT_2021)
        private static PDFExportOptions BuildPdfOptions(Document doc, ExportModelRequest req, List<WarningRecord> warnings)
        {
            PDFExportOptions opts = new PDFExportOptions();

            if (!string.IsNullOrWhiteSpace(req.SetupName))
            {
                ExportPDFSettings? setup = new FilteredElementCollector(doc)
                    .OfClass(typeof(ExportPDFSettings))
                    .Cast<ExportPDFSettings>()
                    .FirstOrDefault(s => string.Equals(s.Name, req.SetupName!.Trim(), StringComparison.OrdinalIgnoreCase));
                if (setup != null)
                {
                    opts = setup.GetOptions();
                }
                else
                {
                    warnings.Add(new WarningRecord
                    {
                        Severity = "Warning",
                        Message = $"PDF export setup '{req.SetupName}' was not found; using default PDFExportOptions."
                    });
                }
            }

            if (req.Combine.HasValue) opts.Combine = req.Combine.Value;
            if (req.HideCropBoundaries.HasValue) opts.HideCropBoundaries = req.HideCropBoundaries.Value;
            if (req.HideScopeBoxes.HasValue) opts.HideScopeBoxes = req.HideScopeBoxes.Value;
            if (req.HideReferencePlanes.HasValue) opts.HideReferencePlane = req.HideReferencePlanes.Value;
            if (req.StopOnError.HasValue) opts.StopOnError = req.StopOnError.Value;

            if (!string.IsNullOrWhiteSpace(req.ColorDepth))
            {
                string cd = req.ColorDepth!.Trim().ToLowerInvariant();
                opts.ColorDepth = cd switch
                {
                    "color" => ColorDepthType.Color,
                    "grayscale" or "gray" => ColorDepthType.GrayScale,
                    "black_line" or "blackline" or "bw" => ColorDepthType.BlackLine,
                    _ => opts.ColorDepth
                };
            }

            if (req.ExportQuality.HasValue)
            {
                opts.ExportQuality = req.ExportQuality.Value switch
                {
                    <= 72 => PDFExportQualityType.DPI72,
                    <= 150 => PDFExportQualityType.DPI144,
                    <= 300 => PDFExportQualityType.DPI300,
                    <= 600 => PDFExportQualityType.DPI600,
                    <= 1200 => PDFExportQualityType.DPI1200,
                    _ => PDFExportQualityType.DPI2400
                };
            }

            if (!string.IsNullOrWhiteSpace(req.ZoomType))
            {
                string zt = req.ZoomType!.Trim().ToLowerInvariant();
                opts.ZoomType = zt == "zoom" ? ZoomType.Zoom : ZoomType.FitToPage;
            }
            if (req.ZoomPercentage.HasValue && req.ZoomPercentage.Value > 0)
            {
                opts.ZoomType = ZoomType.Zoom;
                opts.ZoomPercentage = req.ZoomPercentage.Value;
            }

            if (!string.IsNullOrWhiteSpace(req.PaperFormat) &&
                Enum.TryParse(req.PaperFormat!.Trim(), ignoreCase: true, out ExportPaperFormat pf))
            {
                opts.PaperFormat = pf;
            }

            return opts;
        }
#endif

        // ------------------------------------------------------------------
        // DWG (all Revit versions 2019–2027)
        // ------------------------------------------------------------------
        private static ExportModelResult HandleExportDwg(
            Document doc,
            ExportModelRequest req,
            string outputDir,
            ExportModelResult result)
        {
            List<ElementId> viewIds = ResolveTargetViewIds(doc, req, out List<WarningRecord> warnings);
            if (viewIds.Count == 0)
            {
                return Fail(result, "No printable views or sheets resolved for DWG export.");
            }

            DWGExportOptions opts = BuildDwgOptions(doc, req, warnings);
            string baseName = SanitizeFileName(
                !string.IsNullOrWhiteSpace(req.FileName)
                    ? Path.GetFileNameWithoutExtension(req.FileName!)
                    : (doc.Title ?? "export"));

            var before = SnapshotFiles(outputDir, "*.dwg");
            bool ok = doc.Export(outputDir, baseName, viewIds, opts);
            var files = CollectOutputFiles(outputDir, "*.dwg", before);

            result.ExportedViewCount = viewIds.Count;
            result.OutputFiles = files;
            result.Warnings = warnings.Count > 0 ? warnings : null;

            if (!ok || files.Count == 0)
            {
                return Fail(result, $"Revit DWG export returned {ok} with {files.Count} output file(s).");
            }

            result.Success = true;
            result.Message = $"Exported {viewIds.Count} view(s)/sheet(s) to {files.Count} DWG file(s) in '{outputDir}'.";
            return result;
        }

        private static DWGExportOptions BuildDwgOptions(Document doc, ExportModelRequest req, List<WarningRecord> warnings)
        {
            DWGExportOptions opts = new DWGExportOptions();

            if (!string.IsNullOrWhiteSpace(req.SetupName))
            {
                ExportDWGSettings? setup = new FilteredElementCollector(doc)
                    .OfClass(typeof(ExportDWGSettings))
                    .Cast<ExportDWGSettings>()
                    .FirstOrDefault(s => string.Equals(s.Name, req.SetupName!.Trim(), StringComparison.OrdinalIgnoreCase));
                if (setup != null)
                {
                    opts = setup.GetDWGExportOptions();
                }
                else
                {
                    warnings.Add(new WarningRecord
                    {
                        Severity = "Warning",
                        Message = $"DWG export setup '{req.SetupName}' was not found; using default DWGExportOptions."
                    });
                }
            }

            if (req.MergedViews.HasValue) opts.MergedViews = req.MergedViews.Value;

            if (!string.IsNullOrWhiteSpace(req.DwgVersion) &&
                Enum.TryParse(req.DwgVersion!.Trim(), ignoreCase: true, out ACADVersion acadVer))
            {
                opts.FileVersion = acadVer;
            }

            if (!string.IsNullOrWhiteSpace(req.ExportOfSolids) &&
                Enum.TryParse(req.ExportOfSolids!.Trim(), ignoreCase: true, out SolidGeometry solids))
            {
                opts.ExportOfSolids = solids;
            }

            return opts;
        }

        // ------------------------------------------------------------------
        // DXF (all Revit versions 2019–2027)
        // ------------------------------------------------------------------
        private static ExportModelResult HandleExportDxf(
            Document doc,
            ExportModelRequest req,
            string outputDir,
            ExportModelResult result)
        {
            List<ElementId> viewIds = ResolveTargetViewIds(doc, req, out List<WarningRecord> warnings);
            if (viewIds.Count == 0)
            {
                return Fail(result, "No printable views or sheets resolved for DXF export.");
            }

            DXFExportOptions opts = BuildDxfOptions(doc, req, warnings);
            string baseName = SanitizeFileName(
                !string.IsNullOrWhiteSpace(req.FileName)
                    ? Path.GetFileNameWithoutExtension(req.FileName!)
                    : (doc.Title ?? "export"));

            var before = SnapshotFiles(outputDir, "*.dxf");
            bool ok = doc.Export(outputDir, baseName, viewIds, opts);
            var files = CollectOutputFiles(outputDir, "*.dxf", before);

            result.ExportedViewCount = viewIds.Count;
            result.OutputFiles = files;
            result.Warnings = warnings.Count > 0 ? warnings : null;

            if (!ok || files.Count == 0)
            {
                return Fail(result, $"Revit DXF export returned {ok} with {files.Count} output file(s).");
            }

            result.Success = true;
            result.Message = $"Exported {viewIds.Count} view(s)/sheet(s) to {files.Count} DXF file(s) in '{outputDir}'.";
            return result;
        }

        private static DXFExportOptions BuildDxfOptions(Document doc, ExportModelRequest req, List<WarningRecord> warnings)
        {
            DXFExportOptions opts = new DXFExportOptions();

            if (!string.IsNullOrWhiteSpace(req.SetupName))
            {
                ExportDWGSettings? setup = new FilteredElementCollector(doc)
                    .OfClass(typeof(ExportDWGSettings))
                    .Cast<ExportDWGSettings>()
                    .FirstOrDefault(s => string.Equals(s.Name, req.SetupName!.Trim(), StringComparison.OrdinalIgnoreCase));
                if (setup != null)
                {
                    DXFExportOptions? predefined = DXFExportOptions.GetPredefinedOptions(doc, setup.Name);
                    if (predefined != null)
                    {
                        opts = predefined;
                    }
                    else
                    {
                        warnings.Add(new WarningRecord
                        {
                            Severity = "Warning",
                            Message = $"DXF export setup '{req.SetupName}' could not be loaded; using default DXFExportOptions."
                        });
                    }
                }
                else
                {
                    warnings.Add(new WarningRecord
                    {
                        Severity = "Warning",
                        Message = $"DXF export setup '{req.SetupName}' was not found; using default DXFExportOptions."
                    });
                }
            }

            if (!string.IsNullOrWhiteSpace(req.DwgVersion) &&
                Enum.TryParse(req.DwgVersion!.Trim(), ignoreCase: true, out ACADVersion acadVer))
            {
                opts.FileVersion = acadVer;
            }

            if (!string.IsNullOrWhiteSpace(req.ExportOfSolids) &&
                Enum.TryParse(req.ExportOfSolids!.Trim(), ignoreCase: true, out SolidGeometry solids))
            {
                opts.ExportOfSolids = solids;
            }

            return opts;
        }

        // ------------------------------------------------------------------
        // IFC (all Revit versions 2019–2027)
        // ------------------------------------------------------------------
        private static ExportModelResult HandleExportIfc(
            Document doc,
            ExportModelRequest req,
            string outputDir,
            ExportModelResult result)
        {
            if (!SafeCheck(() => OptionalFunctionalityUtils.IsIFCAvailable()))
            {
                return Fail(result, "IFC exporter is not available in this Revit installation.");
            }

            var opts = new IFCExportOptions();
            if (!string.IsNullOrWhiteSpace(req.IfcVersion) &&
                Enum.TryParse(req.IfcVersion!.Trim(), ignoreCase: true, out IFCVersion ifcVer))
            {
                opts.FileVersion = ifcVer;
            }
            if (req.ExportBaseQuantities.HasValue) opts.ExportBaseQuantities = req.ExportBaseQuantities.Value;
            if (req.SpaceBoundaryLevel.HasValue) opts.SpaceBoundaryLevel = req.SpaceBoundaryLevel.Value;
            if (req.WallAndColumnSplitting.HasValue) opts.WallAndColumnSplitting = req.WallAndColumnSplitting.Value;

            long? filterViewId = req.ViewId ?? (req.ViewIds != null && req.ViewIds.Count > 0 ? req.ViewIds[0] : (long?)null);
            if (filterViewId.HasValue)
            {
                opts.FilterViewId = ElementIdExtensions.FromLongId(filterViewId.Value);
            }

            if (req.IfcOptions != null)
            {
                foreach (var kv in req.IfcOptions)
                {
                    if (!string.IsNullOrWhiteSpace(kv.Key))
                        opts.AddOption(kv.Key, kv.Value ?? string.Empty);
                }
            }

            string baseName = SanitizeFileName(
                !string.IsNullOrWhiteSpace(req.FileName)
                    ? Path.GetFileNameWithoutExtension(req.FileName!)
                    : (doc.Title ?? "model"));

            bool ok;
            using (var tx = RevitTransactionHandle.Start(doc, "Export IFC"))
            {
                ok = doc.Export(outputDir, baseName, opts);
                tx.RollBack();
            }

            string expectedPath = Path.Combine(outputDir, baseName + ".ifc");
            if (!ok || !File.Exists(expectedPath))
            {
                return Fail(result, $"Revit IFC export returned {ok} (expected '{expectedPath}').");
            }

            result.Success = true;
            result.ExportedViewCount = filterViewId.HasValue ? 1 : 0;
            result.OutputFiles = new List<ExportedFileInfo>
            {
                new ExportedFileInfo { Path = expectedPath, SizeBytes = new FileInfo(expectedPath).Length }
            };
            result.Message = $"Exported IFC model to '{expectedPath}' ({result.OutputFiles[0].SizeBytes:N0} bytes).";
            return result;
        }

        // ------------------------------------------------------------------
        // NWC (all Revit versions 2019–2027, requires Navisworks exporter)
        // ------------------------------------------------------------------
        private static ExportModelResult HandleExportNwc(
            Document doc,
            ExportModelRequest req,
            string outputDir,
            ExportModelResult result)
        {
            if (!SafeCheck(() => OptionalFunctionalityUtils.IsNavisworksExporterAvailable()))
            {
                return Fail(result,
                    "Navisworks Exporter (.nwc) is not installed for this Revit version. " +
                    "Install the Autodesk Navisworks NWC Export Utility to enable 'nwc' export.");
            }

            var opts = new NavisworksExportOptions();
            long? targetViewId = req.ViewId ?? (req.ViewIds != null && req.ViewIds.Count > 0 ? req.ViewIds[0] : (long?)null);

            string scope = (req.NwcScope ?? (targetViewId.HasValue ? "view" : "model")).Trim().ToLowerInvariant();
            if (scope == "view")
            {
                if (!targetViewId.HasValue)
                    return Fail(result, "Specify 'viewId' or 'viewIds[0]' when nwcScope='view'.");
                opts.ExportScope = NavisworksExportScope.View;
                opts.ViewId = ElementIdExtensions.FromLongId(targetViewId.Value);
            }
            else
            {
                opts.ExportScope = NavisworksExportScope.Model;
            }

            if (!string.IsNullOrWhiteSpace(req.NwcCoordinates))
            {
                opts.Coordinates = string.Equals(req.NwcCoordinates!.Trim(), "internal", StringComparison.OrdinalIgnoreCase)
                    ? NavisworksCoordinates.Internal
                    : NavisworksCoordinates.Shared;
            }
            if (req.ExportLinks.HasValue) opts.ExportLinks = req.ExportLinks.Value;
            if (req.ExportRoomGeometry.HasValue) opts.ExportRoomGeometry = req.ExportRoomGeometry.Value;
            if (req.ExportElementIds.HasValue) opts.ExportElementIds = req.ExportElementIds.Value;

            string baseName = SanitizeFileName(
                !string.IsNullOrWhiteSpace(req.FileName)
                    ? Path.GetFileNameWithoutExtension(req.FileName!)
                    : (doc.Title ?? "model"));

            doc.Export(outputDir, baseName, opts);

            string expectedPath = Path.Combine(outputDir, baseName + ".nwc");
            if (!File.Exists(expectedPath))
            {
                return Fail(result, $"Revit NWC export did not produce '{expectedPath}'.");
            }

            result.Success = true;
            result.ExportedViewCount = targetViewId.HasValue ? 1 : 0;
            result.OutputFiles = new List<ExportedFileInfo>
            {
                new ExportedFileInfo { Path = expectedPath, SizeBytes = new FileInfo(expectedPath).Length }
            };
            result.Message = $"Exported NWC model to '{expectedPath}' ({result.OutputFiles[0].SizeBytes:N0} bytes).";
            return result;
        }

        // ------------------------------------------------------------------
        // Helpers
        // ------------------------------------------------------------------
        private static List<ElementId> ResolveTargetViewIds(Document doc, ExportModelRequest req, out List<WarningRecord> warnings)
        {
            var localWarnings = new List<WarningRecord>();
            warnings = localWarnings;
            var ids = new List<ElementId>();
            var seen = new HashSet<long>();

            void AddView(View? v, string label)
            {
                if (v == null)
                {
                    localWarnings.Add(new WarningRecord { Severity = "Warning", Message = $"View/sheet '{label}' was not found — skipped." });
                    return;
                }
                if (v.IsTemplate || !v.CanBePrinted)
                {
                    localWarnings.Add(new WarningRecord { Severity = "Warning", Message = $"View/sheet '{v.Name}' is a template or not printable — skipped." });
                    return;
                }
                if (seen.Add(v.Id.ToLongId()))
                {
                    ids.Add(v.Id);
                }
            }

            if (req.ViewIds != null && req.ViewIds.Count > 0)
            {
                foreach (long id in req.ViewIds)
                {
                    AddView(doc.GetElement(ElementIdExtensions.FromLongId(id)) as View, id.ToString());
                }
            }

            if (req.SheetNumbers != null && req.SheetNumbers.Count > 0)
            {
                var sheetsByNum = new FilteredElementCollector(doc)
                    .OfClass(typeof(ViewSheet))
                    .Cast<ViewSheet>()
                    .ToDictionary(s => s.SheetNumber, s => s, StringComparer.OrdinalIgnoreCase);

                foreach (string num in req.SheetNumbers)
                {
                    if (string.IsNullOrWhiteSpace(num)) continue;
                    sheetsByNum.TryGetValue(num.Trim(), out ViewSheet? sheet);
                    AddView(sheet, num);
                }
            }

            if (req.ViewId.HasValue)
            {
                AddView(doc.GetElement(ElementIdExtensions.FromLongId(req.ViewId.Value)) as View, req.ViewId.Value.ToString());
            }

            if (!string.IsNullOrWhiteSpace(req.ViewName))
            {
                View? byName = new FilteredElementCollector(doc)
                    .OfClass(typeof(View))
                    .Cast<View>()
                    .FirstOrDefault(v => !v.IsTemplate && string.Equals(v.Name, req.ViewName!.Trim(), StringComparison.OrdinalIgnoreCase));
                AddView(byName, req.ViewName!);
            }

            if (ids.Count == 0 &&
                (req.ViewIds == null || req.ViewIds.Count == 0) &&
                (req.SheetNumbers == null || req.SheetNumbers.Count == 0) &&
                !req.ViewId.HasValue &&
                string.IsNullOrWhiteSpace(req.ViewName))
            {
                AddView(doc.ActiveView, "ActiveView");
            }

            return ids;
        }

        private static Dictionary<string, DateTime> SnapshotFiles(string dir, string pattern)
        {
            var dict = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in Directory.GetFiles(dir, pattern))
            {
                dict[path] = File.GetLastWriteTimeUtc(path);
            }
            return dict;
        }

        private static List<ExportedFileInfo> CollectOutputFiles(string dir, string pattern, Dictionary<string, DateTime> before)
        {
            var list = new List<ExportedFileInfo>();
            foreach (string path in Directory.GetFiles(dir, pattern))
            {
                DateTime mtime = File.GetLastWriteTimeUtc(path);
                if (!before.TryGetValue(path, out DateTime prev) || mtime > prev)
                {
                    list.Add(new ExportedFileInfo
                    {
                        Path = path,
                        SizeBytes = new FileInfo(path).Length
                    });
                }
            }
            list.Sort((a, b) => string.Compare(a.Path, b.Path, StringComparison.OrdinalIgnoreCase));
            return list;
        }

        private static string SanitizeFileName(string raw)
        {
            string s = (raw ?? "export").Trim();
            foreach (char c in Path.GetInvalidFileNameChars())
            {
                s = s.Replace(c, '_');
            }
            return string.IsNullOrWhiteSpace(s) ? "export" : s;
        }

        private static bool SafeCheck(Func<bool> probe)
        {
            try { return probe(); }
            catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("ExportModelHandler", caughtEx); return false; }
        }

        private static ExportModelResult Fail(ExportModelResult result, string message)
        {
            result.Success = false;
            result.ErrorMessage = message;
            return result;
        }
    }
}
