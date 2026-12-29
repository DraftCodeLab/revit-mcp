using System;
using RevitMCP.Shared.Diagnostics;

namespace RevitMCP.Plugin.Utils
{
    /// <summary>
    /// Controlled helper for reading Revit API properties that may legitimately throw
    /// on unsupported elements/versions, with centralized trace logging via <see cref="ExceptionTrace"/>.
    /// </summary>
    internal static class RevitSafeAccess
    {
        public static T TryRead<T>(Func<T> getter, T fallback = default!, string? context = null)
        {
            try
            {
                return getter();
            }
            catch (Exception ex)
            {
                ExceptionTrace.Log($"RevitSafeAccess.{context ?? "Read"}", ex);
                return fallback;
            }
        }

        public static void TryRun(Action action, string? context = null)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                ExceptionTrace.Log($"RevitSafeAccess.{context ?? "Run"}", ex);
            }
        }
    }
}
