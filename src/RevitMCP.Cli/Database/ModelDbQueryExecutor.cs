using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using RevitMCP.Shared.Commands;

namespace RevitMCP.Cli.Database
{
    internal static class ModelDbQueryExecutor
    {
        private const int QueryTimeoutSeconds = 15;

        private static readonly HashSet<string> AllowedLeadingKeywords = new(StringComparer.OrdinalIgnoreCase)
        {
            "SELECT",
            "WITH",
            "EXPLAIN"
        };

        private static readonly HashSet<string> ForbiddenSqlKeywords = new(StringComparer.OrdinalIgnoreCase)
        {
            "INSERT",
            "UPDATE",
            "DELETE",
            "REPLACE",
            "DROP",
            "ALTER",
            "CREATE",
            "ATTACH",
            "DETACH",
            "PRAGMA",
            "VACUUM",
            "REINDEX",
            "BEGIN",
            "COMMIT",
            "ROLLBACK",
            "SAVEPOINT",
            "RELEASE"
        };

        private static readonly Regex AllowedReadOnlyPragmaRegex = new Regex(
            @"^\s*PRAGMA\s+(?:[A-Za-z_][A-Za-z0-9_]*\.)?(?:table_info|table_xinfo)\s*\(\s*(?:[A-Za-z_][A-Za-z0-9_]*|'[^';=]+'|\""[^\"";=]+\"")\s*\)\s*;?\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        public static QuerySqlResult Execute(
            QuerySqlRequest request,
            string? defaultDocKey,
            Func<string, string> getModelDbPath,
            Func<string, string> getStagingDbPath,
            Func<SqliteConnection, SqliteTransaction?, string, string?> readMetaString,
            Func<SqliteConnection, SqliteTransaction?, string, long> readMetaLong,
            Action<SqliteConnection, string> attachStagingReadOnly)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.Sql))
            {
                return new QuerySqlResult
                {
                    Success = false,
                    ErrorCode = "INVALID_SQL",
                    ErrorMessage = "sql parameter is required."
                };
            }

            if (!TryValidateReadOnlySql(request.Sql, out string? validationError))
            {
                return new QuerySqlResult
                {
                    Success = false,
                    ErrorCode = "READONLY_SQL_VIOLATION",
                    ErrorMessage = validationError
                };
            }

            string? docKey = !string.IsNullOrWhiteSpace(request.DocKey)
                ? request.DocKey!.Trim()
                : defaultDocKey;

            if (string.IsNullOrWhiteSpace(docKey))
            {
                return new QuerySqlResult
                {
                    Success = false,
                    ErrorCode = "DB_NOT_SYNCED",
                    ErrorMessage = "No synced model database found in this session. Call sync_db first."
                };
            }

            string dbPath = getModelDbPath(docKey);
            if (!File.Exists(dbPath))
            {
                return new QuerySqlResult
                {
                    Success = false,
                    ErrorCode = "DB_NOT_FOUND",
                    ErrorMessage = $"Model database for docKey '{docKey}' does not exist. Call sync_db first."
                };
            }

            int effectiveLimit = request.Limit <= 0
                ? ModelDbStore.DefaultQueryLimit
                : Math.Min(request.Limit, ModelDbStore.MaxQueryLimit);

            var sw = Stopwatch.StartNew();

            try
            {
                var connString = new SqliteConnectionStringBuilder
                {
                    DataSource = dbPath,
                    Mode = SqliteOpenMode.ReadOnly,
                    Pooling = false
                }.ToString();

                using var conn = new SqliteConnection(connString);
                conn.Open();

                string docTitle = readMetaString(conn, null, "doc_title") ?? string.Empty;
                long dbRevision = readMetaLong(conn, null, "db_revision");

                string stagingPath = getStagingDbPath(docKey);
                if (File.Exists(stagingPath))
                {
                    attachStagingReadOnly(conn, stagingPath);
                }

                using var cmd = conn.CreateCommand();
                cmd.CommandText = request.Sql;
                cmd.CommandTimeout = QueryTimeoutSeconds;

                using var reader = cmd.ExecuteReader();

                int fieldCount = reader.FieldCount;
                var columns = new List<string>(fieldCount);
                for (int i = 0; i < fieldCount; i++)
                {
                    columns.Add(reader.GetName(i));
                }

                var rows = new List<object?[]>(Math.Min(effectiveLimit, 64));
                bool truncated = false;

                while (reader.Read())
                {
                    if (rows.Count >= effectiveLimit)
                    {
                        truncated = true;
                        break;
                    }

                    var row = new object?[fieldCount];
                    for (int i = 0; i < fieldCount; i++)
                    {
                        row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                    }
                    rows.Add(row);
                }

                sw.Stop();

                return new QuerySqlResult
                {
                    Success = true,
                    DocKey = docKey,
                    DocTitle = docTitle,
                    DbRevision = dbRevision,
                    Columns = columns,
                    Rows = rows,
                    RowCount = rows.Count,
                    Truncated = truncated,
                    Hint = truncated
                        ? $"Result truncated at {effectiveLimit} rows. Use GROUP BY, WHERE, or LIMIT/OFFSET to narrow down the query."
                        : null,
                    DurationMs = sw.ElapsedMilliseconds
                };
            }
            catch (SqliteException ex)
            {
                return new QuerySqlResult
                {
                    Success = false,
                    DocKey = docKey,
                    ErrorCode = "SQL_EXECUTION_ERROR",
                    ErrorMessage = ex.Message
                };
            }
            catch (Exception ex)
            {
                return new QuerySqlResult
                {
                    Success = false,
                    DocKey = docKey,
                    ErrorCode = "QUERY_SQL_ERROR",
                    ErrorMessage = ex.Message
                };
            }
        }

        private static string StripSqlCommentsForPragmaCheck(string sql)
        {
            var sb = new StringBuilder(sql.Length);
            int i = 0;
            int n = sql.Length;
            while (i < n)
            {
                char c = sql[i];
                if (c == '-' && i + 1 < n && sql[i + 1] == '-')
                {
                    i += 2;
                    while (i < n && sql[i] != '\n') i++;
                    sb.Append(' ');
                    continue;
                }
                if (c == '/' && i + 1 < n && sql[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < n && !(sql[i] == '*' && sql[i + 1] == '/')) i++;
                    i = Math.Min(n, i + 2);
                    sb.Append(' ');
                    continue;
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        public static bool TryValidateReadOnlySql(string sql, out string? error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(sql))
            {
                error = "SQL query must not be empty.";
                return false;
            }

            if (AllowedReadOnlyPragmaRegex.IsMatch(StripSqlCommentsForPragmaCheck(sql)))
            {
                return true;
            }

            var tokens = new List<string>();
            int i = 0;
            int n = sql.Length;
            bool sawSemicolon = false;

            while (i < n)
            {
                char c = sql[i];

                if (char.IsWhiteSpace(c))
                {
                    i++;
                    continue;
                }

                if (c == '-' && i + 1 < n && sql[i + 1] == '-')
                {
                    i += 2;
                    while (i < n && sql[i] != '\n') i++;
                    continue;
                }

                if (c == '/' && i + 1 < n && sql[i + 1] == '*')
                {
                    i += 2;
                    while (i + 1 < n && !(sql[i] == '*' && sql[i + 1] == '/')) i++;
                    i = Math.Min(n, i + 2);
                    continue;
                }

                if (sawSemicolon)
                {
                    error = "Multiple SQL statements are not allowed in query_sql.";
                    return false;
                }

                if (c == ';')
                {
                    sawSemicolon = true;
                    i++;
                    continue;
                }

                if (c == '\'' || c == '"' || c == '`')
                {
                    char quote = c;
                    i++;
                    while (i < n)
                    {
                        if (sql[i] == quote)
                        {
                            if (i + 1 < n && sql[i + 1] == quote)
                            {
                                i += 2;
                                continue;
                            }
                            i++;
                            break;
                        }
                        i++;
                    }
                    continue;
                }

                if (c == '[')
                {
                    i++;
                    while (i < n && sql[i] != ']') i++;
                    if (i < n) i++;
                    continue;
                }

                if (char.IsLetter(c) || c == '_')
                {
                    int start = i;
                    while (i < n && (char.IsLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
                    string word = sql.Substring(start, i - start);
                    tokens.Add(word);

                    if (ForbiddenSqlKeywords.Contains(word))
                    {
                        string upper = word.ToUpperInvariant();
                        error = upper == "PRAGMA"
                            ? "Write or administrative SQL keyword 'PRAGMA' is not allowed in ReadOnly query_sql. Use PRAGMA table_info(<table>) or SELECT name, sql FROM sqlite_master WHERE type IN ('table','view')."
                            : $"Write or administrative SQL keyword '{upper}' is not allowed in ReadOnly query_sql.";
                        return false;
                    }
                    continue;
                }

                i++;
            }

            if (tokens.Count == 0)
            {
                error = "SQL query contains no executable statement.";
                return false;
            }

            if (!AllowedLeadingKeywords.Contains(tokens[0]))
            {
                error = $"Only SELECT, WITH, or EXPLAIN queries are allowed in query_sql (got '{tokens[0]}').";
                return false;
            }

            return true;
        }
    }
}
