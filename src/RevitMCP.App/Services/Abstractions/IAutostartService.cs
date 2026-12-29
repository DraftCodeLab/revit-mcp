namespace RevitMCP.App.Services
{
    public interface IAutostartService
    {
        bool IsEnabled();
        void SetEnabled(bool enabled);
    }
}
