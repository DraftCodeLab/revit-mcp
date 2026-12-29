using System;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace RevitMCP.Cli.Database
{
    internal static class ModelDbSchema
    {
        public const int CurrentSchemaVersion = 5;

        public static void EnsureSchema(SqliteConnection conn)
        {
            ExecuteNonQuery(conn, null, "PRAGMA foreign_keys = ON;");
            ExecuteNonQuery(conn, null, "PRAGMA journal_mode = WAL;");
            ExecuteNonQuery(conn, null, "PRAGMA synchronous = NORMAL;");

            long schemaVersion = 0;
            using (var vCmd = conn.CreateCommand())
            {
                vCmd.CommandText = "PRAGMA user_version;";
                object? val = vCmd.ExecuteScalar();
                if (val != null && val != DBNull.Value)
                {
                    schemaVersion = Convert.ToInt64(val, CultureInfo.InvariantCulture);
                }
            }

            if (schemaVersion != CurrentSchemaVersion)
            {
                ExecuteNonQuery(conn, null, @"
                    PRAGMA foreign_keys = OFF;
                    DROP VIEW IF EXISTS v_warnings;
                    DROP VIEW IF EXISTS v_sheet_views;
                    DROP VIEW IF EXISTS v_element_params;
                    DROP VIEW IF EXISTS v_types;
                    DROP TABLE IF EXISTS warning_elements;
                    DROP TABLE IF EXISTS warnings;
                    DROP TABLE IF EXISTS tag_types;
                    DROP TABLE IF EXISTS dimension_types;
                    DROP TABLE IF EXISTS text_note_types;
                    DROP TABLE IF EXISTS filled_region_types;
                    DROP TABLE IF EXISTS annotation_symbol_types;
                    DROP TABLE IF EXISTS title_block_types;
                    DROP TABLE IF EXISTS revisions;
                    DROP TABLE IF EXISTS view_family_types;
                    DROP TABLE IF EXISTS schedule_instances;
                    DROP TABLE IF EXISTS viewports;
                    DROP TABLE IF EXISTS sheets;
                    DROP TABLE IF EXISTS views;
                    DROP TABLE IF EXISTS geometry;
                    DROP TABLE IF EXISTS spatial_elements;
                    DROP TABLE IF EXISTS element_relations;
                    DROP TABLE IF EXISTS parameters;
                    DROP TABLE IF EXISTS param_defs;
                    DROP TABLE IF EXISTS lookup_elements;
                    DROP TABLE IF EXISTS elements;
                    DROP TABLE IF EXISTS levels;
                    DROP TABLE IF EXISTS links;
                    PRAGMA foreign_keys = ON;
                ");
            }

            ExecuteNonQuery(conn, null, @"
                CREATE TABLE IF NOT EXISTS meta (
                    key   TEXT PRIMARY KEY,
                    value TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS links (
                    link_row_id INTEGER PRIMARY KEY AUTOINCREMENT,
                    unique_id   TEXT NOT NULL UNIQUE,
                    element_id  INTEGER NOT NULL,
                    name        TEXT NOT NULL,
                    doc_title   TEXT,
                    doc_path    TEXT,
                    is_loaded   INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS levels (
                    row_id      INTEGER PRIMARY KEY AUTOINCREMENT,
                    link_row_id INTEGER NOT NULL DEFAULT 0,
                    unique_id   TEXT NOT NULL,
                    element_id  INTEGER NOT NULL,
                    name        TEXT NOT NULL,
                    elev_mm     REAL NOT NULL,
                    UNIQUE(link_row_id, unique_id)
                );

                CREATE TABLE IF NOT EXISTS elements (
                    row_id        INTEGER PRIMARY KEY AUTOINCREMENT,
                    link_row_id   INTEGER NOT NULL DEFAULT 0,
                    unique_id     TEXT NOT NULL,
                    element_id    INTEGER NOT NULL,
                    is_type       INTEGER NOT NULL DEFAULT 0,
                    category      TEXT NOT NULL,
                    category_id   INTEGER NOT NULL,
                    family_name   TEXT,
                    type_name     TEXT,
                    type_row_id   INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    level_row_id  INTEGER REFERENCES levels(row_id)   ON DELETE SET NULL,
                    workset_name  TEXT,
                    UNIQUE(link_row_id, unique_id)
                );

                CREATE INDEX IF NOT EXISTS idx_elements_eid     ON elements(element_id);
                CREATE INDEX IF NOT EXISTS idx_elements_cat_lvl ON elements(is_type, category, level_row_id);
                CREATE INDEX IF NOT EXISTS idx_elements_type    ON elements(family_name, type_name);
                CREATE INDEX IF NOT EXISTS idx_elements_typerow ON elements(type_row_id);
                CREATE INDEX IF NOT EXISTS idx_elements_link    ON elements(link_row_id, is_type, category);

                CREATE VIEW IF NOT EXISTS v_types AS
                SELECT row_id, link_row_id, unique_id, element_id, category, category_id, family_name, type_name
                FROM elements
                WHERE is_type = 1;

                CREATE TABLE IF NOT EXISTS param_defs (
                    param_id       INTEGER PRIMARY KEY,
                    name           TEXT NOT NULL,
                    guid           TEXT,
                    built_in_param TEXT,
                    storage_type   TEXT NOT NULL,
                    spec_type_id   TEXT,
                    unit_type_id   TEXT,
                    unit_symbol    TEXT
                );

                CREATE INDEX IF NOT EXISTS idx_param_defs_name ON param_defs(name);
                CREATE INDEX IF NOT EXISTS idx_param_defs_guid ON param_defs(guid);

                CREATE TABLE IF NOT EXISTS lookup_elements (
                    unique_id  TEXT PRIMARY KEY,
                    element_id INTEGER NOT NULL,
                    kind       TEXT NOT NULL,
                    name       TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_lookup_kind_name ON lookup_elements(kind, name);

                CREATE TABLE IF NOT EXISTS parameters (
                    element_row_id   INTEGER NOT NULL REFERENCES elements(row_id) ON DELETE CASCADE,
                    param_id         INTEGER NOT NULL REFERENCES param_defs(param_id),
                    value_text       TEXT,
                    value_num        REAL,
                    value_element_id INTEGER,
                    is_readonly      INTEGER NOT NULL DEFAULT 0,
                    PRIMARY KEY (element_row_id, param_id)
                );

                CREATE INDEX IF NOT EXISTS idx_params_param ON parameters(param_id);

                CREATE VIEW IF NOT EXISTS v_element_params AS
                SELECT
                    e.row_id           AS element_row_id,
                    e.link_row_id      AS link_row_id,
                    e.unique_id        AS element_unique_id,
                    e.unique_id        AS owner_unique_id,
                    e.element_id       AS element_id,
                    e.category         AS category,
                    d.param_id         AS param_id,
                    d.name             AS param_name,
                    d.guid             AS param_guid,
                    d.storage_type     AS storage_type,
                    d.unit_symbol      AS unit_symbol,
                    p.value_text       AS value_text,
                    p.value_num        AS value_num,
                    p.value_element_id AS value_element_id,
                    p.is_readonly      AS is_readonly,
                    0                  AS is_type_param
                FROM elements e
                JOIN parameters p ON p.element_row_id = e.row_id
                JOIN param_defs d ON d.param_id = p.param_id
                WHERE e.is_type = 0
                UNION ALL
                SELECT
                    e.row_id           AS element_row_id,
                    e.link_row_id      AS link_row_id,
                    e.unique_id        AS element_unique_id,
                    t.unique_id        AS owner_unique_id,
                    e.element_id       AS element_id,
                    e.category         AS category,
                    d.param_id         AS param_id,
                    d.name             AS param_name,
                    d.guid             AS param_guid,
                    d.storage_type     AS storage_type,
                    d.unit_symbol      AS unit_symbol,
                    p.value_text       AS value_text,
                    p.value_num        AS value_num,
                    p.value_element_id AS value_element_id,
                    p.is_readonly      AS is_readonly,
                    1                  AS is_type_param
                FROM elements e
                JOIN elements t   ON t.row_id = e.type_row_id
                JOIN parameters p ON p.element_row_id = e.type_row_id
                JOIN param_defs d ON d.param_id = p.param_id
                WHERE e.is_type = 0 AND e.type_row_id IS NOT NULL;

                -- Stage 5A: Documentation (views, sheets, viewports, schedule_instances)
                CREATE TABLE IF NOT EXISTS views (
                    element_row_id  INTEGER PRIMARY KEY REFERENCES elements(row_id) ON DELETE CASCADE,
                    name            TEXT NOT NULL,
                    view_type       TEXT NOT NULL,
                    scale           INTEGER,
                    is_template     INTEGER NOT NULL DEFAULT 0,
                    template_row_id INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    level_row_id    INTEGER REFERENCES levels(row_id)   ON DELETE SET NULL,
                    discipline      TEXT
                );

                CREATE INDEX IF NOT EXISTS idx_views_type_tpl ON views(view_type, is_template);
                CREATE INDEX IF NOT EXISTS idx_views_template ON views(template_row_id);

                CREATE TABLE IF NOT EXISTS sheets (
                    element_row_id      INTEGER PRIMARY KEY REFERENCES elements(row_id) ON DELETE CASCADE,
                    sheet_number        TEXT NOT NULL,
                    sheet_name          TEXT NOT NULL,
                    is_placeholder      INTEGER NOT NULL DEFAULT 0,
                    title_block_type_id INTEGER,
                    width_mm            REAL,
                    height_mm           REAL
                );

                CREATE INDEX IF NOT EXISTS idx_sheets_number ON sheets(sheet_number);

                CREATE TABLE IF NOT EXISTS viewports (
                    element_row_id INTEGER PRIMARY KEY REFERENCES elements(row_id) ON DELETE CASCADE,
                    sheet_row_id   INTEGER NOT NULL REFERENCES elements(row_id) ON DELETE CASCADE,
                    view_row_id    INTEGER NOT NULL REFERENCES elements(row_id) ON DELETE CASCADE,
                    detail_number  TEXT
                );

                CREATE INDEX IF NOT EXISTS idx_viewports_sheet ON viewports(sheet_row_id);
                CREATE INDEX IF NOT EXISTS idx_viewports_view  ON viewports(view_row_id);

                CREATE TABLE IF NOT EXISTS schedule_instances (
                    element_row_id  INTEGER PRIMARY KEY REFERENCES elements(row_id) ON DELETE CASCADE,
                    sheet_row_id    INTEGER NOT NULL REFERENCES elements(row_id) ON DELETE CASCADE,
                    schedule_row_id INTEGER NOT NULL REFERENCES elements(row_id) ON DELETE CASCADE
                );

                CREATE INDEX IF NOT EXISTS idx_sched_inst_sheet    ON schedule_instances(sheet_row_id);
                CREATE INDEX IF NOT EXISTS idx_sched_inst_schedule ON schedule_instances(schedule_row_id);

                CREATE VIEW IF NOT EXISTS v_sheet_views AS
                SELECT
                    v.element_row_id   AS view_row_id,
                    ve.unique_id       AS view_unique_id,
                    ve.element_id      AS view_element_id,
                    v.name             AS view_name,
                    v.view_type        AS view_type,
                    v.scale            AS scale,
                    v.is_template      AS is_template,
                    v.template_row_id  AS template_row_id,
                    tv.name            AS template_name,
                    v.level_row_id     AS level_row_id,
                    lvl.name           AS level_name,
                    v.discipline       AS discipline,
                    vp.element_row_id  AS viewport_row_id,
                    vp.detail_number   AS detail_number,
                    sh.element_row_id  AS sheet_row_id,
                    se.unique_id       AS sheet_unique_id,
                    se.element_id      AS sheet_element_id,
                    sh.sheet_number    AS sheet_number,
                    sh.sheet_name      AS sheet_name,
                    sh.is_placeholder  AS sheet_is_placeholder
                FROM views v
                JOIN elements ve       ON ve.row_id = v.element_row_id
                LEFT JOIN views tv     ON tv.element_row_id = v.template_row_id
                LEFT JOIN levels lvl   ON lvl.row_id = v.level_row_id
                LEFT JOIN viewports vp ON vp.view_row_id = v.element_row_id
                LEFT JOIN sheets sh    ON sh.element_row_id = vp.sheet_row_id
                LEFT JOIN elements se  ON se.row_id = sh.element_row_id;

                -- Stage 5B: Spatial metadata (geometry & spatial_elements)
                CREATE TABLE IF NOT EXISTS geometry (
                    element_row_id INTEGER PRIMARY KEY REFERENCES elements(row_id) ON DELETE CASCADE,
                    loc_kind       TEXT,
                    loc_x_mm       REAL,
                    loc_y_mm       REAL,
                    loc_z_mm       REAL,
                    end_x_mm       REAL,
                    end_y_mm       REAL,
                    end_z_mm       REAL,
                    rotation_deg   REAL,
                    min_x_mm       REAL,
                    min_y_mm       REAL,
                    min_z_mm       REAL,
                    max_x_mm       REAL,
                    max_y_mm       REAL,
                    max_z_mm       REAL
                );

                CREATE INDEX IF NOT EXISTS idx_geometry_z ON geometry(min_z_mm, max_z_mm);

                CREATE TABLE IF NOT EXISTS spatial_elements (
                    element_row_id INTEGER PRIMARY KEY REFERENCES elements(row_id) ON DELETE CASCADE,
                    kind           TEXT NOT NULL,
                    number         TEXT,
                    name           TEXT,
                    area_m2        REAL,
                    volume_m3      REAL,
                    is_placed      INTEGER NOT NULL DEFAULT 0,
                    is_enclosed    INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX IF NOT EXISTS idx_spatial_kind_status ON spatial_elements(kind, is_placed, is_enclosed);

                -- Stage 5C: Element relations (host, nested family, group, assembly, rooms)
                CREATE TABLE IF NOT EXISTS element_relations (
                    element_row_id         INTEGER PRIMARY KEY REFERENCES elements(row_id) ON DELETE CASCADE,
                    host_row_id            INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    super_component_row_id INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    group_row_id           INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    assembly_row_id        INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    room_row_id            INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    from_room_row_id       INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    to_room_row_id         INTEGER REFERENCES elements(row_id) ON DELETE SET NULL
                );

                CREATE INDEX IF NOT EXISTS idx_rel_host      ON element_relations(host_row_id);
                CREATE INDEX IF NOT EXISTS idx_rel_super     ON element_relations(super_component_row_id);
                CREATE INDEX IF NOT EXISTS idx_rel_group     ON element_relations(group_row_id);
                CREATE INDEX IF NOT EXISTS idx_rel_assembly  ON element_relations(assembly_row_id);
                CREATE INDEX IF NOT EXISTS idx_rel_room      ON element_relations(room_row_id);
                CREATE INDEX IF NOT EXISTS idx_rel_from_room ON element_relations(from_room_row_id);
                CREATE INDEX IF NOT EXISTS idx_rel_to_room   ON element_relations(to_room_row_id);

                -- Model warnings (doc.GetWarnings())
                CREATE TABLE IF NOT EXISTS warnings (
                    warning_id    INTEGER PRIMARY KEY,
                    definition_id TEXT NOT NULL,
                    severity      TEXT NOT NULL,
                    description   TEXT NOT NULL,
                    element_count INTEGER NOT NULL DEFAULT 0
                );

                CREATE INDEX IF NOT EXISTS idx_warnings_def ON warnings(definition_id);

                CREATE TABLE IF NOT EXISTS warning_elements (
                    warning_id     INTEGER NOT NULL REFERENCES warnings(warning_id) ON DELETE CASCADE,
                    element_id     INTEGER NOT NULL,
                    element_row_id INTEGER REFERENCES elements(row_id) ON DELETE SET NULL,
                    role           TEXT NOT NULL DEFAULT 'failing',
                    PRIMARY KEY (warning_id, element_id, role)
                );

                CREATE INDEX IF NOT EXISTS idx_warning_elements_eid ON warning_elements(element_id);
                CREATE INDEX IF NOT EXISTS idx_warning_elements_row ON warning_elements(element_row_id);

                CREATE VIEW IF NOT EXISTS v_warnings AS
                SELECT
                    w.warning_id,
                    w.definition_id,
                    w.severity,
                    w.description,
                    w.element_count,
                    we.role,
                    we.element_id,
                    we.element_row_id,
                    e.unique_id,
                    e.category,
                    e.family_name,
                    e.type_name,
                    l.name AS level_name
                FROM warnings w
                LEFT JOIN warning_elements we ON we.warning_id = w.warning_id
                LEFT JOIN elements e ON e.row_id = we.element_row_id
                LEFT JOIN levels l ON l.row_id = e.level_row_id;

                -- Annotation & documentation catalog types (Schema v5)
                CREATE TABLE IF NOT EXISTS tag_types (
                    type_id           INTEGER PRIMARY KEY,
                    family_name       TEXT NOT NULL,
                    type_name         TEXT NOT NULL,
                    category          TEXT NOT NULL,
                    built_in_category TEXT,
                    is_active         INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX IF NOT EXISTS idx_tag_types_bic ON tag_types(built_in_category);
                CREATE INDEX IF NOT EXISTS idx_tag_types_cat ON tag_types(category);

                CREATE TABLE IF NOT EXISTS dimension_types (
                    type_id     INTEGER PRIMARY KEY,
                    family_name TEXT NOT NULL,
                    type_name   TEXT NOT NULL,
                    style_type  TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_dim_types_style ON dimension_types(style_type);

                CREATE TABLE IF NOT EXISTS text_note_types (
                    type_id      INTEGER PRIMARY KEY,
                    type_name    TEXT NOT NULL,
                    text_size_mm REAL,
                    font_name    TEXT,
                    is_bold      INTEGER NOT NULL DEFAULT 0,
                    is_italic    INTEGER NOT NULL DEFAULT 0,
                    background   TEXT
                );

                CREATE TABLE IF NOT EXISTS filled_region_types (
                    type_id         INTEGER PRIMARY KEY,
                    type_name       TEXT NOT NULL,
                    is_masking      INTEGER NOT NULL DEFAULT 0,
                    fg_pattern_name TEXT,
                    fg_color_rgb    TEXT,
                    bg_pattern_name TEXT,
                    bg_color_rgb    TEXT
                );

                CREATE TABLE IF NOT EXISTS annotation_symbol_types (
                    type_id           INTEGER PRIMARY KEY,
                    family_name       TEXT NOT NULL,
                    type_name         TEXT NOT NULL,
                    category          TEXT NOT NULL,
                    built_in_category TEXT,
                    is_active         INTEGER NOT NULL DEFAULT 0
                );
                CREATE INDEX IF NOT EXISTS idx_ann_sym_bic ON annotation_symbol_types(built_in_category);

                CREATE TABLE IF NOT EXISTS title_block_types (
                    type_id     INTEGER PRIMARY KEY,
                    family_name TEXT NOT NULL,
                    type_name   TEXT NOT NULL,
                    is_active   INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS revisions (
                    revision_id     INTEGER PRIMARY KEY,
                    sequence_number INTEGER NOT NULL,
                    revision_number TEXT NOT NULL,
                    description     TEXT NOT NULL,
                    revision_date   TEXT NOT NULL,
                    issued          INTEGER NOT NULL DEFAULT 0,
                    issued_to       TEXT NOT NULL,
                    issued_by       TEXT NOT NULL,
                    visibility      TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS view_family_types (
                    type_id     INTEGER PRIMARY KEY,
                    family_name TEXT NOT NULL,
                    type_name   TEXT NOT NULL,
                    view_family TEXT NOT NULL
                );
                CREATE INDEX IF NOT EXISTS idx_vft_family ON view_family_types(view_family);
            ");

            if (schemaVersion != CurrentSchemaVersion)
            {
                ExecuteNonQuery(conn, null, $"PRAGMA user_version = {CurrentSchemaVersion};");
            }
        }

        private static void ExecuteNonQuery(SqliteConnection conn, SqliteTransaction? tx, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        }
    }
}
