using System;

namespace RevitMCP.App.Services
{
    /// <summary>
    /// Tracks active Revit sessions, computes active project signatures, and determines
    /// when Revit has been continuously closed long enough to trigger deferred auto-install.
    /// </summary>
    public sealed class SessionMonitorService : ISessionMonitorService
    {
        private readonly TimeSpan _idleGracePeriod;
        private DateTime? _noRevitSinceUtc;

        public SessionMonitorService(TimeSpan? idleGracePeriod = null)
        {
            _idleGracePeriod = idleGracePeriod ?? TimeSpan.FromSeconds(10);
        }

        public DateTime? NoRevitSinceUtc => _noRevitSinceUtc;

        public void ResetIdleTimer() => _noRevitSinceUtc = null;

        /// <summary>
        /// Updates the "no Revit running" grace window and returns true when Revit has been
        /// closed for at least <see cref="_idleGracePeriod"/>.
        /// </summary>
        public bool UpdateRevitIdleState(int runningRevitCount, DateTime utcNow)
        {
            if (runningRevitCount > 0)
            {
                _noRevitSinceUtc = null;
                return false;
            }

            if (_noRevitSinceUtc == null)
            {
                _noRevitSinceUtc = utcNow;
                return false;
            }

            return (utcNow - _noRevitSinceUtc.Value) >= _idleGracePeriod;
        }

        public static string FormatSessionStatusText(int sessionCount, string lang)
        {
            if (sessionCount <= 0) return AppStrings.Get("Status.NoRevit", lang);
            if (sessionCount == 1) return AppStrings.Get("Status.OneRevit", lang);
            return AppStrings.Format("Status.ManyRevit", lang, sessionCount);
        }
    }
}
