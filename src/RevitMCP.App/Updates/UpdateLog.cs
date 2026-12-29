using System;
using System.IO;

namespace RevitMCP.App.Updates
{
    internal static class UpdateLog
    {
        public static void Write(string rootDirectory, string message)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(rootDirectory))
                    return;

                string dir = RevitMCP.Shared.McpStorageContext.GetLogsDirectory(rootDirectory);
                Directory.CreateDirectory(dir);
                string line = $"{DateTime.UtcNow:O} {message}{Environment.NewLine}";
                File.AppendAllText(Path.Combine(dir, "updater.log"), line);
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("UpdateLog", caughtEx);
                // Logging must never break the app.
            }
        }
    }
}
