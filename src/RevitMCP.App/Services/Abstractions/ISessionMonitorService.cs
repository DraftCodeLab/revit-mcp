using System;

namespace RevitMCP.App.Services
{
    public interface ISessionMonitorService
    {
        DateTime? NoRevitSinceUtc { get; }
        void ResetIdleTimer();
        bool UpdateRevitIdleState(int runningRevitCount, DateTime utcNow);
    }
}
