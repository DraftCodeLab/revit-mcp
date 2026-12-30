namespace RevitMCP.App.Services
{
    public interface IAppHost
    {
        bool IsExplicitExit { get; }
        void UpdateTrayLocalization(string lang);
        void UpdateTrayAvailableVersion(string? version, string lang);
        void UpdateTrayTooltip(string tooltip);
        void ApplyTheme(string themeMode);
        void ExitApplication();
    }
}
