using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Cli.Database
{
    internal sealed class PreparedFullImportCommands : IDisposable
    {
        private readonly SqliteCommand _upsertLink;
        private readonly SqliteCommand? _markLinkSeen;
        private readonly SqliteCommand _upsertLevel;
        private readonly SqliteCommand? _markLevelSeen;
        private readonly SqliteCommand _upsertLookup;
        private readonly SqliteCommand _upsertElement;
        private readonly SqliteCommand? _markElementSeen;
        private readonly SqliteCommand _upsertParamDef;
        private readonly SqliteCommand? _markParamDefSeen;
        private readonly SqliteCommand _upsertParam;
        private readonly SqliteCommand _upsertSheet;
        private readonly SqliteCommand _upsertGeo;
        private readonly SqliteCommand _upsertSpatial;

        public PreparedFullImportCommands(SqliteConnection conn, SqliteTransaction tx, bool trackSeen = true)
        {
            _upsertLink = Prep(conn, tx, @"
                INSERT INTO links (unique_id, element_id, name, doc_title, doc_path, is_loaded)
                VALUES ($u, $eid, $n, $dt, $dp, $ld)
                ON CONFLICT(unique_id) DO UPDATE SET
                    element_id = excluded.element_id, name = excluded.name,
                    doc_title = excluded.doc_title, doc_path = excluded.doc_path, is_loaded = excluded.is_loaded
                RETURNING link_row_id;",
                ("$u", SqliteType.Text), ("$eid", SqliteType.Integer), ("$n", SqliteType.Text),
                ("$dt", SqliteType.Text), ("$dp", SqliteType.Text), ("$ld", SqliteType.Integer));

            _markLinkSeen = trackSeen
                ? Prep(conn, tx, "INSERT OR IGNORE INTO _seen_links (u) VALUES ($u);", ("$u", SqliteType.Text))
                : null;

            _upsertLevel = Prep(conn, tx, @"
                INSERT INTO levels (link_row_id, unique_id, element_id, name, elev_mm)
                VALUES ($lid, $u, $eid, $n, $elev)
                ON CONFLICT(link_row_id, unique_id) DO UPDATE SET
                    element_id = excluded.element_id, name = excluded.name, elev_mm = excluded.elev_mm
                RETURNING row_id;",
                ("$lid", SqliteType.Integer), ("$u", SqliteType.Text), ("$eid", SqliteType.Integer),
                ("$n", SqliteType.Text), ("$elev", SqliteType.Real));

            _markLevelSeen = trackSeen
                ? Prep(conn, tx, "INSERT OR IGNORE INTO _seen_levels (lid, u) VALUES ($lid, $u);", ("$lid", SqliteType.Integer), ("$u", SqliteType.Text))
                : null;

            _upsertLookup = Prep(conn, tx, @"
                INSERT INTO lookup_elements (unique_id, element_id, kind, name)
                VALUES ($u, $eid, $kind, $n)
                ON CONFLICT(unique_id) DO UPDATE SET
                    element_id = excluded.element_id, kind = excluded.kind, name = excluded.name;",
                ("$u", SqliteType.Text), ("$eid", SqliteType.Integer), ("$kind", SqliteType.Text), ("$n", SqliteType.Text));

            _upsertElement = Prep(conn, tx, @"
                INSERT INTO elements (link_row_id, unique_id, element_id, is_type, category, category_id, family_name, type_name, type_row_id, level_row_id, workset_name)
                VALUES ($lid, $u, $eid, $isType, $cat, $cid, $fam, $tn, $typeRowId, $levelRowId, $ws)
                ON CONFLICT(link_row_id, unique_id) DO UPDATE SET
                    element_id = excluded.element_id, is_type = excluded.is_type, category = excluded.category,
                    category_id = excluded.category_id, family_name = excluded.family_name, type_name = excluded.type_name,
                    type_row_id = excluded.type_row_id, level_row_id = excluded.level_row_id, workset_name = excluded.workset_name
                RETURNING row_id;",
                ("$lid", SqliteType.Integer), ("$u", SqliteType.Text), ("$eid", SqliteType.Integer), ("$isType", SqliteType.Integer),
                ("$cat", SqliteType.Text), ("$cid", SqliteType.Integer), ("$fam", SqliteType.Text), ("$tn", SqliteType.Text),
                ("$typeRowId", SqliteType.Integer), ("$levelRowId", SqliteType.Integer), ("$ws", SqliteType.Text));

            _markElementSeen = trackSeen
                ? Prep(conn, tx, "INSERT OR IGNORE INTO _seen_elements (lid, u) VALUES ($lid, $u);", ("$lid", SqliteType.Integer), ("$u", SqliteType.Text))
                : null;

            _upsertParamDef = Prep(conn, tx, @"
                INSERT INTO param_defs (param_id, name, guid, built_in_param, storage_type, spec_type_id, unit_type_id, unit_symbol)
                VALUES ($pid, $n, $g, $bip, $st, $sp, $ut, $us)
                ON CONFLICT(param_id) DO UPDATE SET
                    name = excluded.name, guid = excluded.guid, built_in_param = excluded.built_in_param,
                    storage_type = excluded.storage_type, spec_type_id = excluded.spec_type_id,
                    unit_type_id = excluded.unit_type_id, unit_symbol = excluded.unit_symbol;",
                ("$pid", SqliteType.Integer), ("$n", SqliteType.Text), ("$g", SqliteType.Text), ("$bip", SqliteType.Text),
                ("$st", SqliteType.Text), ("$sp", SqliteType.Text), ("$ut", SqliteType.Text), ("$us", SqliteType.Text));

            _markParamDefSeen = trackSeen
                ? Prep(conn, tx, "INSERT OR IGNORE INTO _seen_param_defs (pid) VALUES ($pid);", ("$pid", SqliteType.Integer))
                : null;

            _upsertParam = Prep(conn, tx, @"
                INSERT OR REPLACE INTO parameters (element_row_id, param_id, value_text, value_num, value_element_id, is_readonly)
                VALUES ($erid, $pid, $vt, $vn, $ve, $ro);",
                ("$erid", SqliteType.Integer), ("$pid", SqliteType.Integer), ("$vt", SqliteType.Text),
                ("$vn", SqliteType.Real), ("$ve", SqliteType.Integer), ("$ro", SqliteType.Integer));

            _upsertSheet = Prep(conn, tx, @"
                INSERT OR REPLACE INTO sheets (element_row_id, sheet_number, sheet_name, is_placeholder, title_block_type_id, width_mm, height_mm)
                VALUES ($erid, $snum, $snam, $ph, $tbtid, $shw, $shh);",
                ("$erid", SqliteType.Integer), ("$snum", SqliteType.Text), ("$snam", SqliteType.Text),
                ("$ph", SqliteType.Integer), ("$tbtid", SqliteType.Integer), ("$shw", SqliteType.Real), ("$shh", SqliteType.Real));

            _upsertGeo = Prep(conn, tx, @"
                INSERT OR REPLACE INTO geometry (
                    element_row_id, loc_kind, loc_x_mm, loc_y_mm, loc_z_mm,
                    end_x_mm, end_y_mm, end_z_mm, rotation_deg,
                    min_x_mm, min_y_mm, min_z_mm, max_x_mm, max_y_mm, max_z_mm)
                VALUES ($erid, $gk, $lx, $ly, $lz, $ex, $ey, $ez, $rot, $mnx, $mny, $mnz, $mxx, $mxy, $mxz);",
                ("$erid", SqliteType.Integer), ("$gk", SqliteType.Text), ("$lx", SqliteType.Real), ("$ly", SqliteType.Real),
                ("$lz", SqliteType.Real), ("$ex", SqliteType.Real), ("$ey", SqliteType.Real), ("$ez", SqliteType.Real),
                ("$rot", SqliteType.Real), ("$mnx", SqliteType.Real), ("$mny", SqliteType.Real), ("$mnz", SqliteType.Real),
                ("$mxx", SqliteType.Real), ("$mxy", SqliteType.Real), ("$mxz", SqliteType.Real));

            _upsertSpatial = Prep(conn, tx, @"
                INSERT OR REPLACE INTO spatial_elements (element_row_id, kind, number, name, area_m2, volume_m3, is_placed, is_enclosed)
                VALUES ($erid, $spk, $spn, $n, $area, $vol, $pl, $enc);",
                ("$erid", SqliteType.Integer), ("$spk", SqliteType.Text), ("$spn", SqliteType.Text), ("$n", SqliteType.Text),
                ("$area", SqliteType.Real), ("$vol", SqliteType.Real), ("$pl", SqliteType.Integer), ("$enc", SqliteType.Integer));
        }

        public long UpsertLink(ModelDbDumpRecord rec)
        {
            _upsertLink.Parameters["$u"].Value = rec.UniqueId!;
            _upsertLink.Parameters["$eid"].Value = rec.ElementId ?? 0L;
            _upsertLink.Parameters["$n"].Value = rec.Name ?? string.Empty;
            _upsertLink.Parameters["$dt"].Value = (object?)rec.DocTitle ?? DBNull.Value;
            _upsertLink.Parameters["$dp"].Value = (object?)rec.DocPath ?? DBNull.Value;
            _upsertLink.Parameters["$ld"].Value = rec.IsLoaded ? 1 : 0;
            long rowId = Convert.ToInt64(_upsertLink.ExecuteScalar(), CultureInfo.InvariantCulture);

            if (_markLinkSeen != null)
            {
                _markLinkSeen.Parameters["$u"].Value = rec.UniqueId!;
                _markLinkSeen.ExecuteNonQuery();
            }
            return rowId;
        }

        public long UpsertLevel(long linkRowId, ModelDbDumpRecord rec)
        {
            _upsertLevel.Parameters["$lid"].Value = linkRowId;
            _upsertLevel.Parameters["$u"].Value = rec.UniqueId!;
            _upsertLevel.Parameters["$eid"].Value = rec.ElementId ?? 0L;
            _upsertLevel.Parameters["$n"].Value = rec.Name ?? string.Empty;
            _upsertLevel.Parameters["$elev"].Value = rec.ElevMm ?? 0.0;
            long rowId = Convert.ToInt64(_upsertLevel.ExecuteScalar(), CultureInfo.InvariantCulture);

            if (_markLevelSeen != null)
            {
                _markLevelSeen.Parameters["$lid"].Value = linkRowId;
                _markLevelSeen.Parameters["$u"].Value = rec.UniqueId!;
                _markLevelSeen.ExecuteNonQuery();
            }
            return rowId;
        }

        public void UpsertLookup(ModelDbDumpRecord rec)
        {
            _upsertLookup.Parameters["$u"].Value = rec.UniqueId!;
            _upsertLookup.Parameters["$eid"].Value = rec.ElementId ?? 0L;
            _upsertLookup.Parameters["$kind"].Value = rec.LookupKind ?? string.Empty;
            _upsertLookup.Parameters["$n"].Value = rec.Name ?? string.Empty;
            _upsertLookup.ExecuteNonQuery();
        }

        public long UpsertElement(
            long linkRowId,
            ModelDbDumpRecord rec,
            Dictionary<(long LinkRowId, string UniqueId), long> typeKeyToRowId,
            Dictionary<(long LinkRowId, string UniqueId), long> levelKeyToRowId,
            out bool deferType,
            out bool deferLevel)
        {
            deferType = false;
            deferLevel = false;

            _upsertElement.Parameters["$lid"].Value = linkRowId;
            _upsertElement.Parameters["$u"].Value = rec.UniqueId!;
            _upsertElement.Parameters["$eid"].Value = rec.ElementId ?? 0L;
            _upsertElement.Parameters["$isType"].Value = rec.IsType ? 1 : 0;
            _upsertElement.Parameters["$cat"].Value = rec.Category ?? string.Empty;
            _upsertElement.Parameters["$cid"].Value = rec.CategoryId ?? 0L;
            _upsertElement.Parameters["$fam"].Value = (object?)rec.FamilyName ?? DBNull.Value;
            _upsertElement.Parameters["$tn"].Value = (object?)rec.TypeName ?? DBNull.Value;

            if (rec.IsType)
            {
                _upsertElement.Parameters["$typeRowId"].Value = DBNull.Value;
                _upsertElement.Parameters["$levelRowId"].Value = DBNull.Value;
                _upsertElement.Parameters["$ws"].Value = DBNull.Value;
            }
            else
            {
                if (!string.IsNullOrEmpty(rec.TypeUniqueId))
                {
                    if (typeKeyToRowId.TryGetValue((linkRowId, rec.TypeUniqueId!), out long tr))
                        _upsertElement.Parameters["$typeRowId"].Value = tr;
                    else { _upsertElement.Parameters["$typeRowId"].Value = DBNull.Value; deferType = true; }
                }
                else _upsertElement.Parameters["$typeRowId"].Value = DBNull.Value;

                if (!string.IsNullOrEmpty(rec.LevelUniqueId))
                {
                    if (levelKeyToRowId.TryGetValue((linkRowId, rec.LevelUniqueId!), out long lr))
                        _upsertElement.Parameters["$levelRowId"].Value = lr;
                    else { _upsertElement.Parameters["$levelRowId"].Value = DBNull.Value; deferLevel = true; }
                }
                else _upsertElement.Parameters["$levelRowId"].Value = DBNull.Value;

                _upsertElement.Parameters["$ws"].Value = (object?)rec.WorksetName ?? DBNull.Value;
            }

            long rowId = Convert.ToInt64(_upsertElement.ExecuteScalar(), CultureInfo.InvariantCulture);
            if (_markElementSeen != null)
            {
                _markElementSeen.Parameters["$lid"].Value = linkRowId;
                _markElementSeen.Parameters["$u"].Value = rec.UniqueId!;
                _markElementSeen.ExecuteNonQuery();
            }
            return rowId;
        }

        public void UpsertParamDef(ModelDbDumpRecord rec)
        {
            _upsertParamDef.Parameters["$pid"].Value = rec.ParamId!.Value;
            _upsertParamDef.Parameters["$n"].Value = rec.Name ?? string.Empty;
            _upsertParamDef.Parameters["$g"].Value = (object?)rec.Guid ?? DBNull.Value;
            _upsertParamDef.Parameters["$bip"].Value = (object?)rec.BuiltInParam ?? DBNull.Value;
            _upsertParamDef.Parameters["$st"].Value = rec.StorageType ?? "String";
            _upsertParamDef.Parameters["$sp"].Value = (object?)rec.SpecTypeId ?? DBNull.Value;
            _upsertParamDef.Parameters["$ut"].Value = (object?)rec.UnitTypeId ?? DBNull.Value;
            _upsertParamDef.Parameters["$us"].Value = (object?)rec.UnitSymbol ?? DBNull.Value;
            _upsertParamDef.ExecuteNonQuery();

            if (_markParamDefSeen != null)
            {
                _markParamDefSeen.Parameters["$pid"].Value = rec.ParamId.Value;
                _markParamDefSeen.ExecuteNonQuery();
            }
        }

        public void UpsertParam(long elementRowId, ModelDbDumpRecord rec)
        {
            _upsertParam.Parameters["$erid"].Value = elementRowId;
            _upsertParam.Parameters["$pid"].Value = rec.ParamId!.Value;
            _upsertParam.Parameters["$vt"].Value = (object?)rec.ValueText ?? DBNull.Value;
            _upsertParam.Parameters["$vn"].Value = rec.ValueNum.HasValue ? (object)rec.ValueNum.Value : DBNull.Value;
            _upsertParam.Parameters["$ve"].Value = rec.ValueElementId.HasValue ? (object)rec.ValueElementId.Value : DBNull.Value;
            _upsertParam.Parameters["$ro"].Value = rec.IsReadOnly ? 1 : 0;
            _upsertParam.ExecuteNonQuery();
        }

        public void UpsertSheet(long elementRowId, ModelDbDumpRecord rec)
        {
            _upsertSheet.Parameters["$erid"].Value = elementRowId;
            _upsertSheet.Parameters["$snum"].Value = rec.SheetNumber ?? string.Empty;
            _upsertSheet.Parameters["$snam"].Value = rec.SheetName ?? rec.Name ?? string.Empty;
            _upsertSheet.Parameters["$ph"].Value = rec.IsPlaceholder ? 1 : 0;
            _upsertSheet.Parameters["$tbtid"].Value = (object?)rec.TitleBlockTypeId ?? DBNull.Value;
            _upsertSheet.Parameters["$shw"].Value = (object?)rec.SheetWidthMm ?? DBNull.Value;
            _upsertSheet.Parameters["$shh"].Value = (object?)rec.SheetHeightMm ?? DBNull.Value;
            _upsertSheet.ExecuteNonQuery();
        }

        public void UpsertGeometry(long elementRowId, ModelDbDumpRecord rec)
        {
            _upsertGeo.Parameters["$erid"].Value = elementRowId;
            _upsertGeo.Parameters["$gk"].Value = (object?)rec.LocKind ?? DBNull.Value;
            _upsertGeo.Parameters["$lx"].Value = rec.LocX.HasValue ? (object)rec.LocX.Value : DBNull.Value;
            _upsertGeo.Parameters["$ly"].Value = rec.LocY.HasValue ? (object)rec.LocY.Value : DBNull.Value;
            _upsertGeo.Parameters["$lz"].Value = rec.LocZ.HasValue ? (object)rec.LocZ.Value : DBNull.Value;
            _upsertGeo.Parameters["$ex"].Value = rec.EndX.HasValue ? (object)rec.EndX.Value : DBNull.Value;
            _upsertGeo.Parameters["$ey"].Value = rec.EndY.HasValue ? (object)rec.EndY.Value : DBNull.Value;
            _upsertGeo.Parameters["$ez"].Value = rec.EndZ.HasValue ? (object)rec.EndZ.Value : DBNull.Value;
            _upsertGeo.Parameters["$rot"].Value = rec.RotationDeg.HasValue ? (object)rec.RotationDeg.Value : DBNull.Value;
            _upsertGeo.Parameters["$mnx"].Value = rec.MinX.HasValue ? (object)rec.MinX.Value : DBNull.Value;
            _upsertGeo.Parameters["$mny"].Value = rec.MinY.HasValue ? (object)rec.MinY.Value : DBNull.Value;
            _upsertGeo.Parameters["$mnz"].Value = rec.MinZ.HasValue ? (object)rec.MinZ.Value : DBNull.Value;
            _upsertGeo.Parameters["$mxx"].Value = rec.MaxX.HasValue ? (object)rec.MaxX.Value : DBNull.Value;
            _upsertGeo.Parameters["$mxy"].Value = rec.MaxY.HasValue ? (object)rec.MaxY.Value : DBNull.Value;
            _upsertGeo.Parameters["$mxz"].Value = rec.MaxZ.HasValue ? (object)rec.MaxZ.Value : DBNull.Value;
            _upsertGeo.ExecuteNonQuery();
        }

        public void UpsertSpatial(long elementRowId, ModelDbDumpRecord rec)
        {
            _upsertSpatial.Parameters["$erid"].Value = elementRowId;
            _upsertSpatial.Parameters["$spk"].Value = rec.SpatialKind ?? "room";
            _upsertSpatial.Parameters["$spn"].Value = (object?)rec.SpatialNumber ?? DBNull.Value;
            _upsertSpatial.Parameters["$n"].Value = (object?)rec.Name ?? DBNull.Value;
            _upsertSpatial.Parameters["$area"].Value = rec.AreaM2.HasValue ? (object)rec.AreaM2.Value : DBNull.Value;
            _upsertSpatial.Parameters["$vol"].Value = rec.VolumeM3.HasValue ? (object)rec.VolumeM3.Value : DBNull.Value;
            _upsertSpatial.Parameters["$pl"].Value = rec.IsPlaced ? 1 : 0;
            _upsertSpatial.Parameters["$enc"].Value = rec.IsEnclosed ? 1 : 0;
            _upsertSpatial.ExecuteNonQuery();
        }

        private static SqliteCommand Prep(SqliteConnection conn, SqliteTransaction tx, string sql, params (string Name, SqliteType Type)[] parameters)
        {
            var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            foreach (var (name, type) in parameters) cmd.Parameters.Add(name, type);
            cmd.Prepare();
            return cmd;
        }

        public void Dispose()
        {
            _upsertLink.Dispose();
            _markLinkSeen?.Dispose();
            _upsertLevel.Dispose();
            _markLevelSeen?.Dispose();
            _upsertLookup.Dispose();
            _upsertElement.Dispose();
            _markElementSeen?.Dispose();
            _upsertParamDef.Dispose();
            _markParamDefSeen?.Dispose();
            _upsertParam.Dispose();
            _upsertSheet.Dispose();
            _upsertGeo.Dispose();
            _upsertSpatial.Dispose();
        }
    }
}
