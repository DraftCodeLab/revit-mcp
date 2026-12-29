using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Autodesk.Revit.DB;
using RevitMCP.Plugin.Core;
using RevitMCP.Plugin.Utils;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Plugin.Commands
{
    internal static class AnnotationCatalogExporter
    {
        public static void Emit(Document doc, StreamWriter writer, JsonSerializerOptions jsonOptions)
        {
            static string? ResolveBuiltInCategoryName(Category? cat)
            {
                if (cat == null) return null;
                long raw = cat.Id.ToLongId();
                try
                {
                    var bic = (BuiltInCategory)raw;
                    if (Enum.IsDefined(typeof(BuiltInCategory), bic))
                    {
                        return bic.ToString();
                    }
                }
                catch (Exception ex) { ExceptionTrace.Log("AnnotationCatalogExporter", ex); }
                return null;
            }

            static string? FormatColorRgb(Color? c)
            {
                if (c == null || !c.IsValid) return null;
                return $"{c.Red},{c.Green},{c.Blue}";
            }

            // 1. FamilySymbol-based annotation/detail/titleblock/tag types (single collector pass; per-element try/catch so one invalid symbol never drops the whole catalog)
            try
            {
                var symbolCollector = new FilteredElementCollector(doc)
                    .OfClass(typeof(FamilySymbol))
                    .WhereElementIsElementType();

                foreach (Element el in symbolCollector)
                {
                    if (el is not FamilySymbol sym) continue;
                    try
                    {
                        Category? cat = sym.Category;
                        if (cat == null) continue;
                        string? bicName = ResolveBuiltInCategoryName(cat);
                        long rawCatId = cat.Id.ToLongId();
                        string familyName = RevitSafeAccess.TryRead(() => sym.FamilyName, null, "ElementType.FamilyName") ?? string.Empty;
                        string typeName = sym.Name ?? string.Empty;
                        bool isActive = false;
                        try { isActive = sym.IsActive; } catch (Exception ex) { ExceptionTrace.Log("AnnotationCatalogExporter", ex); }

                        if (rawCatId == (long)BuiltInCategory.OST_TitleBlocks)
                        {
                            writer.WriteLine(JsonSerializer.Serialize(new ModelDbDumpRecord
                            {
                                Kind = "at_tb",
                                ElementId = sym.Id.ToLongId(),
                                FamilyName = familyName,
                                TypeName = typeName,
                                IsActive = isActive
                            }, jsonOptions));
                        }
                        else if (rawCatId == (long)BuiltInCategory.OST_GenericAnnotation ||
                                 rawCatId == (long)BuiltInCategory.OST_DetailComponents)
                        {
                            writer.WriteLine(JsonSerializer.Serialize(new ModelDbDumpRecord
                            {
                                Kind = "at_sym",
                                ElementId = sym.Id.ToLongId(),
                                FamilyName = familyName,
                                TypeName = typeName,
                                Category = cat.Name ?? string.Empty,
                                BuiltInCategoryName = bicName,
                                IsActive = isActive
                            }, jsonOptions));
                        }
                        else if (cat.CategoryType == CategoryType.Annotation &&
                                 bicName != null &&
                                 (bicName.IndexOf("Tag", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                  bicName.IndexOf("Keynote", StringComparison.OrdinalIgnoreCase) >= 0))
                        {
                            writer.WriteLine(JsonSerializer.Serialize(new ModelDbDumpRecord
                            {
                                Kind = "at_tag",
                                ElementId = sym.Id.ToLongId(),
                                FamilyName = familyName,
                                TypeName = typeName,
                                Category = cat.Name ?? string.Empty,
                                BuiltInCategoryName = bicName,
                                IsActive = isActive
                            }, jsonOptions));
                        }
                    }
                    catch (Exception ex) { ExceptionTrace.Log("AnnotationCatalogExporter", ex); }
                }
            }
            catch (Exception ex) { ExceptionTrace.Log("AnnotationCatalogExporter", ex); }

            // 2. DimensionType
            try
            {
                foreach (DimensionType dt in new FilteredElementCollector(doc)
                    .OfClass(typeof(DimensionType))
                    .Cast<DimensionType>())
                {
                    if (string.IsNullOrEmpty(dt.Name)) continue;
                    writer.WriteLine(JsonSerializer.Serialize(new ModelDbDumpRecord
                    {
                        Kind = "at_dim",
                        ElementId = dt.Id.ToLongId(),
                        FamilyName = dt.FamilyName ?? string.Empty,
                        TypeName = dt.Name ?? string.Empty,
                        StyleType = dt.StyleType.ToString()
                    }, jsonOptions));
                }
            }
            catch (Exception ex) { ExceptionTrace.Log("AnnotationCatalogExporter", ex); }

            // 3. TextNoteType
            try
            {
                foreach (TextNoteType tt in new FilteredElementCollector(doc)
                    .OfClass(typeof(TextNoteType))
                    .Cast<TextNoteType>())
                {
                    if (string.IsNullOrEmpty(tt.Name)) continue;
                    double? sizeMm = null;
                    string? font = null;
                    bool bold = false;
                    bool italic = false;
                    string? bg = null;
                    try
                    {
                        Parameter? ps = tt.get_Parameter(BuiltInParameter.TEXT_SIZE);
                        if (ps != null && ps.HasValue) sizeMm = Math.Round(ps.AsDouble() * 304.8, 2);
                        font = tt.get_Parameter(BuiltInParameter.TEXT_FONT)?.AsString();
                        bold = (tt.get_Parameter(BuiltInParameter.TEXT_STYLE_BOLD)?.AsInteger() ?? 0) != 0;
                        italic = (tt.get_Parameter(BuiltInParameter.TEXT_STYLE_ITALIC)?.AsInteger() ?? 0) != 0;
                        Parameter? pbg = tt.get_Parameter(BuiltInParameter.TEXT_BACKGROUND);
                        if (pbg != null && pbg.HasValue)
                        {
                            bg = pbg.AsInteger() == 0 ? "Opaque" : "Transparent";
                        }
                    }
                    catch (Exception ex) { ExceptionTrace.Log("AnnotationCatalogExporter", ex); }

                    writer.WriteLine(JsonSerializer.Serialize(new ModelDbDumpRecord
                    {
                        Kind = "at_txt",
                        ElementId = tt.Id.ToLongId(),
                        TypeName = tt.Name ?? string.Empty,
                        TextSizeMm = sizeMm,
                        FontName = font,
                        IsBold = bold,
                        IsItalic = italic,
                        Background = bg
                    }, jsonOptions));
                }
            }
            catch (Exception ex) { ExceptionTrace.Log("AnnotationCatalogExporter", ex); }

            // 4. FilledRegionType
            try
            {
                foreach (FilledRegionType frt in new FilteredElementCollector(doc)
                    .OfClass(typeof(FilledRegionType))
                    .Cast<FilledRegionType>())
                {
                    string? fgPat = null;
                    string? fgCol = null;
                    string? bgPat = null;
                    string? bgCol = null;
                    try
                    {
                        if (frt.ForegroundPatternId != null && frt.ForegroundPatternId != ElementId.InvalidElementId)
                            fgPat = doc.GetElement(frt.ForegroundPatternId)?.Name;
                        fgCol = FormatColorRgb(frt.ForegroundPatternColor);
                        if (frt.BackgroundPatternId != null && frt.BackgroundPatternId != ElementId.InvalidElementId)
                            bgPat = doc.GetElement(frt.BackgroundPatternId)?.Name;
                        bgCol = FormatColorRgb(frt.BackgroundPatternColor);
                    }
                    catch (Exception ex) { ExceptionTrace.Log("AnnotationCatalogExporter", ex); }

                    writer.WriteLine(JsonSerializer.Serialize(new ModelDbDumpRecord
                    {
                        Kind = "at_fr",
                        ElementId = frt.Id.ToLongId(),
                        TypeName = frt.Name ?? string.Empty,
                        IsMasking = frt.IsMasking,
                        FgPatternName = fgPat,
                        FgColorRgb = fgCol,
                        BgPatternName = bgPat,
                        BgColorRgb = bgCol
                    }, jsonOptions));
                }
            }
            catch (Exception ex) { ExceptionTrace.Log("AnnotationCatalogExporter", ex); }

            // 5. Revisions
            try
            {
                foreach (Revision rev in new FilteredElementCollector(doc)
                    .OfClass(typeof(Revision))
                    .Cast<Revision>())
                {
                    writer.WriteLine(JsonSerializer.Serialize(new ModelDbDumpRecord
                    {
                        Kind = "at_rev",
                        ElementId = rev.Id.ToLongId(),
                        RevisionSequence = rev.SequenceNumber,
                        RevisionNumber = rev.RevisionNumber ?? string.Empty,
                        RevisionDescription = rev.Description ?? string.Empty,
                        RevisionDate = rev.RevisionDate ?? string.Empty,
                        RevisionIssued = rev.Issued,
                        RevisionIssuedTo = rev.IssuedTo ?? string.Empty,
                        RevisionIssuedBy = rev.IssuedBy ?? string.Empty,
                        RevisionVisibility = rev.Visibility.ToString()
                    }, jsonOptions));
                }
            }
            catch (Exception ex) { ExceptionTrace.Log("AnnotationCatalogExporter", ex); }

            // 6. ViewFamilyType
            try
            {
                foreach (ViewFamilyType vft in new FilteredElementCollector(doc)
                    .OfClass(typeof(ViewFamilyType))
                    .Cast<ViewFamilyType>())
                {
                    writer.WriteLine(JsonSerializer.Serialize(new ModelDbDumpRecord
                    {
                        Kind = "at_vft",
                        ElementId = vft.Id.ToLongId(),
                        FamilyName = vft.FamilyName ?? string.Empty,
                        TypeName = vft.Name ?? string.Empty,
                        ViewFamilyName = vft.ViewFamily.ToString()
                    }, jsonOptions));
                }
            }
            catch (Exception ex) { ExceptionTrace.Log("AnnotationCatalogExporter", ex); }
        }
    }
}
