using System;
using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Autodesk.Revit.UI;

namespace RevitMCP.Plugin.UI
{
    internal static class RibbonBuilder
    {
        public static void BuildRibbon(UIControlledApplication application, string tabName, string uiLanguage)
        {
            try
            {
                application.CreateRibbonTab(tabName);
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RibbonBuilder", caughtEx);
                // Tab may already exist
            }

            var panel = application.CreateRibbonPanel(tabName, "Revit MCP");
            string assemblyPath = Assembly.GetExecutingAssembly().Location;

            var openAppButton = new PushButtonData(
                "OpenRevitMcpApp",
                "Revit\nMCP",
                assemblyPath,
                typeof(OpenRevitMcpAppCommand).FullName)
            {
                ToolTip = string.Equals(uiLanguage, "ru", StringComparison.OrdinalIgnoreCase)
                    ? "Открыть DraftCode Revit MCP (активность, AI-клиенты, обновления)"
                    : "Open DraftCode Revit MCP (activity, AI clients, updates)",
                LargeImage = LoadRibbonImage("icon32.png"),
                Image = LoadRibbonImage("icon16.png")
            };

            panel.AddItem(openAppButton);
        }

        private static ImageSource? LoadRibbonImage(string fileName)
        {
            try
            {
                string uriStr = $"pack://application:,,,/RevitMCP.Plugin;component/Resources/{fileName}";
                var uri = new Uri(uriStr, UriKind.Absolute);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = uri;
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }
            catch (Exception caughtEx)
            {
                RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RibbonBuilder", caughtEx);
                try
                {
                    string asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
                    string filePath = Path.Combine(asmDir, "Resources", fileName);
                    if (!File.Exists(filePath))
                    {
                        filePath = Path.Combine(asmDir, fileName);
                    }
                    if (File.Exists(filePath))
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.UriSource = new Uri(filePath, UriKind.Absolute);
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.EndInit();
                        bmp.Freeze();
                        return bmp;
                    }
                }
                catch (Exception innerCaughtEx)
                {
                    RevitMCP.Shared.Diagnostics.ExceptionTrace.Log("RibbonBuilder", innerCaughtEx);
                    // Ignore fallback failure
                }
                return null;
            }
        }
    }
}
