using System;
using System.Collections.Generic;
using RevitMCP.Shared.Activity;

namespace RevitMCP.App.Services
{
    public static class ActivityFeedController
    {
        public static string? ResolveProjectKey(string? docKey, string? docTitle)
        {
            if (!string.IsNullOrWhiteSpace(docKey)) return docKey!.Trim();
            if (!string.IsNullOrWhiteSpace(docTitle)) return "title:" + docTitle!.Trim();
            return null;
        }

        public static List<ActivityDocumentRef> GetEventDocuments(ActivityEvent ev)
        {
            if (ev.AffectedDocuments != null && ev.AffectedDocuments.Count > 0)
            {
                return ev.AffectedDocuments;
            }

            if (!string.IsNullOrWhiteSpace(ev.DocumentKey) || !string.IsNullOrWhiteSpace(ev.DocumentTitle))
            {
                return new List<ActivityDocumentRef>
                {
                    new ActivityDocumentRef
                    {
                        DocumentKey = ev.DocumentKey,
                        DocumentTitle = ev.DocumentTitle
                    }
                };
            }

            return new List<ActivityDocumentRef>();
        }

        public static bool EventMatchesProject(ActivityEvent ev, string projectKey)
        {
            foreach (var docRef in GetEventDocuments(ev))
            {
                if (string.Equals(
                    ResolveProjectKey(docRef.DocumentKey, docRef.DocumentTitle),
                    projectKey,
                    StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        public static bool MatchesStatusFilter(ActivityEvent ev, string filter)
        {
            return filter switch
            {
                "running" => string.Equals(ev.Status, "Running", StringComparison.OrdinalIgnoreCase),
                "errors" => string.Equals(ev.Status, "Error", StringComparison.OrdinalIgnoreCase),
                _ => true
            };
        }
    }
}
