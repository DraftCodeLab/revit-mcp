using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using RevitMCP.Cli.Database;
using RevitMCP.Shared.Commands;
using Xunit;

namespace RevitMCP.Tests
{
    public class ModelDbStage5Tests : IDisposable
    {
        private readonly string _tempRoot;

        public ModelDbStage5Tests()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "RevitMCP_Stage5Tests_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_tempRoot);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
            }
            catch { }
        }

        private string WriteDumpFile(IEnumerable<ModelDbDumpRecord> records)
        {
            string path = Path.Combine(_tempRoot, $"dump_{Guid.NewGuid():N}.ndjson");
            var opts = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
            using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
            foreach (var rec in records)
            {
                writer.WriteLine(JsonSerializer.Serialize(rec, opts));
            }
            return path;
        }

        private SyncDbPluginResult CreatePluginResult(
            string docKey,
            string dumpPath,
            bool includeViews = false,
            bool includeGeometry = false,
            bool includeRelations = false,
            bool includeWarnings = false)
        {
            return new SyncDbPluginResult
            {
                Success = true,
                DocKey = docKey,
                DocTitle = "Stage5Model",
                DocPath = @"C:\Projects\Stage5Model.rvt",
                RevitVersion = "2025",
                IsWorkshared = true,
                WorksharingRole = "local",
                DumpFilePath = dumpPath,
                IncludeParams = true,
                IncludeViews = includeViews,
                IncludeGeometry = includeGeometry,
                IncludeRelations = includeRelations,
                IncludeWarnings = includeWarnings,
                ExportDurationMs = 15
            };
        }

        [Fact]
        public void Stage5A_ViewsSheetsViewportsScheduleInstancesAndVSheetViews()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));

            string dump = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "lvl-1", ElementId = 10, Name = "Этаж 01", ElevMm = 0 },

                // FloorPlan emitted BEFORE its ViewTemplate to verify deferred FK resolution
                new ModelDbDumpRecord { Kind = "el", UniqueId = "vw-plan-1", ElementId = 101, Category = "Виды", CategoryId = -2000279, TypeName = "План этажа" },
                new ModelDbDumpRecord { Kind = "vw", UniqueId = "vw-plan-1", Name = "АР_План этажа 01", ViewType = "FloorPlan", Scale = 100, IsTemplate = false, TemplateUniqueId = "vw-tpl-ar", LevelUniqueId = "lvl-1", Discipline = "Architectural" },

                // Unplaced Section without template
                new ModelDbDumpRecord { Kind = "el", UniqueId = "vw-sec-1", ElementId = 102, Category = "Виды", CategoryId = -2000279, TypeName = "Разрез" },
                new ModelDbDumpRecord { Kind = "vw", UniqueId = "vw-sec-1", Name = "Рабочий разрез 1", ViewType = "Section", Scale = 50, IsTemplate = false, Discipline = "Architectural" },

                // ViewTemplate
                new ModelDbDumpRecord { Kind = "el", UniqueId = "vw-tpl-ar", ElementId = 103, Category = "Виды", CategoryId = -2000279, TypeName = "План этажа" },
                new ModelDbDumpRecord { Kind = "vw", UniqueId = "vw-tpl-ar", Name = "Шаблон_АР_План", ViewType = "FloorPlan", Scale = 100, IsTemplate = true, Discipline = "Architectural" },

                // Schedule
                new ModelDbDumpRecord { Kind = "el", UniqueId = "vw-sched-1", ElementId = 104, Category = "Спецификации", CategoryId = -2000573, TypeName = "Спецификация" },
                new ModelDbDumpRecord { Kind = "vw", UniqueId = "vw-sched-1", Name = "Ведомость дверей", ViewType = "Schedule", IsTemplate = false },

                // Sheet + parameter on Sheet
                new ModelDbDumpRecord { Kind = "el", UniqueId = "sh-1", ElementId = 201, Category = "Листы", CategoryId = -2003100 },
                new ModelDbDumpRecord { Kind = "pdef", ParamId = -1007401, Name = "Номер листа", BuiltInParam = "SHEET_NUMBER", StorageType = "String" },
                new ModelDbDumpRecord { Kind = "p", ParamId = -1007401, ValueText = "АР-01" },
                new ModelDbDumpRecord { Kind = "sh", UniqueId = "sh-1", SheetNumber = "АР-01", SheetName = "План этажа 01", IsPlaceholder = false },

                // Placeholder Sheet
                new ModelDbDumpRecord { Kind = "el", UniqueId = "sh-ph", ElementId = 202, Category = "Листы", CategoryId = -2003100 },
                new ModelDbDumpRecord { Kind = "sh", UniqueId = "sh-ph", SheetNumber = "АР-99", SheetName = "Резерв", IsPlaceholder = true },

                // Viewport linking vw-plan-1 to sh-1
                new ModelDbDumpRecord { Kind = "el", UniqueId = "vp-1", ElementId = 301, Category = "Видовые экраны", CategoryId = -2000510 },
                new ModelDbDumpRecord { Kind = "vp", UniqueId = "vp-1", SheetUniqueId = "sh-1", ViewUniqueId = "vw-plan-1", DetailNumber = "1" },

                // ScheduleSheetInstance linking vw-sched-1 to sh-1
                new ModelDbDumpRecord { Kind = "el", UniqueId = "sci-1", ElementId = 401, Category = "Графика спецификаций", CategoryId = -2000570 },
                new ModelDbDumpRecord { Kind = "sci", UniqueId = "sci-1", SheetUniqueId = "sh-1", ScheduleUniqueId = "vw-sched-1" }
            });

            SyncDbResult sync = store.ImportDump(CreatePluginResult("doc-5a", dump, includeViews: true));
            Assert.True(sync.Success, sync.ErrorMessage);
            Assert.True(sync.IncludeViews);
            Assert.Equal(4, sync.ViewCount);
            Assert.Equal(2, sync.SheetCount);
            Assert.Equal(1, sync.ViewportCount);
            Assert.Equal(1, sync.ScheduleInstanceCount);

            // Query placed view via v_sheet_views
            QuerySqlResult placed = store.QuerySql(new QuerySqlRequest
            {
                DocKey = "doc-5a",
                Sql = "SELECT view_name, template_name, level_name, sheet_number, detail_number FROM v_sheet_views WHERE sheet_number IS NOT NULL;"
            });
            Assert.True(placed.Success, placed.ErrorMessage);
            Assert.Equal(1, placed.RowCount);
            Assert.Equal("АР_План этажа 01", placed.Rows[0][0]);
            Assert.Equal("Шаблон_АР_План", placed.Rows[0][1]);
            Assert.Equal("Этаж 01", placed.Rows[0][2]);
            Assert.Equal("АР-01", placed.Rows[0][3]);
            Assert.Equal("1", placed.Rows[0][4]);

            // Query unplaced non-template non-schedule views without template
            QuerySqlResult unplaced = store.QuerySql(new QuerySqlRequest
            {
                DocKey = "doc-5a",
                Sql = "SELECT view_name, view_type FROM v_sheet_views WHERE is_template = 0 AND view_type <> 'Schedule' AND sheet_number IS NULL AND template_row_id IS NULL;"
            });
            Assert.True(unplaced.Success, unplaced.ErrorMessage);
            Assert.Equal(1, unplaced.RowCount);
            Assert.Equal("Рабочий разрез 1", unplaced.Rows[0][0]);

            // Query schedule_instances joined with sheets & views
            QuerySqlResult scheds = store.QuerySql(new QuerySqlRequest
            {
                DocKey = "doc-5a",
                Sql = @"
                    SELECT s.sheet_number, v.name
                    FROM schedule_instances si
                    JOIN sheets s ON s.element_row_id = si.sheet_row_id
                    JOIN views v  ON v.element_row_id = si.schedule_row_id;"
            });
            Assert.True(scheds.Success, scheds.ErrorMessage);
            Assert.Equal(1, scheds.RowCount);
            Assert.Equal("АР-01", scheds.Rows[0][0]);
            Assert.Equal("Ведомость дверей", scheds.Rows[0][1]);
        }

        [Fact]
        public void Stage5B_GeometryLevelAssignmentAndSpatialElementsAudit()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));

            string dump = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "lvl-1", ElementId = 10, Name = "Этаж 01", ElevMm = 0 },
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "lvl-2", ElementId = 11, Name = "Этаж 02", ElevMm = 3300 },
                new ModelDbDumpRecord { Kind = "pdef", ParamId = 50001, Name = "ADSK_Этаж", StorageType = "String" },

                // Beam with missing LevelId physically sitting at Z = 3300..3800 (Этаж 02)
                new ModelDbDumpRecord { Kind = "el", UniqueId = "beam-1", ElementId = 501, Category = "Каркас несущий", CategoryId = -2001320 },
                new ModelDbDumpRecord { Kind = "p", ParamId = 50001, ValueText = "" },
                new ModelDbDumpRecord
                {
                    Kind = "geo",
                    LocKind = "line",
                    LocX = 0, LocY = 0, LocZ = 3800,
                    EndX = 6000, EndY = 0, EndZ = 3800,
                    MinX = 0, MinY = -200, MinZ = 3300,
                    MaxX = 6000, MaxY = 200, MaxZ = 3800
                },

                // Column placed on Level 1 physically sitting at Z = 0..3300 (Этаж 01)
                new ModelDbDumpRecord { Kind = "el", UniqueId = "col-1", ElementId = 502, Category = "Несущие колонны", CategoryId = -2001330, LevelUniqueId = "lvl-1" },
                new ModelDbDumpRecord { Kind = "p", ParamId = 50001, ValueText = "" },
                new ModelDbDumpRecord
                {
                    Kind = "geo",
                    LocKind = "point",
                    LocX = 1000, LocY = 2000, LocZ = 0,
                    RotationDeg = 90,
                    MinX = 800, MinY = 1800, MinZ = 0,
                    MaxX = 1200, MaxY = 2200, MaxZ = 3300
                },

                // Placed & enclosed Room
                new ModelDbDumpRecord { Kind = "el", UniqueId = "rm-1", ElementId = 601, Category = "Помещения", CategoryId = -2000160, LevelUniqueId = "lvl-1" },
                new ModelDbDumpRecord { Kind = "sp", SpatialKind = "room", SpatialNumber = "101", Name = "Офис", AreaM2 = 24.5, VolumeM3 = 73.5, IsPlaced = true, IsEnclosed = true },

                // Unplaced Room
                new ModelDbDumpRecord { Kind = "el", UniqueId = "rm-2", ElementId = 602, Category = "Помещения", CategoryId = -2000160 },
                new ModelDbDumpRecord { Kind = "sp", SpatialKind = "room", SpatialNumber = "102", Name = "Удаленное", AreaM2 = 0, VolumeM3 = 0, IsPlaced = false, IsEnclosed = false },

                // Placed but unenclosed Room
                new ModelDbDumpRecord { Kind = "el", UniqueId = "rm-3", ElementId = 603, Category = "Помещения", CategoryId = -2000160, LevelUniqueId = "lvl-1" },
                new ModelDbDumpRecord { Kind = "sp", SpatialKind = "room", SpatialNumber = "103", Name = "Незамкнутое", AreaM2 = 0, VolumeM3 = 0, IsPlaced = true, IsEnclosed = false }
            });

            SyncDbResult sync = store.ImportDump(CreatePluginResult("doc-5b", dump, includeGeometry: true));
            Assert.True(sync.Success, sync.ErrorMessage);
            Assert.True(sync.IncludeGeometry);
            Assert.Equal(2, sync.GeometryCount);
            Assert.Equal(3, sync.SpatialElementCount);

            // Real-world scenario: assign ADSK_Этаж by geometry.min_z_mm via stage_sql
            StageSqlResult staged = store.StageSql(new StageSqlRequest
            {
                DocKey = "doc-5b",
                Sql = @"
                    INSERT INTO staged_param_updates (target_unique_id, param_id, new_value_text)
                    SELECT
                        vp.owner_unique_id,
                        vp.param_id,
                        (SELECT l.name FROM model.levels l WHERE l.link_row_id = 0 AND l.elev_mm <= g.min_z_mm + 100 ORDER BY l.elev_mm DESC LIMIT 1)
                    FROM model.v_element_params vp
                    JOIN model.geometry g ON g.element_row_id = vp.element_row_id
                    WHERE vp.param_name = 'ADSK_Этаж';"
            });
            Assert.True(staged.Success, staged.ErrorMessage);
            Assert.Equal(2, staged.AffectedRows);

            QuerySqlResult diff = store.QuerySql(new QuerySqlRequest
            {
                DocKey = "doc-5b",
                Sql = "SELECT target_unique_id, new_value_text FROM v_staged_diff ORDER BY target_unique_id;"
            });
            Assert.True(diff.Success, diff.ErrorMessage);
            Assert.Equal(2, diff.RowCount);
            Assert.Equal("beam-1", diff.Rows[0][0]);
            Assert.Equal("Этаж 02", diff.Rows[0][1]);
            Assert.Equal("col-1", diff.Rows[1][0]);
            Assert.Equal("Этаж 01", diff.Rows[1][1]);

            // Audit problematic rooms
            QuerySqlResult badRooms = store.QuerySql(new QuerySqlRequest
            {
                DocKey = "doc-5b",
                Sql = "SELECT number, is_placed, is_enclosed FROM spatial_elements WHERE kind = 'room' AND (is_placed = 0 OR is_enclosed = 0) ORDER BY number;"
            });
            Assert.True(badRooms.Success, badRooms.ErrorMessage);
            Assert.Equal(2, badRooms.RowCount);
            Assert.Equal("102", badRooms.Rows[0][0]);
            Assert.Equal("103", badRooms.Rows[1][0]);
        }

        [Fact]
        public void Stage5C_ElementRelationsAndResyncCleanup()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));

            string dump = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "el", UniqueId = "wall-1", ElementId = 100, Category = "Стены", CategoryId = -2000011 },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "rm-from", ElementId = 101, Category = "Помещения", CategoryId = -2000160 },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "rm-to", ElementId = 102, Category = "Помещения", CategoryId = -2000160 },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "grp-1", ElementId = 103, Category = "Группы модели", CategoryId = -2000095 },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "asm-1", ElementId = 104, Category = "Сборки", CategoryId = -2000267 },

                // Door hosted in wall-1, connecting rm-from -> rm-to, in grp-1 & asm-1
                new ModelDbDumpRecord { Kind = "el", UniqueId = "door-1", ElementId = 200, Category = "Двери", CategoryId = -2000023 },
                new ModelDbDumpRecord
                {
                    Kind = "rel",
                    HostUniqueId = "wall-1",
                    GroupUniqueId = "grp-1",
                    AssemblyUniqueId = "asm-1",
                    FromRoomUniqueId = "rm-from",
                    ToRoomUniqueId = "rm-to"
                },

                // Nested handle whose SuperComponent is door-1
                new ModelDbDumpRecord { Kind = "el", UniqueId = "handle-1", ElementId = 201, Category = "Обобщенные модели", CategoryId = -2000151 },
                new ModelDbDumpRecord { Kind = "rel", SuperComponentUniqueId = "door-1", RoomUniqueId = "rm-to" },

                // Element referencing an out-of-scope host -> all FKs null -> skipped cleanly
                new ModelDbDumpRecord { Kind = "el", UniqueId = "orphan-1", ElementId = 202, Category = "Окна", CategoryId = -2000014 },
                new ModelDbDumpRecord { Kind = "rel", HostUniqueId = "missing-wall-uid" }
            });

            SyncDbResult sync = store.ImportDump(CreatePluginResult("doc-5c", dump, includeRelations: true));
            Assert.True(sync.Success, sync.ErrorMessage);
            Assert.True(sync.IncludeRelations);
            Assert.Equal(2, sync.RelationCount);

            QuerySqlResult doorRel = store.QuerySql(new QuerySqlRequest
            {
                DocKey = "doc-5c",
                Sql = @"
                    SELECT e.unique_id, h.unique_id, g.unique_id, a.unique_id, fr.unique_id, tr.unique_id
                    FROM element_relations r
                    JOIN elements e ON e.row_id = r.element_row_id
                    LEFT JOIN elements h  ON h.row_id  = r.host_row_id
                    LEFT JOIN elements g  ON g.row_id  = r.group_row_id
                    LEFT JOIN elements a  ON a.row_id  = r.assembly_row_id
                    LEFT JOIN elements fr ON fr.row_id = r.from_room_row_id
                    LEFT JOIN elements tr ON tr.row_id = r.to_room_row_id
                    WHERE e.unique_id = 'door-1';"
            });
            Assert.True(doorRel.Success, doorRel.ErrorMessage);
            Assert.Equal(1, doorRel.RowCount);
            Assert.Equal("wall-1", doorRel.Rows[0][1]);
            Assert.Equal("grp-1", doorRel.Rows[0][2]);
            Assert.Equal("asm-1", doorRel.Rows[0][3]);
            Assert.Equal("rm-from", doorRel.Rows[0][4]);
            Assert.Equal("rm-to", doorRel.Rows[0][5]);

            // Re-sync without Stage 5 flags clears extension tables cleanly
            string dumpClean = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "el", UniqueId = "wall-1", ElementId = 100, Category = "Стены", CategoryId = -2000011 }
            });
            SyncDbResult resync = store.ImportDump(CreatePluginResult("doc-5c", dumpClean));
            Assert.True(resync.Success, resync.ErrorMessage);
            Assert.Equal(0, resync.RelationCount);

            QuerySqlResult afterClean = store.QuerySql(new QuerySqlRequest
            {
                DocKey = "doc-5c",
                Sql = "SELECT COUNT(*) FROM element_relations;"
            });
            Assert.True(afterClean.Success, afterClean.ErrorMessage);
            Assert.Equal(0L, Convert.ToInt64(afterClean.Rows[0][0]));
        }

        [Fact]
        public void ModelWarnings_ImportViewJoinAndResyncClean()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));

            string dump = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "lvl", UniqueId = "lvl-1", ElementId = 10, Name = "Этаж 01", ElevMm = 0 },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "wall-1", ElementId = 100, Category = "Стены", CategoryId = -2000011, FamilyName = "Базовая стена", TypeName = "Кирпич 250", LevelUniqueId = "lvl-1" },
                new ModelDbDumpRecord { Kind = "el", UniqueId = "wall-2", ElementId = 101, Category = "Стены", CategoryId = -2000011, FamilyName = "Базовая стена", TypeName = "Кирпич 250", LevelUniqueId = "lvl-1" },
                new ModelDbDumpRecord
                {
                    Kind = "warn",
                    WarningId = 1,
                    WarningDefinitionId = "11111111-2222-3333-4444-555555555555",
                    WarningSeverity = "Warning",
                    WarningDescription = "Выделенные стены перекрываются.",
                    WarningFailingElementIds = new System.Collections.Generic.List<long> { 100, 101 },
                    WarningAdditionalElementIds = new System.Collections.Generic.List<long> { 999 } // outside synced categories
                },
                new ModelDbDumpRecord
                {
                    Kind = "warn",
                    WarningId = 2,
                    WarningDefinitionId = "11111111-2222-3333-4444-555555555555",
                    WarningSeverity = "Warning",
                    WarningDescription = "Выделенные стены перекрываются.",
                    WarningFailingElementIds = new System.Collections.Generic.List<long> { 100 }
                }
            });

            SyncDbResult sync = store.ImportDump(CreatePluginResult("doc-warn", dump, includeWarnings: true));
            Assert.True(sync.Success, sync.ErrorMessage);
            Assert.True(sync.IncludeWarnings);
            Assert.Equal(2, sync.WarningCount);
            Assert.Equal("local", sync.WorksharingRole);

            // Group by definition_id
            QuerySqlResult grouped = store.QuerySql(new QuerySqlRequest
            {
                DocKey = "doc-warn",
                Sql = "SELECT definition_id, COUNT(*), SUM(element_count) FROM warnings GROUP BY definition_id;"
            });
            Assert.True(grouped.Success, grouped.ErrorMessage);
            Assert.Equal(1, grouped.RowCount);
            Assert.Equal("11111111-2222-3333-4444-555555555555", grouped.Rows[0][0]);
            Assert.Equal(2L, Convert.ToInt64(grouped.Rows[0][1]));
            Assert.Equal(4L, Convert.ToInt64(grouped.Rows[0][2])); // 3 + 1

            // v_warnings resolves synced elements and keeps out-of-scope element_id with NULL unique_id
            QuerySqlResult viewRows = store.QuerySql(new QuerySqlRequest
            {
                DocKey = "doc-warn",
                Sql = "SELECT role, element_id, unique_id, category, level_name FROM v_warnings WHERE warning_id = 1 ORDER BY element_id;"
            });
            Assert.True(viewRows.Success, viewRows.ErrorMessage);
            Assert.Equal(3, viewRows.RowCount);
            Assert.Equal("failing", viewRows.Rows[0][0]);
            Assert.Equal(100L, Convert.ToInt64(viewRows.Rows[0][1]));
            Assert.Equal("wall-1", viewRows.Rows[0][2]);
            Assert.Equal("Стены", viewRows.Rows[0][3]);
            Assert.Equal("Этаж 01", viewRows.Rows[0][4]);
            Assert.Equal("additional", viewRows.Rows[2][0]);
            Assert.Equal(999L, Convert.ToInt64(viewRows.Rows[2][1]));
            Assert.Null(viewRows.Rows[2][2]);

            // Re-sync without includeWarnings clears warnings cleanly
            string dumpClean = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "el", UniqueId = "wall-1", ElementId = 100, Category = "Стены", CategoryId = -2000011 }
            });
            SyncDbResult resync = store.ImportDump(CreatePluginResult("doc-warn", dumpClean));
            Assert.True(resync.Success, resync.ErrorMessage);
            Assert.Equal(0, resync.WarningCount);

            QuerySqlResult afterClean = store.QuerySql(new QuerySqlRequest
            {
                DocKey = "doc-warn",
                Sql = "SELECT COUNT(*) FROM warnings;"
            });
            Assert.True(afterClean.Success, afterClean.ErrorMessage);
            Assert.Equal(0L, Convert.ToInt64(afterClean.Rows[0][0]));
        }

        [Fact]
        public void AnnotationCatalogTables_AndSheetTitleBlockDimensions_ImportAndQuery()
        {
            var store = new ModelDbStore(Path.Combine(_tempRoot, "db"));

            string dump = WriteDumpFile(new[]
            {
                new ModelDbDumpRecord { Kind = "el", UniqueId = "sh-1", ElementId = 500, Category = "Листы", CategoryId = -2003100 },
                new ModelDbDumpRecord
                {
                    Kind = "sh",
                    UniqueId = "sh-1",
                    SheetNumber = "Т-01",
                    SheetName = "Тест",
                    TitleBlockTypeId = 1215909,
                    SheetWidthMm = 210.0,
                    SheetHeightMm = 297.0
                },
                new ModelDbDumpRecord { Kind = "at_tag", ElementId = 1001, FamilyName = "Марка стены", TypeName = "Марка", Category = "Марки стен", BuiltInCategoryName = "OST_WallTags", IsActive = true },
                new ModelDbDumpRecord { Kind = "at_dim", ElementId = 1002, FamilyName = "Линейный", TypeName = "ADSK_2.5", StyleType = "Linear" },
                new ModelDbDumpRecord { Kind = "at_txt", ElementId = 1003, TypeName = "ADSK_2.5", TextSizeMm = 2.5, FontName = "ISOCPEUR", IsBold = false, IsItalic = false, Background = "Transparent" },
                new ModelDbDumpRecord { Kind = "at_fr", ElementId = 1004, TypeName = "Сплошная серая", IsMasking = true, FgPatternName = "<Сплошная заливка>", FgColorRgb = "192,192,192" },
                new ModelDbDumpRecord { Kind = "at_sym", ElementId = 1005, FamilyName = "Узел", TypeName = "Тип 1", Category = "Типовые аннотации", BuiltInCategoryName = "OST_GenericAnnotation", IsActive = true },
                new ModelDbDumpRecord { Kind = "at_tb", ElementId = 1215909, FamilyName = "ADSK_ОсновнаяНадпись", TypeName = "А4К", IsActive = true },
                new ModelDbDumpRecord { Kind = "at_rev", ElementId = 17, RevisionSequence = 1, RevisionNumber = "1", RevisionDescription = "Выпуск 1", RevisionDate = "2026-12-24", RevisionIssued = false, RevisionIssuedTo = "", RevisionIssuedBy = "", RevisionVisibility = "CloudAndTagVisible" },
                new ModelDbDumpRecord { Kind = "at_vft", ElementId = 1008, FamilyName = "Разрез", TypeName = "Разрез здания", ViewFamilyName = "Section" }
            });

            SyncDbResult sync = store.ImportDump(CreatePluginResult("doc-cat", dump, includeViews: true));
            Assert.True(sync.Success, sync.ErrorMessage);

            var qTxt = store.QuerySql(new QuerySqlRequest { DocKey = "doc-cat", Sql = "SELECT type_id, text_size_mm, font_name FROM text_note_types;" });
            Assert.True(qTxt.Success, qTxt.ErrorMessage);
            Assert.Equal(1, qTxt.RowCount);
            Assert.Equal(1003L, Convert.ToInt64(qTxt.Rows[0][0]));
            Assert.Equal(2.5, Convert.ToDouble(qTxt.Rows[0][1]));

            var qTag = store.QuerySql(new QuerySqlRequest { DocKey = "doc-cat", Sql = "SELECT type_id FROM tag_types WHERE built_in_category = 'OST_WallTags';" });
            Assert.True(qTag.Success && qTag.RowCount == 1);

            var qFr = store.QuerySql(new QuerySqlRequest { DocKey = "doc-cat", Sql = "SELECT fg_color_rgb, is_masking FROM filled_region_types WHERE type_id = 1004;" });
            Assert.True(qFr.Success && qFr.RowCount == 1);
            Assert.Equal("192,192,192", qFr.Rows[0][0]);

            var qSh = store.QuerySql(new QuerySqlRequest { DocKey = "doc-cat", Sql = "SELECT title_block_type_id, width_mm, height_mm FROM sheets WHERE sheet_number = 'Т-01';" });
            Assert.True(qSh.Success && qSh.RowCount == 1);
            Assert.Equal(1215909L, Convert.ToInt64(qSh.Rows[0][0]));
            Assert.Equal(210.0, Convert.ToDouble(qSh.Rows[0][1]));
            Assert.Equal(297.0, Convert.ToDouble(qSh.Rows[0][2]));

            var qRev = store.QuerySql(new QuerySqlRequest { DocKey = "doc-cat", Sql = "SELECT revision_id FROM revisions WHERE issued = 0;" });
            Assert.True(qRev.Success && qRev.RowCount == 1);
            Assert.Equal(17L, Convert.ToInt64(qRev.Rows[0][0]));

            var qVft = store.QuerySql(new QuerySqlRequest { DocKey = "doc-cat", Sql = "SELECT type_id FROM view_family_types WHERE view_family = 'Section';" });
            Assert.True(qVft.Success && qVft.RowCount == 1);
        }
    }
}
