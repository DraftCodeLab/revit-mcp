using System;
using System.Diagnostics;
using System.IO;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using RevitMCP.Shared;
using RevitMCP.Shared.AppControl;
using RevitMCP.Shared.Updates;

namespace RevitMCP.Plugin
{
    [Autodesk.Revit.Attributes.Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)]
    public class OpenRevitMcpAppCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                int currentPid = Process.GetCurrentProcess().Id;
                bool signaled = AppControlPipe.TrySend(new AppControlMessage
                {
                    Command = AppControlCommands.Show,
                    Tab = "activity",
                    ProcessId = currentPid
                }, timeoutMs: 150);

                if (signaled)
                {
                    return Result.Succeeded;
                }

                string appExe = UpdateStateStore.GetAppExePath(McpStorageContext.RootDirectory);
                if (File.Exists(appExe))
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = appExe,
                        Arguments = $"--show --tab activity --pid {currentPid}",
                        UseShellExecute = true
                    });
                    return Result.Succeeded;
                }

                TaskDialog.Show(
                    "Revit MCP",
                    $"Revit MCP desktop app was not found at:\n{appExe}\n\nInstall or update Revit MCP using the official installer.");
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return Result.Failed;
            }
        }
    }
}
