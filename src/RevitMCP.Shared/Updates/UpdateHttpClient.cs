using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace RevitMCP.Shared.Updates
{
    public sealed class UpdateDownloadProgress
    {
        public long BytesReceived { get; set; }
        public long TotalBytes { get; set; }
        public bool IsVerifying { get; set; }
    }

    public static class RevitProcessProbe
    {
        public static int[] FindRevitProcessIds()
        {
            try
            {
                return Process.GetProcessesByName("Revit")
                    .Select(p =>
                    {
                        int id = p.Id;
                        try { p.Dispose(); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("UpdateHttpClient", caughtEx); }
                        return id;
                    })
                    .OrderBy(id => id)
                    .ToArray();
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("UpdateHttpClient", caughtEx);
                return Array.Empty<int>();
            }
        }

        public static int CountRunningRevitProcesses()
        {
            return FindRevitProcessIds().Length;
        }
    }

    public static class UpdateHttpClient
    {
        public const string DefaultManifestUrl =
            "https://github.com/DraftCodeLab/revit-mcp/releases/latest/download/update-manifest.json";

        public static string SanitizeToken(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "1.0.0";

            char[] chars = raw!.Trim().ToCharArray();
            for (int i = 0; i < chars.Length; i++)
            {
                char c = chars[i];
                if (!char.IsLetterOrDigit(c) && c != '.' && c != '-' && c != '_')
                {
                    chars[i] = '_';
                }
            }
            return new string(chars);
        }

        public static async Task<UpdateManifest> FetchManifestAsync(
            string manifestUrl,
            string userAgentProduct,
            string currentVersion,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(manifestUrl))
                throw new InvalidOperationException("Update manifestUrl is not configured.");

            using (var handler = new HttpClientHandler { AllowAutoRedirect = true })
            using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) })
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd(
                    $"{SanitizeToken(userAgentProduct)}/{SanitizeToken(currentVersion)}");
                client.DefaultRequestHeaders.CacheControl = new CacheControlHeaderValue { NoCache = true };

                using (HttpResponseMessage response = await client.GetAsync(manifestUrl, ct).ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();
                    string json = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                    UpdateManifest? manifest = JsonSerializer.Deserialize<UpdateManifest>(json, UpdateStateStore.JsonOptions);
                    if (manifest == null || string.IsNullOrWhiteSpace(manifest.LatestVersion))
                    {
                        throw new InvalidDataException("The update manifest is empty or malformed.");
                    }
                    return manifest;
                }
            }
        }

        public static async Task<string> DownloadInstallerAsync(
            AvailableUpdateInfo update,
            string updatesDir,
            string userAgentProduct,
            string currentVersion,
            bool requireSha256,
            Action<UpdateDownloadProgress>? onProgress,
            Action<string>? onUsingCached,
            CancellationToken ct)
        {
            if (update == null) throw new ArgumentNullException(nameof(update));
            if (string.IsNullOrWhiteSpace(update.InstallerUrl))
                throw new InvalidOperationException("Update manifest does not contain an installer URL.");

            Directory.CreateDirectory(updatesDir);
            string fileName = string.IsNullOrWhiteSpace(update.InstallerFile)
                ? $"RevitMCP-Setup-{update.Version}.exe"
                : Path.GetFileName(update.InstallerFile);

            string finalPath = Path.Combine(updatesDir, fileName);
            string partPath = finalPath + ".part";

            if (File.Exists(finalPath) && !string.IsNullOrWhiteSpace(update.Sha256))
            {
                try
                {
                    if (UpdateStateStore.VerifyFileSha256(finalPath, update.Sha256))
                    {
                        onUsingCached?.Invoke(finalPath);
                        return finalPath;
                    }
                }
                catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("UpdateHttpClient", caughtEx); }
            }

            if (File.Exists(partPath))
            {
                try { File.Delete(partPath); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("UpdateHttpClient", caughtEx); }
            }

            using (var handler = new HttpClientHandler { AllowAutoRedirect = true })
            using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) })
            {
                client.DefaultRequestHeaders.UserAgent.ParseAdd(
                    $"{SanitizeToken(userAgentProduct)}/{SanitizeToken(currentVersion)}");

                using (HttpResponseMessage response = await client
                    .GetAsync(update.InstallerUrl, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false))
                {
                    response.EnsureSuccessStatusCode();

                    long totalBytes = response.Content.Headers.ContentLength ?? update.SizeBytes;
                    using (Stream httpStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                    using (var fileStream = new FileStream(
                        partPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                    {
                        byte[] buffer = new byte[65536];
                        long totalRead = 0;
                        int bytesRead;
                        while ((bytesRead = await httpStream.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                        {
                            await fileStream.WriteAsync(buffer, 0, bytesRead, ct).ConfigureAwait(false);
                            totalRead += bytesRead;
                            onProgress?.Invoke(new UpdateDownloadProgress
                            {
                                BytesReceived = totalRead,
                                TotalBytes = totalBytes,
                                IsVerifying = false
                            });
                        }
                    }
                }
            }

            onProgress?.Invoke(new UpdateDownloadProgress
            {
                BytesReceived = update.SizeBytes,
                TotalBytes = update.SizeBytes,
                IsVerifying = true
            });

            if ((requireSha256 || !string.IsNullOrWhiteSpace(update.Sha256)) &&
                !UpdateStateStore.VerifyFileSha256(partPath, update.Sha256))
            {
                try { File.Delete(partPath); } catch (Exception caughtEx) { RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("UpdateHttpClient", caughtEx); }
                throw new InvalidDataException("SHA-256 verification failed. The downloaded installer was deleted.");
            }

            if (File.Exists(finalPath)) File.Delete(finalPath);
            File.Move(partPath, finalPath);
            return finalPath;
        }
    }
}
