using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using RevitMCP.Cli.Client;
using RevitMCP.Shared.Session;

namespace RevitMCP.Cli.Routing
{
    public interface IRevitSessionRouter : IDisposable
    {
        IDisposable UseInstance(int pid);
        void SelectInstance(int pid);
        List<RevitSessionInfo> GetActiveSessions();
        RevitSessionInfo? TryGetTargetSession();
        Task<RevitMcpClient> GetClientAsync(CancellationToken cancellationToken = default);
    }
}
