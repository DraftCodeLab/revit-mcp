using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using RevitMCP.Shared.Commands;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Cli.Database
{
    internal readonly struct ModelDbTableCounts
    {
        public int Levels { get; init; }
        public int Types { get; init; }
        public int Elements { get; init; }
        public int Lookups { get; init; }
        public int ParamDefs { get; init; }
        public int Parameters { get; init; }
        public int Links { get; init; }
        public int Views { get; init; }
        public int Sheets { get; init; }
        public int Viewports { get; init; }
        public int ScheduleInstances { get; init; }
        public int Geometries { get; init; }
        public int SpatialElements { get; init; }
        public int Relations { get; init; }
        public int Warnings { get; init; }
    }

    internal static class ModelDbMetaHelpers
    {
        public static readonly JsonSerializerOptions DumpJsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        public static readonly JsonSerializerOptions MetaJsonOptions = new()
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static IEnumerable<ModelDbDumpRecord> StreamRecords(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
            using var reader = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 65536);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                ModelDbDumpRecord? rec = JsonSerializer.Deserialize<ModelDbDumpRecord>(line, DumpJsonOptions);
                if (rec != null)
                {
                    yield return rec;
                }
            }
        }

        public static void ExecuteNonQuery(SqliteConnection conn, SqliteTransaction? tx, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }

        public static string? ReadMetaString(SqliteConnection conn, SqliteTransaction? tx, string key)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT value FROM meta WHERE key = $k;";
            cmd.Parameters.AddWithValue("$k", key);
            object? val = cmd.ExecuteScalar();
            return val == null || val == DBNull.Value ? null : Convert.ToString(val, CultureInfo.InvariantCulture);
        }

        public static long ReadMetaLong(SqliteConnection conn, SqliteTransaction? tx, string key)
        {
            string? raw = ReadMetaString(conn, tx, key);
            return long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out long val) ? val : 0L;
        }

        public static Dictionary<string, string> ReadAllMeta(SqliteConnection conn)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT key, value FROM meta;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                result[reader.GetString(0)] = reader.GetString(1);
            }
            return result;
        }

        public static void UpsertMeta(SqliteConnection conn, SqliteTransaction tx, string key, string value)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = @"
                INSERT INTO meta (key, value) VALUES ($k, $v)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$v", value);
            cmd.ExecuteNonQuery();
        }

        public static void WriteFreshnessMeta(SqliteConnection conn, SqliteTransaction tx, SyncDbPluginResult pluginResult)
        {
            if (!string.IsNullOrEmpty(pluginResult.DocVersionGuid))
                UpsertMeta(conn, tx, "doc_version_guid", pluginResult.DocVersionGuid!);
            if (pluginResult.DocNumberOfSaves.HasValue)
                UpsertMeta(conn, tx, "doc_number_of_saves", pluginResult.DocNumberOfSaves.Value.ToString(CultureInfo.InvariantCulture));
            UpsertMeta(conn, tx, "doc_is_modified", pluginResult.DocIsModified ? "1" : "0");
            if (!string.IsNullOrEmpty(pluginResult.PluginSessionId))
                UpsertMeta(conn, tx, "plugin_session_id", pluginResult.PluginSessionId!);
            UpsertMeta(conn, tx, "plugin_change_seq", pluginResult.PluginChangeSeq.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(pluginResult.ScopeHash))
                UpsertMeta(conn, tx, "scope_hash", pluginResult.ScopeHash!);
            if (!string.IsNullOrEmpty(pluginResult.UnitsHash))
                UpsertMeta(conn, tx, "units_hash", pluginResult.UnitsHash!);
        }

        public static ModelDbTableCounts ReadTableCounts(SqliteConnection conn)
        {
            return new ModelDbTableCounts
            {
                Levels = QueryScalarInt(conn, "SELECT COUNT(*) FROM levels;"),
                Types = QueryScalarInt(conn, "SELECT COUNT(*) FROM elements WHERE is_type = 1;"),
                Elements = QueryScalarInt(conn, "SELECT COUNT(*) FROM elements WHERE is_type = 0;"),
                Lookups = QueryScalarInt(conn, "SELECT COUNT(*) FROM lookup_elements;"),
                ParamDefs = QueryScalarInt(conn, "SELECT COUNT(*) FROM param_defs;"),
                Parameters = QueryScalarInt(conn, "SELECT COUNT(*) FROM parameters;"),
                Links = QueryScalarInt(conn, "SELECT COUNT(*) FROM links;"),
                Views = QueryScalarInt(conn, "SELECT COUNT(*) FROM views;"),
                Sheets = QueryScalarInt(conn, "SELECT COUNT(*) FROM sheets;"),
                Viewports = QueryScalarInt(conn, "SELECT COUNT(*) FROM viewports;"),
                ScheduleInstances = QueryScalarInt(conn, "SELECT COUNT(*) FROM schedule_instances;"),
                Geometries = QueryScalarInt(conn, "SELECT COUNT(*) FROM geometry;"),
                SpatialElements = QueryScalarInt(conn, "SELECT COUNT(*) FROM spatial_elements;"),
                Relations = QueryScalarInt(conn, "SELECT COUNT(*) FROM element_relations;"),
                Warnings = QueryScalarInt(conn, "SELECT COUNT(*) FROM warnings;")
            };
        }

        public static int QueryScalarInt(SqliteConnection conn, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            object? val = cmd.ExecuteScalar();
            return val != null && val != DBNull.Value ? Convert.ToInt32(val, CultureInfo.InvariantCulture) : 0;
        }

        public static long ResolveLinkRowId(string? linkUniqueId, Dictionary<string, long> linkUidToRowId)
        {
            if (string.IsNullOrEmpty(linkUniqueId)) return 0L;
            return linkUidToRowId.TryGetValue(linkUniqueId!, out long lid) ? lid : 0L;
        }

        public static bool TryResolveTargetElement(
            ModelDbDumpRecord rec,
            long? currentElementRowId,
            long currentElementLinkRowId,
            Dictionary<string, long> linkUidToRowId,
            Dictionary<(long LinkRowId, string UniqueId), long> elementKeyToRowId,
            out long targetRowId,
            out long targetLinkRowId)
        {
            if (!string.IsNullOrEmpty(rec.UniqueId))
            {
                targetLinkRowId = ResolveLinkRowId(rec.LinkUniqueId, linkUidToRowId);
                return elementKeyToRowId.TryGetValue((targetLinkRowId, rec.UniqueId!), out targetRowId);
            }

            if (currentElementRowId.HasValue)
            {
                targetRowId = currentElementRowId.Value;
                targetLinkRowId = currentElementLinkRowId;
                return true;
            }

            targetRowId = 0L;
            targetLinkRowId = 0L;
            return false;
        }

        public static object ResolveOptionalElementRowId(
            string? uniqueId,
            long linkRowId,
            Dictionary<(long LinkRowId, string UniqueId), long> elementKeyToRowId)
        {
            if (!string.IsNullOrEmpty(uniqueId) && elementKeyToRowId.TryGetValue((linkRowId, uniqueId!), out long rid))
            {
                return rid;
            }
            return DBNull.Value;
        }

        public static object ResolveOptionalLevelRowId(
            string? levelUniqueId,
            long linkRowId,
            Dictionary<(long LinkRowId, string UniqueId), long> levelKeyToRowId)
        {
            if (!string.IsNullOrEmpty(levelUniqueId) && levelKeyToRowId.TryGetValue((linkRowId, levelUniqueId!), out long rid))
            {
                return rid;
            }
            return DBNull.Value;
        }

        public static bool TryResolveHostElementRowId(
            string uniqueId,
            Dictionary<string, long> cache,
            SqliteCommand lookupCmd,
            SqliteParameter pUid,
            out long rowId)
        {
            if (cache.TryGetValue(uniqueId, out rowId)) return true;

            pUid.Value = uniqueId;
            object? scalar = lookupCmd.ExecuteScalar();
            if (scalar != null && scalar != DBNull.Value)
            {
                rowId = Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
                cache[uniqueId] = rowId;
                return true;
            }

            rowId = 0;
            return false;
        }

        public static object ResolveOptionalHostRowId(
            string? uniqueId,
            Dictionary<string, long> cache,
            SqliteCommand lookupCmd,
            SqliteParameter pUid)
        {
            if (string.IsNullOrEmpty(uniqueId)) return DBNull.Value;
            return TryResolveHostElementRowId(uniqueId!, cache, lookupCmd, pUid, out long rowId)
                ? (object)rowId
                : DBNull.Value;
        }

        public static string ToSqliteFileUri(string path, bool readOnly)
        {
            string fullPath = Path.GetFullPath(path).Replace('\\', '/');
            string encoded = Uri.EscapeDataString(fullPath)
                .Replace("%2F", "/")
                .Replace("%3A", ":");
            return readOnly ? $"file:/{encoded.TrimStart('/')}?mode=ro" : $"file:/{encoded.TrimStart('/')}";
        }

        public static string SanitizePathSegment(string raw)
        {
            var sb = new StringBuilder(raw.Length);
            foreach (char c in raw)
            {
                if (char.IsLetterOrDigit(c) || c == '-' || c == '_') sb.Append(c);
                else sb.Append('_');
            }
            return sb.Length > 0 ? sb.ToString() : "default";
        }

        public static void TryDeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log("ModelDbMetaHelpers", caughtEx);
            }
        }
    }
}
