using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Shared.Setup
{
    public enum AiClientStatus
    {
        NotInstalled,
        NotConnected,
        Connected
    }

    public enum AiClientConfigFormat
    {
        McpServersJson,
        VsCodeServersJson,
        OpenCodeJson,
        CodexToml,
        DshCordisYaml
    }

    public sealed class AiClientEnvironment
    {
        public string UserProfile { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        public string AppData { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        public string LocalAppData { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    }

    public sealed class AiClientDescriptor
    {
        public string Id { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public string ConfigPath { get; set; } = string.Empty;
        public string DetectPath { get; set; } = string.Empty;
        public AiClientConfigFormat Format { get; set; }
    }

    public sealed class AiClientDetectionResult
    {
        public AiClientDescriptor Client { get; set; } = new AiClientDescriptor();
        public AiClientStatus Status { get; set; }
        public string? ConfiguredCommand { get; set; }
        public string? ExistingEntryKey { get; set; }
    }

    public sealed class AiClientOperationResult
    {
        public bool Success { get; set; }
        public string ClientId { get; set; } = string.Empty;
        public string ConfigPath { get; set; } = string.Empty;
        public string? BackupPath { get; set; }
        public string? ErrorMessage { get; set; }
    }

    /// <summary>
    /// Detects installed AI clients and safely registers/unregisters Revit MCP in their config files (#5).
    /// Supports JSON (mcpServers, VS Code servers, OpenCode), TOML (Codex), and YAML (DSH).
    /// </summary>
    public sealed class AiClientConfigRegistrar
    {
        public const string DefaultServerName = "Revit-MCP";

        private static readonly IReadOnlyDictionary<AiClientConfigFormat, IMcpConfigFormatCodec> Codecs =
            new Dictionary<AiClientConfigFormat, IMcpConfigFormatCodec>
            {
                [AiClientConfigFormat.McpServersJson] = new McpServersJsonCodec(isVsCode: false),
                [AiClientConfigFormat.VsCodeServersJson] = new McpServersJsonCodec(isVsCode: true),
                [AiClientConfigFormat.OpenCodeJson] = new OpenCodeJsonCodec(),
                [AiClientConfigFormat.CodexToml] = new CodexTomlConfigCodec(),
                [AiClientConfigFormat.DshCordisYaml] = new DshCordisYamlConfigCodec()
            };

        private readonly AiClientEnvironment _env;
        private readonly string _serverName;

        public AiClientConfigRegistrar(AiClientEnvironment? env = null, string serverName = DefaultServerName)
        {
            _env = env ?? new AiClientEnvironment();
            _serverName = string.IsNullOrWhiteSpace(serverName) ? DefaultServerName : serverName.Trim();
        }

        public IReadOnlyList<AiClientDescriptor> GetSupportedClients()
        {
            var (antigravityConfigPath, antigravityDetectPath) = ResolveAntigravityPaths();

            return new List<AiClientDescriptor>
            {
                new AiClientDescriptor { Id = "claude-desktop", DisplayName = "Claude Desktop", ConfigPath = Path.Combine(_env.AppData, "Claude", "claude_desktop_config.json"), DetectPath = Path.Combine(_env.AppData, "Claude"), Format = AiClientConfigFormat.McpServersJson },
                new AiClientDescriptor { Id = "claude-code", DisplayName = "Claude Code", ConfigPath = Path.Combine(_env.UserProfile, ".claude.json"), DetectPath = Path.Combine(_env.UserProfile, ".claude"), Format = AiClientConfigFormat.McpServersJson },
                new AiClientDescriptor { Id = "cursor", DisplayName = "Cursor", ConfigPath = Path.Combine(_env.UserProfile, ".cursor", "mcp.json"), DetectPath = Path.Combine(_env.UserProfile, ".cursor"), Format = AiClientConfigFormat.McpServersJson },
                new AiClientDescriptor { Id = "antigravity", DisplayName = "Antigravity", ConfigPath = antigravityConfigPath, DetectPath = antigravityDetectPath, Format = AiClientConfigFormat.McpServersJson },
                new AiClientDescriptor { Id = "windsurf", DisplayName = "Windsurf", ConfigPath = Path.Combine(_env.UserProfile, ".codeium", "windsurf", "mcp_config.json"), DetectPath = Path.Combine(_env.UserProfile, ".codeium", "windsurf"), Format = AiClientConfigFormat.McpServersJson },
                new AiClientDescriptor { Id = "gemini-cli", DisplayName = "Gemini CLI", ConfigPath = Path.Combine(_env.UserProfile, ".gemini", "settings.json"), DetectPath = Path.Combine(_env.UserProfile, ".gemini"), Format = AiClientConfigFormat.McpServersJson },
                new AiClientDescriptor { Id = "vscode", DisplayName = "VS Code (Copilot)", ConfigPath = Path.Combine(_env.AppData, "Code", "User", "mcp.json"), DetectPath = Path.Combine(_env.AppData, "Code", "User"), Format = AiClientConfigFormat.VsCodeServersJson },
                new AiClientDescriptor { Id = "opencode", DisplayName = "OpenCode", ConfigPath = Path.Combine(_env.UserProfile, ".config", "opencode", "opencode.json"), DetectPath = Path.Combine(_env.UserProfile, ".config", "opencode"), Format = AiClientConfigFormat.OpenCodeJson },
                new AiClientDescriptor { Id = "codex", DisplayName = "Codex (OpenAI)", ConfigPath = Path.Combine(_env.UserProfile, ".codex", "config.toml"), DetectPath = Path.Combine(_env.UserProfile, ".codex"), Format = AiClientConfigFormat.CodexToml },
                new AiClientDescriptor { Id = "dsh", DisplayName = "DSH", ConfigPath = Path.Combine(_env.UserProfile, ".dsh", "profiles", "desktop", "cordis.patch.yml"), DetectPath = Path.Combine(_env.UserProfile, ".dsh", "profiles", "desktop"), Format = AiClientConfigFormat.DshCordisYaml }
            };
        }

        private (string ConfigPath, string DetectPath) ResolveAntigravityPaths()
        {
            string v2Dir = Path.Combine(_env.UserProfile, ".gemini", "config");
            string v2Config = Path.Combine(v2Dir, "mcp_config.json");
            if (File.Exists(v2Config) || Directory.Exists(v2Dir))
            {
                return (v2Config, v2Dir);
            }

            string v1Dir = Path.Combine(_env.UserProfile, ".gemini", "antigravity");
            string v1Config = Path.Combine(v1Dir, "mcp_config.json");
            if (File.Exists(v1Config) || Directory.Exists(v1Dir))
            {
                return (v1Config, v1Dir);
            }

            return (v2Config, v2Dir);
        }

        public static string ResolveCliExecutablePath(AiClientEnvironment? env = null)
        {
            AiClientEnvironment e = env ?? new AiClientEnvironment();
            string installed = Path.Combine(e.LocalAppData, McpStorageContext.McpName, "bin", "cli", "RevitMCP.Cli.exe");
            if (File.Exists(installed)) return installed;

            string defaultInstalled = Path.Combine(e.LocalAppData, "RevitMCP", "bin", "cli", "RevitMCP.Cli.exe");
            return File.Exists(defaultInstalled) ? defaultInstalled : installed;
        }

        public List<AiClientDetectionResult> DetectAll() => GetSupportedClients().Select(Detect).ToList();

        public AiClientDetectionResult Detect(AiClientDescriptor client)
        {
            bool configExists = File.Exists(client.ConfigPath);
            if (!configExists && !Directory.Exists(client.DetectPath))
            {
                return new AiClientDetectionResult { Client = client, Status = AiClientStatus.NotInstalled };
            }

            if (!configExists)
            {
                return new AiClientDetectionResult { Client = client, Status = AiClientStatus.NotConnected };
            }

            try
            {
                string content = File.ReadAllText(client.ConfigPath, Encoding.UTF8);
                if (Codecs.TryGetValue(client.Format, out IMcpConfigFormatCodec? codec) &&
                    codec.TryFindExisting(content, _serverName, out string? key, out string? cmd))
                {
                    return new AiClientDetectionResult
                    {
                        Client = client,
                        Status = AiClientStatus.Connected,
                        ExistingEntryKey = key,
                        ConfiguredCommand = cmd
                    };
                }
            }
            catch (Exception caughtEx)
            {
                ExceptionTrace.Log(nameof(AiClientConfigRegistrar), caughtEx);
            }

            return new AiClientDetectionResult { Client = client, Status = AiClientStatus.NotConnected };
        }

        public AiClientOperationResult Connect(string clientId, string cliExecutablePath)
        {
            AiClientDescriptor? client = FindClient(clientId);
            return client == null
                ? new AiClientOperationResult { Success = false, ClientId = clientId, ErrorMessage = $"Unknown AI client '{clientId}'." }
                : Connect(client, cliExecutablePath);
        }

        public AiClientOperationResult Connect(AiClientDescriptor client, string cliExecutablePath)
        {
            if (string.IsNullOrWhiteSpace(cliExecutablePath))
            {
                return new AiClientOperationResult { Success = false, ClientId = client.Id, ConfigPath = client.ConfigPath, ErrorMessage = "CLI executable path is empty." };
            }

            try
            {
                string? dir = Path.GetDirectoryName(client.ConfigPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                string? backupPath = null;
                string existingContent = string.Empty;
                if (File.Exists(client.ConfigPath))
                {
                    existingContent = File.ReadAllText(client.ConfigPath, Encoding.UTF8);
                    backupPath = client.ConfigPath + ".revitmcp.bak";
                    File.Copy(client.ConfigPath, backupPath, overwrite: true);
                }

                IMcpConfigFormatCodec codec = GetCodec(client.Format);
                string updated = codec.Upsert(existingContent, _serverName, cliExecutablePath);
                File.WriteAllText(client.ConfigPath, updated, new UTF8Encoding(false));

                return new AiClientOperationResult { Success = true, ClientId = client.Id, ConfigPath = client.ConfigPath, BackupPath = backupPath };
            }
            catch (Exception ex)
            {
                return new AiClientOperationResult { Success = false, ClientId = client.Id, ConfigPath = client.ConfigPath, ErrorMessage = ex.Message };
            }
        }

        public AiClientOperationResult Disconnect(string clientId)
        {
            AiClientDescriptor? client = FindClient(clientId);
            return client == null
                ? new AiClientOperationResult { Success = false, ClientId = clientId, ErrorMessage = $"Unknown AI client '{clientId}'." }
                : Disconnect(client);
        }

        public AiClientOperationResult Disconnect(AiClientDescriptor client)
        {
            if (!File.Exists(client.ConfigPath))
            {
                return new AiClientOperationResult { Success = true, ClientId = client.Id, ConfigPath = client.ConfigPath };
            }

            try
            {
                string existingContent = File.ReadAllText(client.ConfigPath, Encoding.UTF8);
                string backupPath = client.ConfigPath + ".revitmcp.bak";
                File.Copy(client.ConfigPath, backupPath, overwrite: true);

                string updated = Codecs.TryGetValue(client.Format, out IMcpConfigFormatCodec? codec)
                    ? codec.Remove(existingContent, _serverName)
                    : existingContent;

                File.WriteAllText(client.ConfigPath, updated, new UTF8Encoding(false));
                return new AiClientOperationResult { Success = true, ClientId = client.Id, ConfigPath = client.ConfigPath, BackupPath = backupPath };
            }
            catch (Exception ex)
            {
                return new AiClientOperationResult { Success = false, ClientId = client.Id, ConfigPath = client.ConfigPath, ErrorMessage = ex.Message };
            }
        }

        private AiClientDescriptor? FindClient(string clientId) =>
            GetSupportedClients().FirstOrDefault(c => string.Equals(c.Id, clientId, StringComparison.OrdinalIgnoreCase));

        private static IMcpConfigFormatCodec GetCodec(AiClientConfigFormat format) =>
            Codecs.TryGetValue(format, out IMcpConfigFormatCodec? codec)
                ? codec
                : throw new NotSupportedException($"Unsupported format: {format}");
    }
}
