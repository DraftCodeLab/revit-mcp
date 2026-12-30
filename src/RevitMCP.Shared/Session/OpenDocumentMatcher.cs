using System;
using System.Collections.Generic;
using System.IO;
using RevitMCP.Shared.ModelFiles;

namespace RevitMCP.Shared.Session
{
    public class SessionOpenDocumentInfo
    {
        [System.Text.Json.Serialization.JsonPropertyName("title")]
        public string Title { get; set; } = string.Empty;

        [System.Text.Json.Serialization.JsonPropertyName("pathName")]
        public string? PathName { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("isActive")]
        public bool IsActive { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("isWorkshared")]
        public bool IsWorkshared { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("isDetached")]
        public bool IsDetached { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("worksharingRole")]
        public string WorksharingRole { get; set; } = "non_workshared";

        [System.Text.Json.Serialization.JsonPropertyName("centralModelPath")]
        public string? CentralModelPath { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("isFamilyDocument")]
        public bool IsFamilyDocument { get; set; }
    }

    public sealed class OpenDocumentMatch
    {
        public RevitSessionInfo Session { get; set; } = new RevitSessionInfo();
        public SessionOpenDocumentInfo Document { get; set; } = new SessionOpenDocumentInfo();

        /// <summary>'file_path' when matched by document path, or 'central_model_path' when matched by central model path.</summary>
        public string MatchedBy { get; set; } = "file_path";

        public string? MatchedCentralModelPath { get; set; }
    }

    /// <summary>
    /// Checks whether a target .rvt/.rfa file is already open in any running Revit session.
    /// Non-workshared and detached documents are matched by file path; workshared local copies
    /// and central models are matched by central model path as well as file path.
    /// </summary>
    public static class OpenDocumentMatcher
    {
        public static OpenDocumentMatch? FindMatch(
            IEnumerable<RevitSessionInfo>? sessions,
            string? requestedFilePath,
            ModelFileInfo? requestedFileInfo = null,
            int? excludeProcessId = null)
        {
            if (sessions == null || string.IsNullOrWhiteSpace(requestedFilePath))
            {
                return null;
            }

            string normalizedRequestedPath = NormalizePath(requestedFilePath!);

            foreach (RevitSessionInfo session in sessions)
            {
                if (session == null) continue;
                if (excludeProcessId.HasValue && session.ProcessId == excludeProcessId.Value) continue;

                IReadOnlyList<SessionOpenDocumentInfo> openDocs = GetEffectiveOpenDocuments(session);
                foreach (SessionOpenDocumentInfo openDoc in openDocs)
                {
                    if (IsMatch(openDoc, normalizedRequestedPath, requestedFileInfo, out string matchedBy, out string? matchedCentral))
                    {
                        return new OpenDocumentMatch
                        {
                            Session = session,
                            Document = openDoc,
                            MatchedBy = matchedBy,
                            MatchedCentralModelPath = matchedCentral
                        };
                    }
                }
            }

            return null;
        }

        public static bool IsMatch(
            SessionOpenDocumentInfo? openDoc,
            string? requestedFilePath,
            ModelFileInfo? requestedFileInfo,
            out string matchedBy,
            out string? matchedCentralModelPath)
        {
            matchedBy = "file_path";
            matchedCentralModelPath = null;

            if (openDoc == null || string.IsNullOrWhiteSpace(requestedFilePath))
            {
                return false;
            }

            string normalizedRequestedPath = NormalizePath(requestedFilePath!);

            bool requestedIsLocal = string.Equals(requestedFileInfo?.WorksharingRole, "local", StringComparison.OrdinalIgnoreCase);
            bool requestedIsCentral = string.Equals(requestedFileInfo?.WorksharingRole, "central", StringComparison.OrdinalIgnoreCase);
            bool requestedIsWorkshared = requestedFileInfo?.IsWorkshared == true || requestedIsLocal || requestedIsCentral;

            string? requestedCentral = null;
            if (requestedIsWorkshared)
            {
                if (!string.IsNullOrWhiteSpace(requestedFileInfo?.CentralModelPath))
                {
                    requestedCentral = requestedFileInfo!.CentralModelPath;
                }
                else if (requestedIsCentral)
                {
                    requestedCentral = normalizedRequestedPath;
                }
            }

            bool openIsDetached = openDoc.IsDetached ||
                                  string.Equals(openDoc.WorksharingRole, "detached", StringComparison.OrdinalIgnoreCase);
            bool openIsCentral = !openIsDetached &&
                                 string.Equals(openDoc.WorksharingRole, "central", StringComparison.OrdinalIgnoreCase);

            string? openPath = string.IsNullOrWhiteSpace(openDoc.PathName) ? null : openDoc.PathName;
            string? openCentral = openIsDetached
                ? null
                : (!string.IsNullOrWhiteSpace(openDoc.CentralModelPath)
                    ? openDoc.CentralModelPath
                    : (openIsCentral ? openPath : null));

            // 1. Central model path matching (local copy <-> central, local copy <-> other local copy of same central).
            if (!string.IsNullOrWhiteSpace(openCentral))
            {
                if (!string.IsNullOrWhiteSpace(requestedCentral) &&
                    RevitFileInfoReader.PathsEqual(openCentral!, requestedCentral!))
                {
                    matchedBy = "central_model_path";
                    matchedCentralModelPath = openCentral;
                    return true;
                }

                if (RevitFileInfoReader.PathsEqual(openCentral!, normalizedRequestedPath))
                {
                    matchedBy = "central_model_path";
                    matchedCentralModelPath = openCentral;
                    return true;
                }
            }

            if (!string.IsNullOrWhiteSpace(requestedCentral) &&
                !openIsDetached &&
                !string.IsNullOrWhiteSpace(openPath) &&
                RevitFileInfoReader.PathsEqual(openPath!, requestedCentral!))
            {
                matchedBy = "central_model_path";
                matchedCentralModelPath = requestedCentral;
                return true;
            }

            // 2. Direct file path matching (non-workshared files, saved detached files, exact same local file).
            if (!string.IsNullOrWhiteSpace(openPath) &&
                RevitFileInfoReader.PathsEqual(openPath!, normalizedRequestedPath))
            {
                matchedBy = "file_path";
                matchedCentralModelPath = openCentral ?? requestedCentral;
                return true;
            }

            return false;
        }

        public static string FormatAlreadyOpenRejectionMessage(
            OpenDocumentMatch match,
            string requestedFilePath,
            bool isSameInstance)
        {
            string docTitle = string.IsNullOrWhiteSpace(match.Document.Title)
                ? Path.GetFileNameWithoutExtension(match.Document.PathName ?? requestedFilePath)
                : match.Document.Title;

            string matchReason = string.Equals(match.MatchedBy, "central_model_path", StringComparison.OrdinalIgnoreCase) &&
                                 !string.IsNullOrWhiteSpace(match.MatchedCentralModelPath)
                ? $"same central model '{match.MatchedCentralModelPath}'"
                : $"path '{match.Document.PathName ?? requestedFilePath}'";

            string instanceLabel = $"Revit {match.Session.RevitVersion} (PID {match.Session.ProcessId})";

            if (isSameInstance)
            {
                string activateHint = match.Document.IsActive
                    ? "It is already the active document — work directly in it."
                    : $"Activate it with manage_documents(action='activate', documentTitle='{docTitle}') and work directly in it.";

                return $"Cannot open '{requestedFilePath}': this model is already open in this {instanceLabel} as '{docTitle}' ({matchReason}). " +
                       $"Opening the same model again (or as a detached/second copy) is not allowed. {activateHint}";
            }

            string switchHint = match.Document.IsActive
                ? $"Target that instance with processId={match.Session.ProcessId} (or call select_revit_instance with processId={match.Session.ProcessId}) and work directly in the open document."
                : $"Target that instance with processId={match.Session.ProcessId} (or call select_revit_instance with processId={match.Session.ProcessId}), activate it with manage_documents(action='activate', documentTitle='{docTitle}', processId={match.Session.ProcessId}), and work directly in the open document.";

            return $"Cannot open '{requestedFilePath}': this model is already open in another Revit instance — {instanceLabel} as '{docTitle}' ({matchReason}). " +
                   $"Opening a document that is already open in any Revit instance is not allowed. {switchHint}";
        }

        private static IReadOnlyList<SessionOpenDocumentInfo> GetEffectiveOpenDocuments(RevitSessionInfo session)
        {
            if (session.OpenDocuments != null && session.OpenDocuments.Count > 0)
            {
                return session.OpenDocuments;
            }

            if (!string.IsNullOrWhiteSpace(session.ActiveDocumentPath))
            {
                return new[]
                {
                    new SessionOpenDocumentInfo
                    {
                        Title = session.ActiveDocumentTitle ?? string.Empty,
                        PathName = session.ActiveDocumentPath,
                        IsActive = true
                    }
                };
            }

            return Array.Empty<SessionOpenDocumentInfo>();
        }

        private static string NormalizePath(string path)
        {
            string trimmed = path.Trim();
            try
            {
                return Path.GetFullPath(trimmed);
            }
            catch (Exception)
            {
                return trimmed;
            }
        }
    }
}
