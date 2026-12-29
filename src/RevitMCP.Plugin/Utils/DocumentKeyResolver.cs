using System;
using System.Security.Cryptography;
using System.Text;
using Autodesk.Revit.DB;

namespace RevitMCP.Plugin.Utils
{
    /// <summary>
    /// Computes a stable document key for SQLite model snapshots, change tracking, and activity attribution.
    /// </summary>
    internal static class DocumentKeyResolver
    {
        public static string Resolve(Document doc)
        {
            if (doc == null) throw new ArgumentNullException(nameof(doc));

            string? uniqueId = doc.ProjectInformation?.UniqueId;
            if (!string.IsNullOrWhiteSpace(uniqueId))
            {
                return uniqueId!;
            }

            if (doc.IsFamilyDocument && doc.OwnerFamily != null && !string.IsNullOrWhiteSpace(doc.OwnerFamily.UniqueId))
            {
                return "fam_" + doc.OwnerFamily.UniqueId;
            }

            string seed = !string.IsNullOrWhiteSpace(doc.PathName)
                ? doc.PathName
                : (doc.Title ?? "untitled");

            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(seed));
                var sb = new StringBuilder(16);
                for (int i = 0; i < 8; i++)
                {
                    sb.Append(hash[i].ToString("x2"));
                }
                return "doc_" + sb;
            }
        }
    }
}
