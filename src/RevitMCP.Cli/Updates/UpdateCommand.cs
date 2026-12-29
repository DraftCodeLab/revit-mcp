using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Mcp;
using RevitMCP.Shared;
using RevitMCP.Shared.Updates;

namespace RevitMCP.Cli.Updates
{
    /// <summary>
    ///     Standalone self-update path: checks the release manifest, downloads and verifies the installer and starts
    ///     it without Revit running. The installed updater window (<c>RevitMCP.Updater.exe --manual</c>) remains the
    ///     interactive alternative; this command works headless and is safe to script.
    /// </summary>
    public static class UpdateCommand
    {
        public const string DefaultManifestUrl =
            "https://github.com/DraftCodeLab/revit-mcp/releases/latest/download/update-manifest.json";

        internal static async Task<int> RunAsync(bool install, bool waitForRevit, CancellationToken ct)
        {
            string root = McpStorageContext.RootDirectory;
            UpdateConfig? config = UpdateStateStore.LoadConfig(UpdateStateStore.GetUpdaterConfigPath(root));

            string manifestUrl = !string.IsNullOrWhiteSpace(config?.ManifestUrl)
                ? config!.ManifestUrl
                : DefaultManifestUrl;
            string title = string.IsNullOrWhiteSpace(config?.McpTitle) ? "Revit MCP" : config!.McpTitle;
            string currentVersion = VersionInfo.Current;

            Console.WriteLine($"{title} {currentVersion}");

            PendingInstallRecord? pending = UpdateStateStore.LoadPendingInstall(root);
            if (pending != null)
            {
                InstalledVersions installed = InstalledVersionProbe.Read(root);
                if (installed.IsComplete(pending.ToVersion))
                {
                    UpdateStateStore.ClearPendingInstall(root);
                    Console.WriteLine($"Interrupted update finished: v{pending.ToVersion} is installed.");
                    pending = null;
                }
            }

            if (pending != null)
            {
                bool cacheValid = File.Exists(pending.InstallerPath) &&
                                  UpdateStateStore.VerifyFileSha256(pending.InstallerPath, pending.Sha256);

                Console.WriteLine($"Interrupted update: v{pending.FromVersion} -> v{pending.ToVersion}");
                if (!install)
                {
                    Console.WriteLine(cacheValid
                        ? "Run with --install to finish it from the cached installer."
                        : "The cached installer is missing. Run with --install to download it again.");
                    return 2;
                }

                if (cacheValid)
                {
                    Console.WriteLine($"Using the cached installer: {pending.InstallerPath}");
                    return await ApplyInstallerAsync(pending.InstallerPath, root, waitForRevit, ct)
                        .ConfigureAwait(false);
                }
                Console.WriteLine("The cached installer is missing or damaged; checking the manifest again.");
            }

            UpdateManifest manifest;
            try
            {
                Console.WriteLine($"Checking {manifestUrl}");
                manifest = await FetchManifestAsync(manifestUrl, title, currentVersion, ct);
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Update check cancelled.");
                return 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Could not read the update manifest: {ex.Message}");
                return 1;
            }

            AvailableUpdateInfo? available = ReleaseNotesSelector.EvaluateManifest(
                manifest, currentVersion, skippedVersion: null, DateTime.UtcNow);

            if (available == null)
            {
                Console.WriteLine($"Up to date: {manifest.LatestVersion} is the latest release.");
                return 0;
            }

            string size = available.SizeBytes > 0 ? $" ({FormatSize(available.SizeBytes)})" : string.Empty;
            Console.WriteLine($"Update available: {currentVersion} -> {available.Version}{size}");

            foreach (ReleaseEntry release in available.Releases)
            {
                string date = string.IsNullOrWhiteSpace(release.Date) ? string.Empty : $" ({release.Date})";
                Console.WriteLine($"  - {release.Version}{date}");
            }

            if (!install)
            {
                Console.WriteLine();
                Console.WriteLine("Run with --install to download and apply it:");
                Console.WriteLine("  RevitMCP.Cli.exe --update --install");
                return 2;
            }

            string installerPath;
            try
            {
                installerPath = await DownloadInstallerAsync(available, root, title, currentVersion, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Console.Error.WriteLine("Download cancelled.");
                return 1;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Download failed: {ex.Message}");
                return 1;
            }

            var marker = new PendingInstallRecord
            {
                FromVersion = currentVersion,
                ToVersion = available.Version,
                InstallerPath = installerPath,
                Sha256 = available.Sha256,
                StartedAtUtc = DateTime.UtcNow,
                Attempts = 1
            };

            return await ApplyInstallerAsync(installerPath, root, waitForRevit, ct, marker).ConfigureAwait(false);
        }

        private static async Task<int> ApplyInstallerAsync(
            string installerPath,
            string root,
            bool waitForRevit,
            CancellationToken ct,
            PendingInstallRecord? marker = null)
        {
            int[] revitPids = FindRevitProcesses();
            if (revitPids.Length > 0)
            {
                if (!waitForRevit)
                {
                    Console.Error.WriteLine(
                        $"Revit is running (PID {string.Join(", ", revitPids)}). Save your work and close Revit, " +
                        "then retry. Add --wait to wait for it to close automatically.");
                    return 3;
                }

                Console.WriteLine($"Waiting for Revit to close (PID {string.Join(", ", revitPids)})...");
                while ((revitPids = FindRevitProcesses()).Length > 0)
                {
                    await Task.Delay(2000, ct).ConfigureAwait(false);
                }
            }

            if (marker != null)
            {
                UpdateStateStore.SavePendingInstall(root, marker);
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = installerPath,
                    Arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART",
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Could not start the installer: {ex.Message}");
                Console.Error.WriteLine($"The verified installer is at {installerPath}");
                return 1;
            }

            Console.WriteLine($"Installer started: {installerPath}");
            Console.WriteLine("Restart your MCP client afterwards so it loads the new server and tool list.");
            return 0;
        }

        private static Task<UpdateManifest> FetchManifestAsync(
            string manifestUrl, string title, string currentVersion, CancellationToken ct)
        {
            return UpdateHttpClient.FetchManifestAsync(manifestUrl, $"{title}-Updater", currentVersion, ct);
        }

        private static async Task<string> DownloadInstallerAsync(
            AvailableUpdateInfo update, string root, string title, string currentVersion, CancellationToken ct)
        {
            string updatesDir = UpdateStateStore.GetUpdatesDirectory(root);
            string fileName = string.IsNullOrWhiteSpace(update.InstallerFile)
                ? $"RevitMCP-Setup-{update.Version}.exe"
                : Path.GetFileName(update.InstallerFile);

            long nextReport = -1;
            long reportStep = 0;
            bool printedDownload = false;

            string finalPath = await UpdateHttpClient.DownloadInstallerAsync(
                update,
                updatesDir,
                $"{title}-Updater",
                currentVersion,
                requireSha256: true,
                onUsingCached: cached => Console.WriteLine($"Using the cached installer: {cached}"),
                onProgress: p =>
                {
                    if (p.IsVerifying)
                    {
                        if (printedDownload) Console.WriteLine();
                        Console.WriteLine("Verifying SHA-256...");
                        return;
                    }

                    if (!printedDownload)
                    {
                        Console.WriteLine($"Downloading {fileName}...");
                        reportStep = Math.Max(p.TotalBytes / 10, 1);
                        nextReport = reportStep;
                        printedDownload = true;
                    }

                    if (p.BytesReceived >= nextReport)
                    {
                        PrintProgress(p.BytesReceived, p.TotalBytes);
                        nextReport += reportStep;
                    }
                },
                ct: ct).ConfigureAwait(false);

            return finalPath;
        }

        private static void PrintProgress(long received, long total)
        {
            if (total <= 0)
            {
                Console.Write($"\r{FormatSize(received)}");
                return;
            }

            double percent = Math.Min(100.0, received * 100.0 / total);
            Console.Write($"\r{percent.ToString("0", CultureInfo.InvariantCulture)}%  {FormatSize(received)} / {FormatSize(total)}");
        }

        public static string FormatSize(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return $"{kb.ToString("0.0", CultureInfo.InvariantCulture)} KB";
            double mb = kb / 1024.0;
            return mb < 1024
                ? $"{mb.ToString("0.0", CultureInfo.InvariantCulture)} MB"
                : $"{(mb / 1024.0).ToString("0.00", CultureInfo.InvariantCulture)} GB";
        }

        internal static int[] FindRevitProcesses() => RevitProcessProbe.FindRevitProcessIds();
    }
}
