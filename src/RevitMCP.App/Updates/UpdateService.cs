using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Shared;
using RevitMCP.Shared.Updates;

namespace RevitMCP.App.Updates
{
    public sealed class DownloadProgress
    {
        public long BytesReceived { get; set; }
        public long TotalBytes { get; set; }
        public bool IsVerifying { get; set; }
    }

    public sealed class UpdaterRuntimeContext
    {
        public string RootDirectory { get; set; } = string.Empty;
        public string StateFilePath { get; set; } = string.Empty;
        public string UpdatesDirectory { get; set; } = string.Empty;
        public string ConfigFilePath { get; set; } = string.Empty;
        public UpdateConfig Config { get; set; } = new UpdateConfig();
    }

    public static class UpdateService
    {
        public const string DefaultManifestUrl = UpdateHttpClient.DefaultManifestUrl;

        public static UpdaterRuntimeContext ResolveContext()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string configPath = Path.Combine(baseDir, "update-config.json");
            UpdateConfig? config = UpdateStateStore.LoadConfig(configPath);

            string rootDir = McpStorageContext.RootDirectory;
            if (config != null && !string.IsNullOrWhiteSpace(config.McpName))
            {
                string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                rootDir = Path.Combine(localApp, config.McpName.Trim());
            }

            if (config == null)
            {
                config = new UpdateConfig
                {
                    Version = GetAssemblyVersion(),
                    McpName = McpStorageContext.McpName,
                    McpTitle = "Revit MCP",
                    ManifestUrl = DefaultManifestUrl
                };
            }
            else
            {
                if (string.IsNullOrWhiteSpace(config.Version))
                    config.Version = GetAssemblyVersion();
                if (string.IsNullOrWhiteSpace(config.ManifestUrl))
                    config.ManifestUrl = DefaultManifestUrl;
            }

            return new UpdaterRuntimeContext
            {
                RootDirectory = rootDir,
                StateFilePath = UpdateStateStore.GetStateFilePath(rootDir),
                UpdatesDirectory = UpdateStateStore.GetUpdatesDirectory(rootDir),
                ConfigFilePath = configPath,
                Config = config
            };
        }

        public static string GetAssemblyVersion()
        {
            var asm = typeof(UpdateService).Assembly;
            var infoAttr = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>();
            if (infoAttr != null && !string.IsNullOrWhiteSpace(infoAttr.InformationalVersion))
            {
                string v = infoAttr.InformationalVersion;
                int plus = v.IndexOf('+');
                return plus > 0 ? v.Substring(0, plus) : v;
            }
            return asm.GetName().Version?.ToString(3) ?? "4.0.3";
        }

        public static Task<UpdateManifest> FetchManifestAsync(
            string manifestUrl,
            string currentVersion,
            string mcpName,
            CancellationToken ct)
        {
            return UpdateHttpClient.FetchManifestAsync(
                manifestUrl,
                $"{mcpName}-App",
                currentVersion,
                ct);
        }

        public static Task<string> DownloadInstallerAsync(
            AvailableUpdateInfo update,
            string updatesDir,
            string currentVersion,
            string mcpName,
            IProgress<DownloadProgress>? progress,
            CancellationToken ct)
        {
            return UpdateHttpClient.DownloadInstallerAsync(
                update,
                updatesDir,
                $"{mcpName}-App",
                currentVersion,
                requireSha256: true,
                onProgress: progress == null ? null : p => progress.Report(new DownloadProgress
                {
                    BytesReceived = p.BytesReceived,
                    TotalBytes = p.TotalBytes,
                    IsVerifying = p.IsVerifying
                }),
                onUsingCached: null,
                ct: ct);
        }

        public static int CountRunningRevitProcesses() => RevitProcessProbe.CountRunningRevitProcesses();

        public static void LaunchSilentInstaller(string installerPath, string rootDirectory, bool verySilent)
        {
            string logsDir = McpStorageContext.GetLogsDirectory(rootDirectory);
            Directory.CreateDirectory(logsDir);

            string mode = verySilent ? "/VERYSILENT" : "/SILENT";
            string arguments = $"{mode} /SUPPRESSMSGBOXES /NORESTART /LOG=\"{Path.Combine(logsDir, "installer.log")}\"";

            Process.Start(new ProcessStartInfo
            {
                FileName = installerPath,
                Arguments = arguments,
                UseShellExecute = true
            });
        }
    }
}
