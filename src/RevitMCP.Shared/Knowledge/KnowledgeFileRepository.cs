using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace RevitMCP.Shared.Knowledge
{
    internal static class KnowledgeFileRepository
    {
        public static void Save(string storageDir, object fileLock, KnowledgeLesson lesson)
        {
            string filePath = lesson.FilePath ?? Path.Combine(storageDir, SanitizeFileName(lesson.Topic) + ".md");
            lesson.FilePath = filePath;

            var sb = new StringBuilder();
            sb.AppendLine("---");
            sb.AppendLine($"id: \"{EscapeYaml(lesson.Id)}\"");
            sb.AppendLine($"topic: \"{EscapeYaml(lesson.Topic)}\"");
            sb.AppendLine($"category: \"{EscapeYaml(lesson.Category)}\"");
            sb.AppendLine($"created: \"{lesson.Created}\"");
            sb.AppendLine($"updated: \"{lesson.UpdatedAt:yyyy-MM-ddTHH:mm:ssZ}\"");
            sb.AppendLine($"status: \"{lesson.Status}\"");
            if (lesson.RevitVersions.Count > 0)
                sb.AppendLine("revitVersions: " + ToArray(lesson.RevitVersions));

            if (lesson.AppliesWhen.Count > 0)
                sb.AppendLine("appliesWhen: " + ToArray(lesson.AppliesWhen));

            if (lesson.Symptoms.Count > 0)
                sb.AppendLine("symptoms: " + ToArray(lesson.Symptoms));

            if (!string.IsNullOrWhiteSpace(lesson.Cause))
                sb.AppendLine($"cause: \"{EscapeYaml(lesson.Cause!)}\"");

            if (!string.IsNullOrWhiteSpace(lesson.Rule))
                sb.AppendLine($"rule: \"{EscapeYaml(lesson.Rule!)}\"");

            if (!string.IsNullOrWhiteSpace(lesson.CodeRef))
                sb.AppendLine($"codeRef: \"{EscapeYaml(lesson.CodeRef!)}\"");

            if (lesson.Hits > 0)
            {
                sb.AppendLine($"hits: {lesson.Hits}");
                sb.AppendLine($"successes: {lesson.Successes}");
                sb.AppendLine($"failures: {lesson.Failures}");
            }

            if (!string.IsNullOrWhiteSpace(lesson.Supersedes))
                sb.AppendLine($"supersedes: \"{EscapeYaml(lesson.Supersedes!)}\"");

            if (!string.IsNullOrWhiteSpace(lesson.SupersededBy))
                sb.AppendLine($"supersededBy: \"{EscapeYaml(lesson.SupersededBy!)}\"");

            if (lesson.ConflictsWith != null && lesson.ConflictsWith.Count > 0)
                sb.AppendLine("conflictsWith: " + ToArray(lesson.ConflictsWith));

            if (lesson.NeedsReview)
                sb.AppendLine("needsReview: true");

            if (!string.IsNullOrWhiteSpace(lesson.DistinctReason))
                sb.AppendLine($"distinctReason: \"{EscapeYaml(lesson.DistinctReason!)}\"");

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
        {
            string content;
            lock (fileLock)
            {
                content = File.ReadAllText(filePath, Encoding.UTF8);
            }

            var lesson = new KnowledgeLesson
            {
                Id = Path.GetFileNameWithoutExtension(filePath),
                FilePath = filePath
            };

            var match = Regex.Match(content, @"^---\r?\n(.*?)\r?\n---\r?\n(.*)$", RegexOptions.Singleline);
            if (!match.Success)
            {
                lesson.Topic = lesson.Id;
                lesson.Content = content;
                return lesson;
            }

            string frontmatter = match.Groups[1].Value;
            lesson.Content = match.Groups[2].Value.Trim();

            var lines = frontmatter.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (var line in lines)
            {
                int colonIdx = line.IndexOf(':');
                if (colonIdx <= 0) continue;

                string key = line.Substring(0, colonIdx).Trim().ToLowerInvariant();
                string val = line.Substring(colonIdx + 1).Trim().Trim('"', '\'');

                switch (key)
                {
                    case "id":
                        if (!string.IsNullOrWhiteSpace(val)) lesson.Id = val;
                        break;
                    case "topic":
                        lesson.Topic = val;
                        break;
                    case "category":
                        lesson.Category = val;
                        break;
                    case "created":
                        lesson.Created = val;
                        break;
                    case "updated":
                        if (DateTime.TryParse(val, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var updated))
                            lesson.UpdatedAt = updated;
                        break;
                    case "status":
                        if (Enum.TryParse(val, true, out KnowledgeStatus status)) lesson.Status = status;
                        break;
                    case "revitversions":
                        lesson.RevitVersions.AddRange(ReadArray(val));
                        break;
                    case "applieswhen":
                        lesson.AppliesWhen.AddRange(ReadArray(val));
                        break;
                    case "symptoms":
                        lesson.Symptoms.AddRange(ReadArray(val));
                        break;
                    case "cause":
                        lesson.Cause = NullIfEmpty(val);
                        break;
                    case "rule":
                        lesson.Rule = NullIfEmpty(val);
                        break;
                    case "coderef":
                        lesson.CodeRef = NullIfEmpty(val);
                        break;
                    case "hits":
                        lesson.Hits = ParseInt(val);
                        break;
                    case "successes":
                        lesson.Successes = ParseInt(val);
                        break;
                    case "failures":
                        lesson.Failures = ParseInt(val);
                        break;
                    case "supersedes":
                        lesson.Supersedes = NullIfEmpty(val);
                        break;
                    case "supersededby":
                        lesson.SupersededBy = NullIfEmpty(val);
                        break;
                    case "conflictswith":
                        lesson.ConflictsWith = ReadArray(val);
                        break;
                    case "needsreview":
                        lesson.NeedsReview = string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
                        break;
                    case "distinctreason":
                        lesson.DistinctReason = NullIfEmpty(val);
                        break;
                }
            }

            if (string.IsNullOrWhiteSpace(lesson.Topic))
                lesson.Topic = lesson.Id;

            if (string.IsNullOrWhiteSpace(lesson.Category))
                lesson.Category = "General";

            return lesson;
        }

        public static string SanitizeFileName(string name)
        {
            var invalidChars = Path.GetInvalidFileNameChars();
            var clean = new string(name.Select(ch => invalidChars.Contains(ch) ? '_' : ch).ToArray());
            clean = Regex.Replace(clean, @"\s+", "_");
            clean = clean.Trim('_');
            return clean.Length == 0 ? "lesson" : clean;
        }

        private static List<string> ReadArray(string value)
        {
            var list = new List<string>();
            if (string.IsNullOrWhiteSpace(value)) return list;

            foreach (Match m in Regex.Matches(value, "[\"']([^\"']*)[\"']"))
            {
                if (!string.IsNullOrWhiteSpace(m.Groups[1].Value))
                    list.Add(m.Groups[1].Value);
            }

            return list;
        }

        private static int ParseInt(string value)
            => int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed : 0;

        private static string? NullIfEmpty(string value)
        {
            string trimmed = value?.Trim() ?? string.Empty;
            return trimmed.Length == 0 ? null : trimmed;
        }

        private static string ToArray(IEnumerable<string> values)
            => "[" + string.Join(", ", values.Select(v => $"\"{EscapeYaml(v)}\"")) + "]";

        private static string EscapeYaml(string str)
            => (str ?? string.Empty).Replace("\\", "\\\\").Replace("\"", "\\\"");
    }
}
