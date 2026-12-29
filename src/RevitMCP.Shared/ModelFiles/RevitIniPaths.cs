using System;
using System.IO;
using System.Text;

namespace RevitMCP.Shared.ModelFiles
{
    /// <summary>
    /// Reads user-configured paths from Revit's own Revit.ini (e.g. [Directories] ProjectPath,
    /// which is Revit's "Default path for user files" where local copies of central models are stored).
    /// </summary>
    public static class RevitIniPaths
    {
        /// <summary>
        /// Resolves Revit's configured local files directory ([Directories] -> ProjectPath)
        /// from the user's Revit.ini for the active Revit release. Returns null if not configured or unreadable.
        /// </summary>
        public static string? TryReadRevitLocalFilesDirectory(
            string? currentUsersDataFolderPath,
            string? revitVersionNumber)
        {
            if (!string.IsNullOrWhiteSpace(currentUsersDataFolderPath))
            {
                string candidate = Path.Combine(currentUsersDataFolderPath!.Trim(), "Revit.ini");
                string? fromUserData = TryReadProjectPathFromIni(candidate);
                if (!string.IsNullOrWhiteSpace(fromUserData))
                {
                    return fromUserData;
                }
            }

            if (!string.IsNullOrWhiteSpace(revitVersionNumber))
            {
                string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
                if (!string.IsNullOrWhiteSpace(appData))
                {
                    string candidate = Path.Combine(
                        appData,
                        "Autodesk",
                        "Revit",
                        $"Autodesk Revit {revitVersionNumber!.Trim()}",
                        "Revit.ini");
                    string? fromAppData = TryReadProjectPathFromIni(candidate);
                    if (!string.IsNullOrWhiteSpace(fromAppData))
                    {
                        return fromAppData;
                    }
                }
            }

            return null;
        }

        /// <summary>
        /// Parses [Directories] -> ProjectPath from a Revit.ini file, expanding environment variables
        /// such as %USERPROFILE%. Returns null when the file does not exist or ProjectPath is empty.
        /// </summary>
        public static string? TryReadProjectPathFromIni(string iniPath)
        {
            if (string.IsNullOrWhiteSpace(iniPath) || !File.Exists(iniPath))
            {
                return null;
            }

            try
            {
                using var stream = new FileStream(iniPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);

                bool inDirectories = false;
                string? line;
                while ((line = reader.ReadLine()) != null)
                {
                    string trimmed = line.Trim();
                    if (trimmed.Length == 0 || trimmed[0] == ';' || trimmed[0] == '#')
                    {
                        continue;
                    }

                    if (trimmed[0] == '[' && trimmed[trimmed.Length - 1] == ']')
                    {
                        string section = trimmed.Substring(1, trimmed.Length - 2).Trim();
                        inDirectories = string.Equals(section, "Directories", StringComparison.OrdinalIgnoreCase);
                        continue;
                    }

                    if (!inDirectories)
                    {
                        continue;
                    }

                    int eq = trimmed.IndexOf('=');
                    if (eq <= 0)
                    {
                        continue;
                    }

                    string key = trimmed.Substring(0, eq).Trim();
                    if (!string.Equals(key, "ProjectPath", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string rawValue = trimmed.Substring(eq + 1).Trim().Trim('"');
                    if (string.IsNullOrWhiteSpace(rawValue))
                    {
                        return null;
                    }

                    string expanded = Environment.ExpandEnvironmentVariables(rawValue).Trim();
                    if (string.IsNullOrWhiteSpace(expanded) || !Path.IsPathRooted(expanded))
                    {
                        return null;
                    }

                    return Path.GetFullPath(expanded);
                }
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RevitIniPaths", caughtEx);
                // Best-effort: fall back to MyDocuments when Revit.ini is unreadable.
            }

            return null;
        }
    }
}
