namespace RevitMCP.Shared.Commands
{
    public interface IRevitCommandResult
    {
        bool Success { get; }
        string? ErrorMessage { get; }
    }
}
