using System;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Cli.Database
{
    internal static class ModelDbFullImportDeferredWriter
    {
        public static int InsertViews(
            SqliteConnection conn,
            SqliteTransaction tx,
            List<(long ElementRowId, long LinkRowId, ModelDbDumpRecord Rec)> deferredViews,
            Dictionary<(long LinkRowId, string UniqueId), long> elementKeyToRowId,
            Dictionary<(long LinkRowId, string UniqueId), long> levelKeyToRowId)
        {
            if (deferredViews.Count == 0) return 0;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT OR REPLACE INTO views (element_row_id, name, view_type, scale, is_template, template_row_id, level_row_id, discipline)
                VALUES ($erid, $n, $vty, $sc, $tpl, $tplRow, $lvlRow, $disc);";
            var pErid = cmd.Parameters.Add("$erid", SqliteType.Integer);
            var pName = cmd.Parameters.Add("$n", SqliteType.Text);
            var pVty = cmd.Parameters.Add("$vty", SqliteType.Text);
            var pSc = cmd.Parameters.Add("$sc", SqliteType.Integer);
            var pTpl = cmd.Parameters.Add("$tpl", SqliteType.Integer);
            var pTplRow = cmd.Parameters.Add("$tplRow", SqliteType.Integer);
            var pLvlRow = cmd.Parameters.Add("$lvlRow", SqliteType.Integer);
            var pDisc = cmd.Parameters.Add("$disc", SqliteType.Text);
            cmd.Prepare();

            int count = 0;
            foreach (var (erid, linkRowId, rec) in deferredViews)
            {
                pErid.Value = erid;
                pName.Value = rec.Name ?? string.Empty;
                pVty.Value = rec.ViewType ?? string.Empty;
                pSc.Value = rec.Scale.HasValue ? (object)rec.Scale.Value : DBNull.Value;
                pTpl.Value = rec.IsTemplate ? 1 : 0;
                pTplRow.Value = ModelDbMetaHelpers.ResolveOptionalElementRowId(rec.TemplateUniqueId, linkRowId, elementKeyToRowId);
                pLvlRow.Value = ModelDbMetaHelpers.ResolveOptionalLevelRowId(rec.LevelUniqueId, linkRowId, levelKeyToRowId);
                pDisc.Value = (object?)rec.Discipline ?? DBNull.Value;
                cmd.ExecuteNonQuery();
                count++;
            }
            return count;
        }

        public static int InsertViewports(
            SqliteConnection conn,
            SqliteTransaction tx,
            List<(long ElementRowId, long LinkRowId, ModelDbDumpRecord Rec)> deferredViewports,
            Dictionary<(long LinkRowId, string UniqueId), long> elementKeyToRowId)
        {
            if (deferredViewports.Count == 0) return 0;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT OR REPLACE INTO viewports (element_row_id, sheet_row_id, view_row_id, detail_number)
                VALUES ($erid, $shRow, $vwRow, $dnum);";
            var pErid = cmd.Parameters.Add("$erid", SqliteType.Integer);
            var pShRow = cmd.Parameters.Add("$shRow", SqliteType.Integer);
            var pVwRow = cmd.Parameters.Add("$vwRow", SqliteType.Integer);
            var pDnum = cmd.Parameters.Add("$dnum", SqliteType.Text);
            cmd.Prepare();

            int count = 0;
            foreach (var (erid, linkRowId, rec) in deferredViewports)
            {
                if (string.IsNullOrEmpty(rec.SheetUniqueId) || string.IsNullOrEmpty(rec.ViewUniqueId)) continue;
                if (!elementKeyToRowId.TryGetValue((linkRowId, rec.SheetUniqueId!), out long shRow)) continue;
                if (!elementKeyToRowId.TryGetValue((linkRowId, rec.ViewUniqueId!), out long vwRow)) continue;

                pErid.Value = erid;
                pShRow.Value = shRow;
                pVwRow.Value = vwRow;
                pDnum.Value = (object?)rec.DetailNumber ?? DBNull.Value;
                cmd.ExecuteNonQuery();
                count++;
            }
            return count;
        }

        public static int InsertScheduleInstances(
            SqliteConnection conn,
            SqliteTransaction tx,
            List<(long ElementRowId, long LinkRowId, ModelDbDumpRecord Rec)> deferredScheduleInstances,
            Dictionary<(long LinkRowId, string UniqueId), long> elementKeyToRowId)
        {
            if (deferredScheduleInstances.Count == 0) return 0;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT OR REPLACE INTO schedule_instances (element_row_id, sheet_row_id, schedule_row_id)
                VALUES ($erid, $shRow, $scRow);";
            var pErid = cmd.Parameters.Add("$erid", SqliteType.Integer);
            var pShRow = cmd.Parameters.Add("$shRow", SqliteType.Integer);
            var pScRow = cmd.Parameters.Add("$scRow", SqliteType.Integer);
            cmd.Prepare();

            int count = 0;
            foreach (var (erid, linkRowId, rec) in deferredScheduleInstances)
            {
                if (string.IsNullOrEmpty(rec.SheetUniqueId) || string.IsNullOrEmpty(rec.ScheduleUniqueId)) continue;
                if (!elementKeyToRowId.TryGetValue((linkRowId, rec.SheetUniqueId!), out long shRow)) continue;
                if (!elementKeyToRowId.TryGetValue((linkRowId, rec.ScheduleUniqueId!), out long scRow)) continue;

                pErid.Value = erid;
                pShRow.Value = shRow;
                pScRow.Value = scRow;
                cmd.ExecuteNonQuery();
                count++;
            }
            return count;
        }

        public static int InsertRelations(
            SqliteConnection conn,
            SqliteTransaction tx,
            List<(long ElementRowId, long LinkRowId, ModelDbDumpRecord Rec)> deferredRelations,
            Dictionary<(long LinkRowId, string UniqueId), long> elementKeyToRowId)
        {
            if (deferredRelations.Count == 0) return 0;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT OR REPLACE INTO element_relations (
                    element_row_id, host_row_id, super_component_row_id,
                    group_row_id, assembly_row_id,
                    room_row_id, from_room_row_id, to_room_row_id)
                VALUES ($erid, $h, $scp, $grp, $asm, $rm, $frm, $trm);";
            var pErid = cmd.Parameters.Add("$erid", SqliteType.Integer);
            var pH = cmd.Parameters.Add("$h", SqliteType.Integer);
            var pScp = cmd.Parameters.Add("$scp", SqliteType.Integer);
            var pGrp = cmd.Parameters.Add("$grp", SqliteType.Integer);
            var pAsm = cmd.Parameters.Add("$asm", SqliteType.Integer);
            var pRm = cmd.Parameters.Add("$rm", SqliteType.Integer);
            var pFrm = cmd.Parameters.Add("$frm", SqliteType.Integer);
            var pTrm = cmd.Parameters.Add("$trm", SqliteType.Integer);
            cmd.Prepare();

            int count = 0;
            foreach (var (erid, linkRowId, rec) in deferredRelations)
            {
                object hVal = ModelDbMetaHelpers.ResolveOptionalElementRowId(rec.HostUniqueId, linkRowId, elementKeyToRowId);
                object scpVal = ModelDbMetaHelpers.ResolveOptionalElementRowId(rec.SuperComponentUniqueId, linkRowId, elementKeyToRowId);
                object grpVal = ModelDbMetaHelpers.ResolveOptionalElementRowId(rec.GroupUniqueId, linkRowId, elementKeyToRowId);
                object asmVal = ModelDbMetaHelpers.ResolveOptionalElementRowId(rec.AssemblyUniqueId, linkRowId, elementKeyToRowId);
                object rmVal = ModelDbMetaHelpers.ResolveOptionalElementRowId(rec.RoomUniqueId, linkRowId, elementKeyToRowId);
                object frmVal = ModelDbMetaHelpers.ResolveOptionalElementRowId(rec.FromRoomUniqueId, linkRowId, elementKeyToRowId);
                object trmVal = ModelDbMetaHelpers.ResolveOptionalElementRowId(rec.ToRoomUniqueId, linkRowId, elementKeyToRowId);

                if (hVal == DBNull.Value && scpVal == DBNull.Value && grpVal == DBNull.Value &&
                    asmVal == DBNull.Value && rmVal == DBNull.Value && frmVal == DBNull.Value && trmVal == DBNull.Value)
                {
                    continue;
                }

                pErid.Value = erid;
                pH.Value = hVal;
                pScp.Value = scpVal;
                pGrp.Value = grpVal;
                pAsm.Value = asmVal;
                pRm.Value = rmVal;
                pFrm.Value = frmVal;
                pTrm.Value = trmVal;
                cmd.ExecuteNonQuery();
                count++;
            }
            return count;
        }

        public static void ResolveDeferredTypeAndLevelLinks(
            SqliteConnection conn,
            SqliteTransaction tx,
            List<(long RowId, long LinkRowId, string TypeUid)> deferredTypeLinks,
            List<(long RowId, long LinkRowId, string LevelUid)> deferredLevelLinks,
            Dictionary<(long LinkRowId, string UniqueId), long> typeKeyToRowId,
            Dictionary<(long LinkRowId, string UniqueId), long> levelKeyToRowId)
        {
            if (deferredTypeLinks.Count > 0)
            {
                using var updTypeCmd = conn.CreateCommand();
                updTypeCmd.Transaction = tx;
                updTypeCmd.CommandText = "UPDATE elements SET type_row_id = $tr WHERE row_id = $rid;";
                var pTr = updTypeCmd.Parameters.Add("$tr", SqliteType.Integer);
                var pRid = updTypeCmd.Parameters.Add("$rid", SqliteType.Integer);
                updTypeCmd.Prepare();

                foreach (var (rowId, linkRowId, typeUid) in deferredTypeLinks)
                {
                    if (typeKeyToRowId.TryGetValue((linkRowId, typeUid), out long typeRowId))
                    {
                        pTr.Value = typeRowId;
                        pRid.Value = rowId;
                        updTypeCmd.ExecuteNonQuery();
                    }
                }
            }

            if (deferredLevelLinks.Count > 0)
            {
                using var updLvlCmd = conn.CreateCommand();
                updLvlCmd.Transaction = tx;
                updLvlCmd.CommandText = "UPDATE elements SET level_row_id = $lr WHERE row_id = $rid;";
                var pLr = updLvlCmd.Parameters.Add("$lr", SqliteType.Integer);
                var pRid = updLvlCmd.Parameters.Add("$rid", SqliteType.Integer);
                updLvlCmd.Prepare();

                foreach (var (rowId, linkRowId, levelUid) in deferredLevelLinks)
                {
                    if (levelKeyToRowId.TryGetValue((linkRowId, levelUid), out long levelRowId))
                    {
                        pLr.Value = levelRowId;
                        pRid.Value = rowId;
                        updLvlCmd.ExecuteNonQuery();
                    }
                }
            }
        }
    }
}
