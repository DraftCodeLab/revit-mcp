using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Client;
using RevitMCP.Cli.Mcp.Tools;
using RevitMCP.Cli.Routing;
using RevitMCP.Shared.Knowledge;
using RevitMCP.Shared.ModelFiles;
using RevitMCP.Shared.Protocol;
using RevitMCP.Shared.Session;
using Xunit;

namespace RevitMCP.Tests
{
    public class OpenDocumentGuardTests
    {
        private const int SectorSize = 512;
        private const int MiniSectorSize = 64;

        private sealed class FakeSessionRouter : IRevitSessionRouter
        {
            private readonly List<RevitSessionInfo> _sessions;
            private readonly int? _targetPid;

            public bool GetClientCalled { get; private set; }

            public FakeSessionRouter(List<RevitSessionInfo> sessions, int? targetPid = null)
            {
                _sessions = sessions;
                _targetPid = targetPid;
            }

            public IDisposable UseInstance(int pid) => new NoopDisposable();
            public void SelectInstance(int pid) { }
            public List<RevitSessionInfo> GetActiveSessions() => _sessions;

            public RevitSessionInfo? TryGetTargetSession()
            {
                if (_targetPid.HasValue)
                {
                    return _sessions.Find(s => s.ProcessId == _targetPid.Value);
                }

                return _sessions.Count == 1 ? _sessions[0] : null;
            }

            public Task<RevitMcpClient> GetClientAsync(CancellationToken cancellationToken = default)
            {
                GetClientCalled = true;
                throw new InvalidOperationException("GetClientAsync should not have been called.");
            }

            public void Dispose() { }

            private sealed class NoopDisposable : IDisposable
            {
                public void Dispose() { }
            }
        }

        private static McpToolContext CreateContext(IRevitSessionRouter router)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "revitmcp-guard-tests-" + Guid.NewGuid().ToString("N"));
            return new McpToolContext(
                router,
                new AgentKnowledgeManager(tempDir),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        }

        private static JsonNode ResultPayload(JsonRpcResponse response)
        {
            object result = response.Result ?? throw new InvalidOperationException("Response has no result.");
            return JsonNode.Parse(JsonSerializer.Serialize(result, result.GetType()))!;
        }

        [Fact]
        public void Matcher_MatchesNonWorksharedFileInBackgroundTab()
        {
            var sessions = new List<RevitSessionInfo>
            {
                new RevitSessionInfo
                {
                    ProcessId = 1001,
                    RevitVersion = "2024",
                    ActiveDocumentTitle = "ActiveDoc",
                    ActiveDocumentPath = @"C:\Models\ActiveDoc.rvt",
                    OpenDocuments = new List<SessionOpenDocumentInfo>
                    {
                        new SessionOpenDocumentInfo
                        {
                            Title = "ActiveDoc",
                            PathName = @"C:\Models\ActiveDoc.rvt",
                            IsActive = true,
                            WorksharingRole = "non_workshared"
                        },
                        new SessionOpenDocumentInfo
                        {
                            Title = "House",
                            PathName = @"C:\Models\House.rvt",
                            IsActive = false,
                            WorksharingRole = "non_workshared"
                        }
                    }
                }
            };

            OpenDocumentMatch? match = OpenDocumentMatcher.FindMatch(sessions, @"C:\Models\House.rvt");

            Assert.NotNull(match);
            Assert.Equal(1001, match!.Session.ProcessId);
            Assert.Equal("House", match.Document.Title);
            Assert.False(match.Document.IsActive);
            Assert.Equal("file_path", match.MatchedBy);
        }

        [Fact]
        public void Matcher_MatchesLocalCopyWhenOpeningCentralModel()
        {
            var sessions = new List<RevitSessionInfo>
            {
                new RevitSessionInfo
                {
                    ProcessId = 2001,
                    RevitVersion = "2024",
                    OpenDocuments = new List<SessionOpenDocumentInfo>
                    {
                        new SessionOpenDocumentInfo
                        {
                            Title = "Tower_Ivan",
                            PathName = @"C:\Local\Tower_Ivan.rvt",
                            IsActive = true,
                            IsWorkshared = true,
                            WorksharingRole = "local",
                            CentralModelPath = @"\\server\projects\Tower.rvt"
                        }
                    }
                }
            };

            var centralInfo = new ModelFileInfo
            {
                FilePath = @"\\server\projects\Tower.rvt",
                IsWorkshared = true,
                WorksharingRole = "central",
                CentralModelPath = @"\\server\projects\Tower.rvt"
            };

            OpenDocumentMatch? matchWithInfo = OpenDocumentMatcher.FindMatch(sessions, @"\\server\projects\Tower.rvt", centralInfo);
            Assert.NotNull(matchWithInfo);
            Assert.Equal(2001, matchWithInfo!.Session.ProcessId);
            Assert.Equal("central_model_path", matchWithInfo.MatchedBy);
            Assert.Equal(@"\\server\projects\Tower.rvt", matchWithInfo.MatchedCentralModelPath);

            // Also matches even when BasicFileInfo could not be read from the central file.
            OpenDocumentMatch? matchWithoutInfo = OpenDocumentMatcher.FindMatch(sessions, @"\\server\projects\Tower.rvt", null);
            Assert.NotNull(matchWithoutInfo);
            Assert.Equal("central_model_path", matchWithoutInfo!.MatchedBy);
        }

        [Fact]
        public void Matcher_MatchesLocalCopyWhenOpeningAnotherLocalCopyOfSameCentral()
        {
            var sessions = new List<RevitSessionInfo>
            {
                new RevitSessionInfo
                {
                    ProcessId = 2001,
                    RevitVersion = "2024",
                    OpenDocuments = new List<SessionOpenDocumentInfo>
                    {
                        new SessionOpenDocumentInfo
                        {
                            Title = "Tower_Ivan",
                            PathName = @"C:\Local\Tower_Ivan.rvt",
                            IsActive = true,
                            IsWorkshared = true,
                            WorksharingRole = "local",
                            CentralModelPath = @"R:\Central\Tower.rvt"
                        }
                    }
                }
            };

            var otherLocalInfo = new ModelFileInfo
            {
                FilePath = @"D:\OtherLocal\Tower_Petya.rvt",
                IsWorkshared = true,
                WorksharingRole = "local",
                CentralModelPath = @"R:\Central\Tower.rvt"
            };

            OpenDocumentMatch? match = OpenDocumentMatcher.FindMatch(sessions, @"D:\OtherLocal\Tower_Petya.rvt", otherLocalInfo);
            Assert.NotNull(match);
            Assert.Equal("central_model_path", match!.MatchedBy);
            Assert.Equal("Tower_Ivan", match.Document.Title);
        }

        [Fact]
        public void Matcher_MatchesOpenCentralWhenOpeningLocalCopy()
        {
            var sessions = new List<RevitSessionInfo>
            {
                new RevitSessionInfo
                {
                    ProcessId = 2001,
                    RevitVersion = "2024",
                    OpenDocuments = new List<SessionOpenDocumentInfo>
                    {
                        new SessionOpenDocumentInfo
                        {
                            Title = "Tower",
                            PathName = @"R:\Central\Tower.rvt",
                            IsActive = true,
                            IsWorkshared = true,
                            WorksharingRole = "central",
                            CentralModelPath = @"R:\Central\Tower.rvt"
                        }
                    }
                }
            };

            var localInfo = new ModelFileInfo
            {
                FilePath = @"C:\Local\Tower_Ivan.rvt",
                IsWorkshared = true,
                WorksharingRole = "local",
                CentralModelPath = @"R:\Central\Tower.rvt"
            };

            OpenDocumentMatch? match = OpenDocumentMatcher.FindMatch(sessions, @"C:\Local\Tower_Ivan.rvt", localInfo);
            Assert.NotNull(match);
            Assert.Equal("central_model_path", match!.MatchedBy);
        }

        [Fact]
        public void Matcher_DoesNotBlockCentralWhenOnlyDetachedCopyIsOpen()
        {
            var sessions = new List<RevitSessionInfo>
            {
                new RevitSessionInfo
                {
                    ProcessId = 2001,
                    RevitVersion = "2024",
                    OpenDocuments = new List<SessionOpenDocumentInfo>
                    {
                        new SessionOpenDocumentInfo
                        {
                            Title = "Tower_detached",
                            PathName = @"C:\Scratch\Tower_detached.rvt",
                            IsActive = true,
                            IsWorkshared = true,
                            IsDetached = true,
                            WorksharingRole = "detached",
                            CentralModelPath = null
                        }
                    }
                }
            };

            var centralInfo = new ModelFileInfo
            {
                FilePath = @"R:\Central\Tower.rvt",
                IsWorkshared = true,
                WorksharingRole = "central",
                CentralModelPath = @"R:\Central\Tower.rvt"
            };

            // Opening the central model is allowed because the open document is detached.
            Assert.Null(OpenDocumentMatcher.FindMatch(sessions, @"R:\Central\Tower.rvt", centralInfo));

            // Reopening the saved detached file itself IS still matched by file path.
            OpenDocumentMatch? savedDetachedMatch = OpenDocumentMatcher.FindMatch(sessions, @"C:\Scratch\Tower_detached.rvt");
            Assert.NotNull(savedDetachedMatch);
            Assert.Equal("file_path", savedDetachedMatch!.MatchedBy);
        }

        [Fact]
        public void Matcher_AllowsDifferentModelsAndFallsBackToActiveDocumentPath()
        {
            var sessions = new List<RevitSessionInfo>
            {
                new RevitSessionInfo
                {
                    ProcessId = 3001,
                    RevitVersion = "2025",
                    ActiveDocumentTitle = "AR",
                    ActiveDocumentPath = @"C:\Projects\AR.rvt"
                    // OpenDocuments intentionally empty (legacy session JSON fallback)
                }
            };

            Assert.Null(OpenDocumentMatcher.FindMatch(sessions, @"C:\Projects\KR.rvt"));

            OpenDocumentMatch? fallbackMatch = OpenDocumentMatcher.FindMatch(sessions, @"C:\Projects\AR.rvt");
            Assert.NotNull(fallbackMatch);
            Assert.Equal(3001, fallbackMatch!.Session.ProcessId);
            Assert.Equal("file_path", fallbackMatch.MatchedBy);
        }

        [Fact]
        public async Task ManageDocumentsTool_BlocksOpeningFileAlreadyOpenInAnotherRevitInstance()
        {
            var sessions = new List<RevitSessionInfo>
            {
                new RevitSessionInfo
                {
                    ProcessId = 1001,
                    RevitVersion = "2024",
                    ActiveDocumentTitle = "Tower_Ivan",
                    ActiveDocumentPath = @"C:\Local\Tower_Ivan.rvt",
                    OpenDocuments = new List<SessionOpenDocumentInfo>
                    {
                        new SessionOpenDocumentInfo
                        {
                            Title = "Tower_Ivan",
                            PathName = @"C:\Local\Tower_Ivan.rvt",
                            IsActive = true,
                            IsWorkshared = true,
                            WorksharingRole = "local",
                            CentralModelPath = @"R:\Central\Tower.rvt"
                        }
                    }
                },
                new RevitSessionInfo
                {
                    ProcessId = 1002,
                    RevitVersion = "2024",
                    IsDocumentOpen = false
                }
            };

            var router = new FakeSessionRouter(sessions, targetPid: 1002);
            var tool = new ManageDocumentsTool();

            var response = await tool.ExecuteAsync(
                CreateContext(router),
                1,
                JsonNode.Parse("{\"actionSummary\":\"Open model\",\"action\":\"open\",\"filePath\":\"R:\\\\Central\\\\Tower.rvt\",\"detachMode\":\"preserve_worksets\"}"),
                CancellationToken.None);

            Assert.False(router.GetClientCalled);

            var payload = ResultPayload(response);
            Assert.True(payload["isError"]!.GetValue<bool>());

            var body = JsonNode.Parse(payload["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
            Assert.False(body["success"]!.GetValue<bool>());
            Assert.Equal("DOCUMENT_ALREADY_OPEN", body["errorCode"]!.GetValue<string>());
            string message = body["message"]!.GetValue<string>();
            Assert.Contains("1001", message);
            Assert.Contains("Tower_Ivan", message);
            Assert.Contains("not allowed", message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task ManageDocumentsTool_BlocksReopeningDocumentInSameRevitInstanceAndSuggestsActivate()
        {
            var sessions = new List<RevitSessionInfo>
            {
                new RevitSessionInfo
                {
                    ProcessId = 1001,
                    RevitVersion = "2024",
                    ActiveDocumentTitle = "Other",
                    ActiveDocumentPath = @"C:\Models\Other.rvt",
                    OpenDocuments = new List<SessionOpenDocumentInfo>
                    {
                        new SessionOpenDocumentInfo
                        {
                            Title = "Other",
                            PathName = @"C:\Models\Other.rvt",
                            IsActive = true
                        },
                        new SessionOpenDocumentInfo
                        {
                            Title = "TargetModel",
                            PathName = @"C:\Models\TargetModel.rvt",
                            IsActive = false
                        }
                    }
                }
            };

            var router = new FakeSessionRouter(sessions, targetPid: 1001);
            var tool = new ManageDocumentsTool();

            var response = await tool.ExecuteAsync(
                CreateContext(router),
                2,
                JsonNode.Parse("{\"actionSummary\":\"Open target\",\"action\":\"open\",\"filePath\":\"C:\\\\Models\\\\TargetModel.rvt\"}"),
                CancellationToken.None);

            Assert.False(router.GetClientCalled);

            var payload = ResultPayload(response);
            Assert.True(payload["isError"]!.GetValue<bool>());

            var body = JsonNode.Parse(payload["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
            Assert.Equal("DOCUMENT_ALREADY_OPEN", body["errorCode"]!.GetValue<string>());
            Assert.Contains("action='activate'", body["message"]!.GetValue<string>());
            Assert.Contains("TargetModel", body["message"]!.GetValue<string>());
        }

        [Fact]
        public async Task InspectModelFileTool_ReportsAlreadyOpenWhenLocalCopyOfCentralIsOpen()
        {
            string tempCentral = WriteTempModel(
                "Author: Autodesk Revit\r\nWorksharing: Central\r\nCentral Model Path: {SELF}\r\nFormat: 2024\r\nBuild: 20240101_1100(x64)\r\n");

            try
            {
                var sessions = new List<RevitSessionInfo>
                {
                    new RevitSessionInfo
                    {
                        ProcessId = 4444,
                        RevitVersion = "2024",
                        ActiveDocumentTitle = "Model_User",
                        ActiveDocumentPath = @"C:\Local\Model_User.rvt",
                        OpenDocuments = new List<SessionOpenDocumentInfo>
                        {
                            new SessionOpenDocumentInfo
                            {
                                Title = "Model_User",
                                PathName = @"C:\Local\Model_User.rvt",
                                IsActive = true,
                                IsWorkshared = true,
                                WorksharingRole = "local",
                                CentralModelPath = tempCentral
                            }
                        }
                    }
                };

                var router = new FakeSessionRouter(sessions);
                var tool = new InspectModelFileTool();

                var response = await tool.ExecuteAsync(
                    CreateContext(router),
                    3,
                    JsonNode.Parse(JsonSerializer.Serialize(new { filePath = tempCentral })),
                    CancellationToken.None);

                var payload = ResultPayload(response);
                Assert.False(payload["isError"]!.GetValue<bool>());

                var body = JsonNode.Parse(payload["content"]![0]!["text"]!.GetValue<string>())!.AsObject();
                Assert.Equal("already_open", body["recommendation"]!.GetValue<string>());
                Assert.Equal(4444, body["matchingRunningProcessId"]!.GetValue<int>());
                Assert.Equal(4444, body["alreadyOpenIn"]!["processId"]!.GetValue<int>());
                Assert.Equal("central_model_path", body["alreadyOpenIn"]!["matchedBy"]!.GetValue<string>());
                Assert.Contains("ALREADY OPEN", body["message"]!.GetValue<string>());
                Assert.DoesNotContain("createLocal=true", body["message"]!.GetValue<string>());
            }
            finally
            {
                File.Delete(tempCentral);
            }
        }

        private static string WriteTempModel(string bodyTemplate)
        {
            string path = Path.Combine(Path.GetTempPath(), "revitmcp-guard-" + Guid.NewGuid().ToString("N") + ".rvt");
            string body = bodyTemplate.Replace("{SELF}", path);
            byte[] preamble = { 0x0E, 0x00, 0x00, 0x00 };
            byte[] text = Encoding.Unicode.GetBytes(body);
            byte[] payload = new byte[preamble.Length + text.Length];
            Array.Copy(preamble, payload, preamble.Length);
            Array.Copy(text, 0, payload, preamble.Length, text.Length);

            File.WriteAllBytes(path, BuildMiniCompoundFile("BasicFileInfo", payload));
            return path;
        }

        private static byte[] BuildMiniCompoundFile(string streamName, byte[] payload)
        {
            byte[] file = new byte[SectorSize * 5];
            byte[] signature = { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 };
            Array.Copy(signature, file, signature.Length);
            BitConverter.GetBytes((ushort)0x003E).CopyTo(file, 0x18);
            BitConverter.GetBytes((ushort)0x0003).CopyTo(file, 0x1A);
            BitConverter.GetBytes((ushort)0xFFFE).CopyTo(file, 0x1C);
            BitConverter.GetBytes((ushort)9).CopyTo(file, 0x1E);
            BitConverter.GetBytes((ushort)6).CopyTo(file, 0x20);
            BitConverter.GetBytes(1).CopyTo(file, 0x2C);
            BitConverter.GetBytes(1).CopyTo(file, 0x30);
            BitConverter.GetBytes(4096).CopyTo(file, 0x38);
            BitConverter.GetBytes(2).CopyTo(file, 0x3C);
            BitConverter.GetBytes(1).CopyTo(file, 0x40);
            BitConverter.GetBytes(-2).CopyTo(file, 0x44);
            BitConverter.GetBytes(0).CopyTo(file, 0x48);
            for (int i = 0; i < 109; i++)
            {
                BitConverter.GetBytes(i == 0 ? 0 : -1).CopyTo(file, 0x4C + (i * 4));
            }

            int fatOffset = SectorSize;
            BitConverter.GetBytes(unchecked((int)0xFFFFFFFD)).CopyTo(file, fatOffset);
            for (int i = 1; i < 128; i++)
            {
                BitConverter.GetBytes(-1).CopyTo(file, fatOffset + (i * 4));
            }

            byte[] directory = new byte[SectorSize];
            WriteDirectoryEntry(directory, 0, "Root Entry", 5, 3, SectorSize);
            WriteDirectoryEntry(directory, 1, streamName, 2, 0, payload.Length);
            Array.Copy(directory, 0, file, SectorSize * 2, directory.Length);

            int miniFatOffset = SectorSize * 3;
            int miniSectors = (payload.Length + MiniSectorSize - 1) / MiniSectorSize;
            for (int i = 0; i < 128; i++)
            {
                BitConverter.GetBytes(-1).CopyTo(file, miniFatOffset + (i * 4));
            }
            for (int i = 0; i < miniSectors; i++)
            {
                BitConverter.GetBytes(i == miniSectors - 1 ? -2 : i + 1).CopyTo(file, miniFatOffset + (i * 4));
            }

            Array.Copy(payload, 0, file, SectorSize * 4, payload.Length);
            return file;
        }

        private static void WriteDirectoryEntry(byte[] directory, int index, string name, byte type, int startSector, int size)
        {
            int offset = index * 128;
            byte[] nameBytes = Encoding.Unicode.GetBytes(name);
            Array.Copy(nameBytes, 0, directory, offset, nameBytes.Length);
            BitConverter.GetBytes((ushort)(nameBytes.Length + 2)).CopyTo(directory, offset + 0x40);
            directory[offset + 0x42] = type;
            directory[offset + 0x43] = 1;
            BitConverter.GetBytes(-1).CopyTo(directory, offset + 0x44);
            BitConverter.GetBytes(-1).CopyTo(directory, offset + 0x48);
            BitConverter.GetBytes(-1).CopyTo(directory, offset + 0x4C);
            BitConverter.GetBytes(startSector).CopyTo(directory, offset + 0x74);
            BitConverter.GetBytes(size).CopyTo(directory, offset + 0x78);
        }
    }
}
