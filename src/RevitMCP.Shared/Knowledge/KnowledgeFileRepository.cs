using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RevitMCP.Shared.Knowledge
{
    internal static class KnowledgeFileRepository
    {
        public const long MaxLessonFileBytes = 512L * 1024;
        public const int MaxFrontmatterLineChars = 16 * 1024;
        public const int MaxFileNameBaseChars = 80;
        public const int MaxTopicChars = 200;
        public const int MaxCategoryChars = 100;
        public const int MaxRuleChars = 2000;
        public const int MaxCauseChars = 2000;
        public const int MaxCodeRefChars = 500;
        public const int MaxDistinctReasonChars = 1000;
        public const int MaxSymptomChars = 500;
        public const int MaxSymptomCount = 20;
        public const int MaxAppliesWhenChars = 300;
        public const int MaxAppliesWhenCount = 20;
        public const int MaxRevitVersionsCount = 20;
        public const int MaxContentChars = 64 * 1024;

        private static readonly Regex RunawayBackslashesRegex = new(@"\\{4,}", RegexOptions.Compiled);
        private static readonly Regex DrivePathEndRegex = new(@"^[A-Za-z]:\\$", RegexOptions.Compiled);

        private static readonly HashSet<string> WindowsReservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
        };

        private static readonly JsonSerializerOptions FrontmatterJsonOptions = new JsonSerializerOptions
        {
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static void Save(string storageDir, object fileLock, KnowledgeLesson lesson)
        {
            ClampLessonFields(lesson);

            string filePath = lesson.FilePath ?? Path.Combine(storageDir, SanitizeFileName(lesson.Topic) + ".md");
            lesson.FilePath = filePath;

            var sb = new StringBuilder();
            sb.AppendLine("---");
            sb.AppendLine("id: " + SerializeString(lesson.Id));
            sb.AppendLine("topic: " + SerializeString(lesson.Topic));
            sb.AppendLine("category: " + SerializeString(lesson.Category));
            sb.AppendLine("created: " + SerializeString(lesson.Created));
            sb.AppendLine($"updated: \"{lesson.UpdatedAt.ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}\"");
            if (lesson.LastUsedAt.HasValue && lesson.LastUsedAt.Value > DateTime.MinValue)
                sb.AppendLine($"lastUsedAt: \"{lesson.LastUsedAt.Value.ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}\"");
            sb.AppendLine($"status: \"{lesson.Status}\"");

            if (lesson.RevitVersions.Count > 0)
                sb.AppendLine("revitVersions: " + SerializeArray(lesson.RevitVersions));

            if (lesson.AppliesWhen.Count > 0)
                sb.AppendLine("appliesWhen: " + SerializeArray(lesson.AppliesWhen));

            if (lesson.Symptoms.Count > 0)
                sb.AppendLine("symptoms: " + SerializeArray(lesson.Symptoms));

            if (!string.IsNullOrWhiteSpace(lesson.Cause))
                sb.AppendLine("cause: " + SerializeString(lesson.Cause!));

            if (!string.IsNullOrWhiteSpace(lesson.Rule))
                sb.AppendLine("rule: " + SerializeString(lesson.Rule!));

            if (!string.IsNullOrWhiteSpace(lesson.CodeRef))
                sb.AppendLine("codeRef: " + SerializeString(lesson.CodeRef!));

            if (lesson.Hits > 0 || lesson.Successes > 0 || lesson.Failures > 0)
            {
                sb.AppendLine($"hits: {lesson.Hits}");
                sb.AppendLine($"successes: {lesson.Successes}");
                sb.AppendLine($"failures: {lesson.Failures}");
            }

            if (!string.IsNullOrWhiteSpace(lesson.Supersedes))
                sb.AppendLine("supersedes: " + SerializeString(lesson.Supersedes!));

            if (!string.IsNullOrWhiteSpace(lesson.SupersededBy))
                sb.AppendLine("supersededBy: " + SerializeString(lesson.SupersededBy!));

            if (lesson.ConflictsWith != null && lesson.ConflictsWith.Count > 0)
                sb.AppendLine("conflictsWith: " + SerializeArray(lesson.ConflictsWith));

            if (lesson.NeedsReview)
                sb.AppendLine("needsReview: true");

            if (!string.IsNullOrWhiteSpace(lesson.DistinctReason))
                sb.AppendLine("distinctReason: " + SerializeString(lesson.DistinctReason!));

            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine(lesson.Content);

            lock (fileLock)
            {
                WriteAtomic(filePath, sb.ToString());
            }
        }

        public static void WriteAtomic(string filePath, string text)
        {
            string temp = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, text, new UTF8Encoding(false));

            for (int attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    if (File.Exists(filePath))
                        File.Replace(temp, filePath, null);
                    else
                        File.Move(temp, filePath);

                    return;
                }
                catch (IOException)
                {
                    System.Threading.Thread.Sleep(40);
                }
                catch (PlatformNotSupportedException)
                {
                    System.Threading.Thread.Sleep(40);
                }
            }

            try
            {
                if (File.Exists(filePath))
                    File.Replace(temp, filePath, null);
                else
                    File.Move(temp, filePath);
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("KnowledgeFileRepository", caughtEx);
                try { File.Delete(temp); } catch (Exception innerCaughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("KnowledgeFileRepository", innerCaughtEx); }
                throw;
            }
        }

        public static KnowledgeLesson? ParseLessonFile(string filePath, object fileLock)
            => ParseLessonFile(filePath, fileLock, out _);

        public static KnowledgeLesson? ParseLessonFile(string filePath, object fileLock, out bool wasRepaired)
        {
            wasRepaired = false;
            List<string>? frontmatterLines;
            string bodyText;
            bool hasFrontmatter;

            lock (fileLock)
            {
                var fi = new FileInfo(filePath);
                if (!fi.Exists) return null;

                if (fi.Length > MaxLessonFileBytes)
                {
                    wasRepaired = true;
                    hasFrontmatter = ReadOversizedLessonStreaming(filePath, out frontmatterLines, out bodyText);
                }
                else
                {
                    string rawContent = File.ReadAllText(filePath, Encoding.UTF8);
                    hasFrontmatter = SplitFrontmatter(rawContent, out frontmatterLines, out bodyText);
                }
            }

            var lesson = new KnowledgeLesson
            {
                Id = Path.GetFileNameWithoutExtension(filePath),
                FilePath = filePath
            };

            if (!hasFrontmatter || frontmatterLines == null)
            {
                lesson.Topic = lesson.Id;
                lesson.Content = bodyText;
                if (ClampLessonFields(lesson)) wasRepaired = true;
                return lesson;
            }

            lesson.Content = bodyText.Trim();

            foreach (var line in frontmatterLines)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                int colonIdx = line.IndexOf(':');
                if (colonIdx <= 0) continue;

                string key = line.Substring(0, colonIdx).Trim().ToLowerInvariant();
                string rawVal = line.Substring(colonIdx + 1).Trim();

                switch (key)
                {
                    case "id":
                    {
                        string val = DeserializeScalar(rawVal);
                        if (!string.IsNullOrWhiteSpace(val)) lesson.Id = val;
                        break;
                    }
                    case "topic":
                        lesson.Topic = DeserializeScalar(rawVal);
                        break;
                    case "category":
                        lesson.Category = DeserializeScalar(rawVal);
                        break;
                    case "created":
                        lesson.Created = DeserializeScalar(rawVal);
                        break;
                    case "updated":
                    {
                        string val = DeserializeScalar(rawVal);
                        if (DateTime.TryParse(val, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var updated))
                            lesson.UpdatedAt = updated;
                        break;
                    }
                    case "lastusedat":
                    {
                        string val = DeserializeScalar(rawVal);
                        if (DateTime.TryParse(val, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var lastUsed))
                            lesson.LastUsedAt = lastUsed;
                        break;
                    }
                    case "status":
                    {
                        string val = DeserializeScalar(rawVal);
                        if (Enum.TryParse(val, true, out KnowledgeStatus status)) lesson.Status = status;
                        break;
                    }
                    case "revitversions":
                        lesson.RevitVersions.AddRange(ReadArray(rawVal));
                        break;
                    case "applieswhen":
                        lesson.AppliesWhen.AddRange(ReadArray(rawVal));
                        break;
                    case "symptoms":
                        lesson.Symptoms.AddRange(ReadArray(rawVal));
                        break;
                    case "cause":
                        lesson.Cause = NullIfEmpty(DeserializeScalar(rawVal));
                        break;
                    case "rule":
                        lesson.Rule = NullIfEmpty(DeserializeScalar(rawVal));
                        break;
                    case "coderef":
                        lesson.CodeRef = NullIfEmpty(DeserializeScalar(rawVal));
                        break;
                    case "hits":
                        lesson.Hits = ParseInt(DeserializeScalar(rawVal));
                        break;
                    case "successes":
                        lesson.Successes = ParseInt(DeserializeScalar(rawVal));
                        break;
                    case "failures":
                        lesson.Failures = ParseInt(DeserializeScalar(rawVal));
                        break;
                    case "supersedes":
                        lesson.Supersedes = NullIfEmpty(DeserializeScalar(rawVal));
                        break;
                    case "supersededby":
                        lesson.SupersededBy = NullIfEmpty(DeserializeScalar(rawVal));
                        break;
                    case "conflictswith":
                        lesson.ConflictsWith = ReadArray(rawVal);
                        break;
                    case "needsreview":
                        lesson.NeedsReview = string.Equals(DeserializeScalar(rawVal), "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "distinctreason":
                        lesson.DistinctReason = NullIfEmpty(DeserializeScalar(rawVal));
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(lesson.Topic))
                lesson.Topic = lesson.Id;

            if (string.IsNullOrWhiteSpace(lesson.Category))
                lesson.Category = "General";

            if (RepairLegacyCorruption(lesson, fromOversizedFile: wasRepaired))
                wasRepaired = true;

            if (ClampLessonFields(lesson))
                wasRepaired = true;

            return lesson;
        }

        public static string SanitizeFileName(string name)
        {
            string source = name ?? string.Empty;
            var invalidChars = Path.GetInvalidFileNameChars();
            var clean = new string(source.Select(ch => invalidChars.Contains(ch) ? '_' : ch).ToArray());
            clean = Regex.Replace(clean, @"\s+", "_");
            clean = clean.Trim('_', '.', ' ');
            if (clean.Length == 0)
            {
                return "lesson";
            }

            if (clean.Length > MaxFileNameBaseChars)
            {
                string hash = ComputeShortHash(source);
                int prefixLen = MaxFileNameBaseChars - hash.Length - 1;
                clean = clean.Substring(0, prefixLen).TrimEnd('_', '.') + "_" + hash;
            }

            if (WindowsReservedNames.Contains(clean))
            {
                clean = "lesson_" + clean;
            }

            return clean;
        }

        private static string ComputeShortHash(string text)
        {
            unchecked
            {
                uint hash = 2166136261u;
                foreach (char ch in text)
                {
                    hash ^= ch;
                    hash *= 16777619u;
                }
                return hash.ToString("x8", CultureInfo.InvariantCulture);
            }
        }

        private static bool SplitFrontmatter(string content, out List<string>? frontmatterLines, out string body)
        {
            frontmatterLines = null;
            body = content;

            if (string.IsNullOrEmpty(content))
            {
                return false;
            }

            using var reader = new StringReader(content);
            string? firstLine = reader.ReadLine();
            if (firstLine == null || firstLine.TrimEnd() != "---")
            {
                return false;
            }

            var lines = new List<string>();
            string? line;
            bool closed = false;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.TrimEnd() == "---")
                {
                    closed = true;
                    break;
                }

                lines.Add(line);
            }

            if (!closed)
            {
                return false;
            }

            frontmatterLines = lines;
            body = reader.ReadToEnd();
            return true;
        }

        /// <summary>
        /// Streams an oversized (potentially 512MB+) corrupted .md file using O(1) memory:
        /// collapses runaway backslash chains on the fly and caps frontmatter lines and body size
        /// so the valid lesson metadata and body can be salvaged without OutOfMemoryException.
        /// </summary>
        private static bool ReadOversizedLessonStreaming(string filePath, out List<string>? frontmatterLines, out string body)
        {
            frontmatterLines = null;
            var fmLines = new List<string>();
            var bodySb = new StringBuilder(4096);

            using var sr = new StreamReader(filePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384);
            var buffer = new char[16384];
            var lineSb = new StringBuilder(256);

            int state = 0; // 0 = expect opening ---, 1 = in frontmatter, 2 = in body, 3 = non-frontmatter raw
            int consecutiveBackslashes = 0;
            bool lineOverflow = false;

            bool FlushLine()
            {
                string line = lineSb.ToString();
                lineSb.Clear();
                consecutiveBackslashes = 0;
                lineOverflow = false;

                if (state == 0)
                {
                    if (line.TrimEnd() == "---")
                    {
                        state = 1;
                    }
                    else
                    {
                        state = 3;
                        if (bodySb.Length < MaxContentChars)
                        {
                            bodySb.AppendLine(line);
                        }
                    }
                    return true;
                }

                if (state == 1)
                {
                    if (line.TrimEnd() == "---")
                    {
                        state = 2;
                    }
                    else if (fmLines.Count < 128)
                    {
                        fmLines.Add(line);
                    }
                    return true;
                }

                // state 2 or 3: body
                if (bodySb.Length < MaxContentChars)
                {
                    int remaining = MaxContentChars - bodySb.Length;
                    if (line.Length + 1 <= remaining)
                    {
                        bodySb.AppendLine(line);
                    }
                    else
                    {
                        bodySb.Append(line, 0, Math.Max(0, remaining));
                    }
                }

                return bodySb.Length < MaxContentChars;
            }

            int read;
            bool keepReading = true;
            while (keepReading && (read = sr.Read(buffer, 0, buffer.Length)) > 0)
            {
                for (int i = 0; i < read; i++)
                {
                    char ch = buffer[i];
                    if (ch == '\r') continue;
                    if (ch == '\n')
                    {
                        if (!FlushLine())
                        {
                            keepReading = false;
                            break;
                        }
                        continue;
                    }

                    if (state == 1)
                    {
                        if (ch == '\\')
                        {
                            consecutiveBackslashes++;
                            if (consecutiveBackslashes > 2)
                            {
                                continue;
                            }
                        }
                        else
                        {
                            consecutiveBackslashes = 0;
                        }

                        if (!lineOverflow)
                        {
                            if (lineSb.Length < MaxFrontmatterLineChars)
                            {
                                lineSb.Append(ch);
                            }
                            else
                            {
                                lineOverflow = true;
                            }
                        }
                    }
                    else if (state == 0)
                    {
                        if (lineSb.Length < 128) lineSb.Append(ch);
                    }
                    else
                    {
                        if (bodySb.Length + lineSb.Length < MaxContentChars)
                        {
                            lineSb.Append(ch);
                        }
                    }
                }
            }

            if (lineSb.Length > 0 && keepReading)
            {
                FlushLine();
            }

            body = bodySb.ToString();
            if (state == 2)
            {
                frontmatterLines = fmLines;
                return true;
            }

            return false;
        }

        private static bool RepairLegacyCorruption(KnowledgeLesson lesson, bool fromOversizedFile)
        {
            bool repaired = false;

            lesson.Topic = RepairScalar(lesson.Topic, ref repaired) ?? lesson.Id;
            lesson.Category = RepairScalar(lesson.Category, ref repaired) ?? "General";
            lesson.Cause = RepairScalar(lesson.Cause, ref repaired);
            lesson.Rule = RepairScalar(lesson.Rule, ref repaired);
            lesson.CodeRef = RepairScalar(lesson.CodeRef, ref repaired);
            lesson.DistinctReason = RepairScalar(lesson.DistinctReason, ref repaired);
            lesson.Supersedes = RepairScalar(lesson.Supersedes, ref repaired);
            lesson.SupersededBy = RepairScalar(lesson.SupersededBy, ref repaired);

            if (RepairList(lesson.AppliesWhen, isSymptoms: false, fromOversizedFile))
                repaired = true;

            if (RepairList(lesson.Symptoms, isSymptoms: true, fromOversizedFile))
                repaired = true;

            if (RepairList(lesson.RevitVersions, isSymptoms: false, fromOversizedFile))
                repaired = true;

            if (lesson.ConflictsWith != null)
            {
                int before = lesson.ConflictsWith.Count;
                var cleaned = lesson.ConflictsWith
                    .Where(c => !string.IsNullOrWhiteSpace(c))
                    .Select(c => c.Trim())
                    .Where(c => !string.Equals(c, lesson.Id, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (cleaned.Count != before)
                {
                    lesson.ConflictsWith = cleaned.Count > 0 ? cleaned : null;
                    repaired = true;
                }
            }

            return repaired;
        }

        private static string? RepairScalar(string? value, ref bool repaired)
        {
            if (string.IsNullOrEmpty(value)) return value;

            string current = value!;
            if (RunawayBackslashesRegex.IsMatch(current))
            {
                current = RunawayBackslashesRegex.Replace(current, "\\");
                repaired = true;
            }

            return current;
        }

        private static bool RepairList(List<string> items, bool isSymptoms, bool fromOversizedFile)
        {
            if (items.Count == 0) return false;

            bool changed = false;
            var cleaned = new List<string>(items.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (string raw in items)
            {
                string current = (raw ?? string.Empty).Trim();
                bool hadRunaway = RunawayBackslashesRegex.IsMatch(current);
                if (hadRunaway)
                {
                    current = RunawayBackslashesRegex.Replace(current, "\\");
                    changed = true;
                }

                // Legacy ReadArray split on \" leaving fragments ending with a dangling backslash.
                if (isSymptoms && current.EndsWith("\\", StringComparison.Ordinal) &&
                    (hadRunaway || fromOversizedFile || !DrivePathEndRegex.IsMatch(current)))
                {
                    string stripped = current.TrimEnd('\\').Trim();
                    if (stripped.Length != current.Length)
                    {
                        current = stripped;
                        changed = true;
                    }
                }

                if (string.IsNullOrWhiteSpace(current))
                {
                    changed = true;
                    continue;
                }

                if (isSymptoms && !KnowledgeText.IsValidSymptom(current))
                {
                    changed = true;
                    continue;
                }

                if (seen.Add(current))
                {
                    cleaned.Add(current);
                }
                else
                {
                    changed = true;
                }
            }

            if (changed || cleaned.Count != items.Count)
            {
                items.Clear();
                items.AddRange(cleaned);
                return true;
            }

            return false;
        }

        private static bool ClampLessonFields(KnowledgeLesson lesson)
        {
            bool changed = false;

            lesson.Topic = ClampString(lesson.Topic, MaxTopicChars, ref changed) ?? string.Empty;
            lesson.Category = ClampString(lesson.Category, MaxCategoryChars, ref changed) ?? "General";
            lesson.Rule = ClampString(lesson.Rule, MaxRuleChars, ref changed);
            lesson.Cause = ClampString(lesson.Cause, MaxCauseChars, ref changed);
            lesson.CodeRef = ClampString(lesson.CodeRef, MaxCodeRefChars, ref changed);
            lesson.DistinctReason = ClampString(lesson.DistinctReason, MaxDistinctReasonChars, ref changed);
            lesson.Content = ClampString(lesson.Content, MaxContentChars, ref changed) ?? string.Empty;

            if (ClampList(lesson.Symptoms, MaxSymptomCount, MaxSymptomChars)) changed = true;
            if (ClampList(lesson.AppliesWhen, MaxAppliesWhenCount, MaxAppliesWhenChars)) changed = true;
            if (ClampList(lesson.RevitVersions, MaxRevitVersionsCount, 40)) changed = true;

            return changed;
        }

        private static string? ClampString(string? value, int maxChars, ref bool changed)
        {
            if (value == null || value.Length <= maxChars) return value;
            changed = true;
            return value.Substring(0, maxChars);
        }

        private static bool ClampList(List<string> list, int maxCount, int maxItemChars)
        {
            bool changed = false;
            if (list.Count > maxCount)
            {
                list.RemoveRange(maxCount, list.Count - maxCount);
                changed = true;
            }

            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] != null && list[i].Length > maxItemChars)
                {
                    list[i] = list[i].Substring(0, maxItemChars);
                    changed = true;
                }
            }

            return changed;
        }

        private static string SerializeString(string value)
            => JsonSerializer.Serialize(value ?? string.Empty, FrontmatterJsonOptions);

        private static string SerializeArray(IEnumerable<string> values)
            => JsonSerializer.Serialize(values.ToList(), FrontmatterJsonOptions);

        private static string DeserializeScalar(string rawValue)
        {
            if (string.IsNullOrEmpty(rawValue)) return string.Empty;

            string trimmed = rawValue.Trim();
            if (trimmed.Length >= 2 && trimmed[0] == '"' && trimmed[trimmed.Length - 1] == '"')
            {
                try
                {
                    return JsonSerializer.Deserialize<string>(trimmed) ?? string.Empty;
                }
                catch (JsonException)
                {
                    return UnescapeLegacyDoubleQuoted(trimmed.Substring(1, trimmed.Length - 2));
                }
            }

            if (trimmed.Length >= 2 && trimmed[0] == '\'' && trimmed[trimmed.Length - 1] == '\'')
            {
                return trimmed.Substring(1, trimmed.Length - 2).Replace("''", "'");
            }

            return trimmed;
        }

        private static List<string> ReadArray(string rawValue)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(rawValue)) return list;

            string trimmed = rawValue.Trim();
            if (trimmed.StartsWith("[", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
            {
                try
                {
                    var parsed = JsonSerializer.Deserialize<List<string>>(trimmed);
                    if (parsed != null)
                    {
                        foreach (string item in parsed)
                        {
                            if (!string.IsNullOrWhiteSpace(item))
                                list.Add(item);
                        }
                        return list;
                    }
                }
                catch (JsonException)
                {
                    // Fall through to quote-aware fallback for legacy/hand-edited YAML arrays.
                }
            }

            return ReadArrayFallback(trimmed);
        }

        private static List<string> ReadArrayFallback(string value)
        {
            var list = new List<string>();
            int i = 0;
            while (i < value.Length)
            {
                char ch = value[i];
                if (ch != '"' && ch != '\'')
                {
                    i++;
                    continue;
                }

                char quote = ch;
                i++;
                var sb = new StringBuilder();
                while (i < value.Length)
                {
                    char c = value[i];
                    if (quote == '"' && c == '\\' && i + 1 < value.Length)
                    {
                        char next = value[i + 1];
                        sb.Append(UnescapeChar(next));
                        i += 2;
                        continue;
                    }

                    if (quote == '\'' && c == '\'' && i + 1 < value.Length && value[i + 1] == '\'')
                    {
                        sb.Append('\'');
                        i += 2;
                        continue;
                    }

                    if (c == quote)
                    {
                        i++;
                        break;
                    }

                    sb.Append(c);
                    i++;
                }

                string item = sb.ToString();
                if (!string.IsNullOrWhiteSpace(item))
                    list.Add(item);
            }

            return list;
        }

        private static string UnescapeLegacyDoubleQuoted(string inner)
        {
            var sb = new StringBuilder(inner.Length);
            for (int i = 0; i < inner.Length; i++)
            {
                if (inner[i] == '\\' && i + 1 < inner.Length)
                {
                    sb.Append(UnescapeChar(inner[i + 1]));
                    i++;
                }
                else
                {
                    sb.Append(inner[i]);
                }
            }
            return sb.ToString();
        }

        private static char UnescapeChar(char escaped) => escaped switch
        {
            '\\' => '\\',
            '"' => '"',
            'n' => '\n',
            'r' => '\r',
            't' => '\t',
            _ => escaped
        };

        private static int ParseInt(string value)
            => int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;

        private static string? NullIfEmpty(string value)
        {
            string trimmed = value?.Trim() ?? string.Empty;
            return trimmed.Length == 0 ? null : trimmed;
        }
    }
}
