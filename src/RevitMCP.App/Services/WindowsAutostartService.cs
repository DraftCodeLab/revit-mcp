using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using RevitMCP.Shared;
using RevitMCP.Shared.Diagnostics;
using RevitMCP.Shared.Updates;

namespace RevitMCP.App.Services
{
    public sealed class WindowsAutostartService : IAutostartService
    {
        public static readonly WindowsAutostartService Instance = new();
        private const string RunRegistryPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

        bool IAutostartService.IsEnabled() => IsEnabled();
        void IAutostartService.SetEnabled(bool enabled) => SetEnabled(enabled);

        public static bool IsEnabled()
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return false;
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, false);
                return key?.GetValue(McpStorageContext.McpName) is string s && !string.IsNullOrWhiteSpace(s);
            }
            catch (Exception ex)
            {
                ExceptionTrace.Log(nameof(WindowsAutostartService), ex);
                return false;
            }
        }

        public static void SetEnabled(bool enabled)
        {
            if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return;
            try
            {
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(RunRegistryPath, true);
                if (key == null) return;
                if (enabled)
                {
                    string exe = Environment.ProcessPath ?? UpdateStateStore.GetAppExePath(McpStorageContext.RootDirectory);
                    key.SetValue(McpStorageContext.McpName, $"\"{exe}\" --tray");
                }
                else
                {
                    key.DeleteValue(McpStorageContext.McpName, throwOnMissingValue: false);
                }
            }
            catch (Exception ex)
            {
                ExceptionTrace.Log(nameof(WindowsAutostartService), ex);
            }
        }
    }
}
