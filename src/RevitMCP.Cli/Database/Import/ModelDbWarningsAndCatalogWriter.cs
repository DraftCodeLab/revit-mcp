using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Cli.Database
{
    internal static class ModelDbWarningsAndCatalogWriter
    {
        private static void ExecuteNonQuery(SqliteConnection conn, SqliteTransaction? tx, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        public static void ReplaceAnnotationCatalog(
            SqliteConnection conn,
            SqliteTransaction tx,
            List<ModelDbDumpRecord> records,
            bool clearExisting)
        {
            if (clearExisting)
            {
                ExecuteNonQuery(conn, tx, @"
                    DELETE FROM tag_types;
                    DELETE FROM dimension_types;
                    DELETE FROM text_note_types;
                    DELETE FROM filled_region_types;
                    DELETE FROM annotation_symbol_types;
                    DELETE FROM title_block_types;
                    DELETE FROM revisions;
                    DELETE FROM view_family_types;
                ");
            }

            using var insTag = conn.CreateCommand();
            insTag.Transaction = tx;
            insTag.CommandText = "INSERT OR REPLACE INTO tag_types (type_id, family_name, type_name, category, built_in_category, is_active) VALUES ($id, $fam, $tn, $cat, $bic, $act);";
            var pTagId = insTag.Parameters.Add("$id", SqliteType.Integer);
            var pTagFam = insTag.Parameters.Add("$fam", SqliteType.Text);
            var pTagTn = insTag.Parameters.Add("$tn", SqliteType.Text);
            var pTagCat = insTag.Parameters.Add("$cat", SqliteType.Text);
            var pTagBic = insTag.Parameters.Add("$bic", SqliteType.Text);
            var pTagAct = insTag.Parameters.Add("$act", SqliteType.Integer);
            insTag.Prepare();

            using var insDim = conn.CreateCommand();
            insDim.Transaction = tx;
            insDim.CommandText = "INSERT OR REPLACE INTO dimension_types (type_id, family_name, type_name, style_type) VALUES ($id, $fam, $tn, $sty);";
            var pDimId = insDim.Parameters.Add("$id", SqliteType.Integer);
            var pDimFam = insDim.Parameters.Add("$fam", SqliteType.Text);
            var pDimTn = insDim.Parameters.Add("$tn", SqliteType.Text);
            var pDimSty = insDim.Parameters.Add("$sty", SqliteType.Text);
            insDim.Prepare();

            using var insTxt = conn.CreateCommand();
            insTxt.Transaction = tx;
            insTxt.CommandText = "INSERT OR REPLACE INTO text_note_types (type_id, type_name, text_size_mm, font_name, is_bold, is_italic, background) VALUES ($id, $tn, $sz, $fnt, $bld, $itl, $bg);";
            var pTxtId = insTxt.Parameters.Add("$id", SqliteType.Integer);
            var pTxtTn = insTxt.Parameters.Add("$tn", SqliteType.Text);
            var pTxtSz = insTxt.Parameters.Add("$sz", SqliteType.Real);
            var pTxtFnt = insTxt.Parameters.Add("$fnt", SqliteType.Text);
            var pTxtBld = insTxt.Parameters.Add("$bld", SqliteType.Integer);
            var pTxtItl = insTxt.Parameters.Add("$itl", SqliteType.Integer);
            var pTxtBg = insTxt.Parameters.Add("$bg", SqliteType.Text);
            insTxt.Prepare();

            using var insFr = conn.CreateCommand();
            insFr.Transaction = tx;
            insFr.CommandText = "INSERT OR REPLACE INTO filled_region_types (type_id, type_name, is_masking, fg_pattern_name, fg_color_rgb, bg_pattern_name, bg_color_rgb) VALUES ($id, $tn, $msk, $fgp, $fgc, $bgp, $bgc);";
            var pFrId = insFr.Parameters.Add("$id", SqliteType.Integer);
            var pFrTn = insFr.Parameters.Add("$tn", SqliteType.Text);
            var pFrMsk = insFr.Parameters.Add("$msk", SqliteType.Integer);
            var pFrFgp = insFr.Parameters.Add("$fgp", SqliteType.Text);
            var pFrFgc = insFr.Parameters.Add("$fgc", SqliteType.Text);
            var pFrBgp = insFr.Parameters.Add("$bgp", SqliteType.Text);
            var pFrBgc = insFr.Parameters.Add("$bgc", SqliteType.Text);
            insFr.Prepare();

            using var insSym = conn.CreateCommand();
            insSym.Transaction = tx;
            insSym.CommandText = "INSERT OR REPLACE INTO annotation_symbol_types (type_id, family_name, type_name, category, built_in_category, is_active) VALUES ($id, $fam, $tn, $cat, $bic, $act);";
            var pSymId = insSym.Parameters.Add("$id", SqliteType.Integer);
            var pSymFam = insSym.Parameters.Add("$fam", SqliteType.Text);
            var pSymTn = insSym.Parameters.Add("$tn", SqliteType.Text);
            var pSymCat = insSym.Parameters.Add("$cat", SqliteType.Text);
            var pSymBic = insSym.Parameters.Add("$bic", SqliteType.Text);
            var pSymAct = insSym.Parameters.Add("$act", SqliteType.Integer);
            insSym.Prepare();

            using var insTb = conn.CreateCommand();
            insTb.Transaction = tx;
            insTb.CommandText = "INSERT OR REPLACE INTO title_block_types (type_id, family_name, type_name, is_active) VALUES ($id, $fam, $tn, $act);";
            var pTbId = insTb.Parameters.Add("$id", SqliteType.Integer);
            var pTbFam = insTb.Parameters.Add("$fam", SqliteType.Text);
            var pTbTn = insTb.Parameters.Add("$tn", SqliteType.Text);
            var pTbAct = insTb.Parameters.Add("$act", SqliteType.Integer);
            insTb.Prepare();

            using var insRev = conn.CreateCommand();
            insRev.Transaction = tx;
            insRev.CommandText = "INSERT OR REPLACE INTO revisions (revision_id, sequence_number, revision_number, description, revision_date, issued, issued_to, issued_by, visibility) VALUES ($id, $seq, $num, $desc, $dt, $iss, $ito, $iby, $vis);";
            var pRevId = insRev.Parameters.Add("$id", SqliteType.Integer);
            var pRevSeq = insRev.Parameters.Add("$seq", SqliteType.Integer);
            var pRevNum = insRev.Parameters.Add("$num", SqliteType.Text);
            var pRevDesc = insRev.Parameters.Add("$desc", SqliteType.Text);
            var pRevDt = insRev.Parameters.Add("$dt", SqliteType.Text);
            var pRevIss = insRev.Parameters.Add("$iss", SqliteType.Integer);
            var pRevIto = insRev.Parameters.Add("$ito", SqliteType.Text);
            var pRevIby = insRev.Parameters.Add("$iby", SqliteType.Text);
            var pRevVis = insRev.Parameters.Add("$vis", SqliteType.Text);
            insRev.Prepare();

            using var insVft = conn.CreateCommand();
            insVft.Transaction = tx;
            insVft.CommandText = "INSERT OR REPLACE INTO view_family_types (type_id, family_name, type_name, view_family) VALUES ($id, $fam, $tn, $vf);";
            var pVftId = insVft.Parameters.Add("$id", SqliteType.Integer);
            var pVftFam = insVft.Parameters.Add("$fam", SqliteType.Text);
            var pVftTn = insVft.Parameters.Add("$tn", SqliteType.Text);
            var pVftVf = insVft.Parameters.Add("$vf", SqliteType.Text);
            insVft.Prepare();

            foreach (ModelDbDumpRecord rec in records)
            {
                if (!rec.ElementId.HasValue) continue;
                long id = rec.ElementId.Value;

                switch (rec.Kind)
                {
                    case "at_tag":
                        pTagId.Value = id;
                        pTagFam.Value = rec.FamilyName ?? string.Empty;
                        pTagTn.Value = rec.TypeName ?? string.Empty;
                        pTagCat.Value = rec.Category ?? string.Empty;
                        pTagBic.Value = (object?)rec.BuiltInCategoryName ?? DBNull.Value;
                        pTagAct.Value = rec.IsActive ? 1 : 0;
                        insTag.ExecuteNonQuery();
                        break;
                    case "at_dim":
                        pDimId.Value = id;
                        pDimFam.Value = rec.FamilyName ?? string.Empty;
                        pDimTn.Value = rec.TypeName ?? string.Empty;
                        pDimSty.Value = rec.StyleType ?? string.Empty;
                        insDim.ExecuteNonQuery();
                        break;
                    case "at_txt":
                        pTxtId.Value = id;
                        pTxtTn.Value = rec.TypeName ?? string.Empty;
                        pTxtSz.Value = (object?)rec.TextSizeMm ?? DBNull.Value;
                        pTxtFnt.Value = (object?)rec.FontName ?? DBNull.Value;
                        pTxtBld.Value = rec.IsBold ? 1 : 0;
                        pTxtItl.Value = rec.IsItalic ? 1 : 0;
                        pTxtBg.Value = (object?)rec.Background ?? DBNull.Value;
                        insTxt.ExecuteNonQuery();
                        break;
                    case "at_fr":
                        pFrId.Value = id;
                        pFrTn.Value = rec.TypeName ?? string.Empty;
                        pFrMsk.Value = rec.IsMasking ? 1 : 0;
                        pFrFgp.Value = (object?)rec.FgPatternName ?? DBNull.Value;
                        pFrFgc.Value = (object?)rec.FgColorRgb ?? DBNull.Value;
                        pFrBgp.Value = (object?)rec.BgPatternName ?? DBNull.Value;
                        pFrBgc.Value = (object?)rec.BgColorRgb ?? DBNull.Value;
                        insFr.ExecuteNonQuery();
                        break;
                    case "at_sym":
                        pSymId.Value = id;
                        pSymFam.Value = rec.FamilyName ?? string.Empty;
                        pSymTn.Value = rec.TypeName ?? string.Empty;
                        pSymCat.Value = rec.Category ?? string.Empty;
                        pSymBic.Value = (object?)rec.BuiltInCategoryName ?? DBNull.Value;
                        pSymAct.Value = rec.IsActive ? 1 : 0;
                        insSym.ExecuteNonQuery();
                        break;
                    case "at_tb":
                        pTbId.Value = id;
                        pTbFam.Value = rec.FamilyName ?? string.Empty;
                        pTbTn.Value = rec.TypeName ?? string.Empty;
                        pTbAct.Value = rec.IsActive ? 1 : 0;
                        insTb.ExecuteNonQuery();
                        break;
                    case "at_rev":
                        pRevId.Value = id;
                        pRevSeq.Value = rec.RevisionSequence;
                        pRevNum.Value = rec.RevisionNumber ?? string.Empty;
                        pRevDesc.Value = rec.RevisionDescription ?? string.Empty;
                        pRevDt.Value = rec.RevisionDate ?? string.Empty;
                        pRevIss.Value = rec.RevisionIssued ? 1 : 0;
                        pRevIto.Value = rec.RevisionIssuedTo ?? string.Empty;
                        pRevIby.Value = rec.RevisionIssuedBy ?? string.Empty;
                        pRevVis.Value = rec.RevisionVisibility ?? string.Empty;
                        insRev.ExecuteNonQuery();
                        break;
                    case "at_vft":
                        pVftId.Value = id;
                        pVftFam.Value = rec.FamilyName ?? string.Empty;
                        pVftTn.Value = rec.TypeName ?? string.Empty;
                        pVftVf.Value = rec.ViewFamilyName ?? string.Empty;
                        insVft.ExecuteNonQuery();
                        break;
                }
            }
        }

        public static int InsertWarnings(
            SqliteConnection conn,
            SqliteTransaction tx,
            List<ModelDbDumpRecord> deferredWarnings)
        {
            var hostEidToRowId = new Dictionary<long, long>();
            using (var mapCmd = conn.CreateCommand())
            {
                mapCmd.Transaction = tx;
                mapCmd.CommandText = "SELECT element_id, row_id FROM elements WHERE link_row_id = 0;";
                using var reader = mapCmd.ExecuteReader();
                while (reader.Read())
                {
                    long eid = reader.GetInt64(0);
                    long rid = reader.GetInt64(1);
                    hostEidToRowId[eid] = rid;
                }
            }

            using var insWarnCmd = conn.CreateCommand();
            insWarnCmd.Transaction = tx;
            insWarnCmd.CommandText = @"
                INSERT OR REPLACE INTO warnings (warning_id, definition_id, severity, description, element_count)
                VALUES ($wid, $def, $sev, $desc, $cnt);";
            var pWid = insWarnCmd.Parameters.Add("$wid", SqliteType.Integer);
            var pDef = insWarnCmd.Parameters.Add("$def", SqliteType.Text);
            var pSev = insWarnCmd.Parameters.Add("$sev", SqliteType.Text);
            var pDesc = insWarnCmd.Parameters.Add("$desc", SqliteType.Text);
            var pCnt = insWarnCmd.Parameters.Add("$cnt", SqliteType.Integer);
            insWarnCmd.Prepare();

            using var insElemCmd = conn.CreateCommand();
            insElemCmd.Transaction = tx;
            insElemCmd.CommandText = @"
                INSERT OR IGNORE INTO warning_elements (warning_id, element_id, element_row_id, role)
                VALUES ($wid, $eid, $erid, $role);";
            var pWeWid = insElemCmd.Parameters.Add("$wid", SqliteType.Integer);
            var pWeEid = insElemCmd.Parameters.Add("$eid", SqliteType.Integer);
            var pWeErid = insElemCmd.Parameters.Add("$erid", SqliteType.Integer);
            var pWeRole = insElemCmd.Parameters.Add("$role", SqliteType.Text);
            insElemCmd.Prepare();

            int inserted = 0;
            int fallbackOrdinal = 0;
            var seenEids = new HashSet<long>();

            foreach (ModelDbDumpRecord rec in deferredWarnings)
            {
                fallbackOrdinal++;
                int wid = rec.WarningId > 0 ? rec.WarningId : fallbackOrdinal;

                seenEids.Clear();
                if (rec.WarningFailingElementIds != null)
                {
                    foreach (long eid in rec.WarningFailingElementIds) seenEids.Add(eid);
                }
                if (rec.WarningAdditionalElementIds != null)
                {
                    foreach (long eid in rec.WarningAdditionalElementIds) seenEids.Add(eid);
                }

                pWid.Value = wid;
                pDef.Value = rec.WarningDefinitionId ?? string.Empty;
                pSev.Value = string.IsNullOrEmpty(rec.WarningSeverity) ? "Warning" : rec.WarningSeverity!;
                pDesc.Value = rec.WarningDescription ?? string.Empty;
                pCnt.Value = seenEids.Count;
                insWarnCmd.ExecuteNonQuery();
                inserted++;

                if (rec.WarningFailingElementIds != null)
                {
                    foreach (long eid in rec.WarningFailingElementIds)
                    {
                        pWeWid.Value = wid;
                        pWeEid.Value = eid;
                        pWeErid.Value = hostEidToRowId.TryGetValue(eid, out long rid) ? (object)rid : DBNull.Value;
                        pWeRole.Value = "failing";
                        insElemCmd.ExecuteNonQuery();
                    }
                }

                if (rec.WarningAdditionalElementIds != null)
                {
                    foreach (long eid in rec.WarningAdditionalElementIds)
                    {
                        pWeWid.Value = wid;
                        pWeEid.Value = eid;
                        pWeErid.Value = hostEidToRowId.TryGetValue(eid, out long rid) ? (object)rid : DBNull.Value;
                        pWeRole.Value = "additional";
                        insElemCmd.ExecuteNonQuery();
                    }
                }
            }

            return inserted;
        }
    }
}
