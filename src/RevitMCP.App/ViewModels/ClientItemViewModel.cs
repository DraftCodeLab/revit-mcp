using System;
using System.Windows.Input;
using RevitMCP.App.Services;
using RevitMCP.Shared.Setup;

namespace RevitMCP.App.ViewModels
{
    public sealed class ClientItemViewModel : ViewModelBase
    {
        public ClientItemViewModel(AiClientDetectionResult detection, string lang, Action<AiClientDetectionResult> onToggle)
        {
            Detection = detection;
            DisplayName = detection.Client.DisplayName;
            ConfigPath = detection.Client.ConfigPath;
            IsInstalled = detection.Status != AiClientStatus.NotInstalled;
            IsConfigured = detection.Status == AiClientStatus.Connected;
            IsNotConnected = detection.Status == AiClientStatus.NotConnected;
            IsNotInstalled = detection.Status == AiClientStatus.NotInstalled;

            (StatusText, StatusBrushKey, StatusBgBrushKey, ActionButtonText, CardOpacity) = detection.Status switch
            {
                AiClientStatus.Connected => (
                    AppStrings.Get("Clients.Connected", lang),
                    "MdSuccess",
                    "MdSuccessBg",
                    AppStrings.Get("Clients.DisconnectBtn", lang),
                    1.0),
                AiClientStatus.NotConnected => (
                    AppStrings.Get("Clients.NotConnected", lang),
                    "MdWarning",
                    "MdWarningBg",
                    AppStrings.Get("Clients.ConnectBtn", lang),
                    1.0),
                _ => (
                    AppStrings.Get("Clients.NotInstalled", lang),
                    "MdOnSurfaceMuted",
                    "MdMutedBg",
                    AppStrings.Get("Clients.ConnectManualBtn", lang),
                    1.0)
            };

            ToggleConnectionCommand = new RelayCommand(() => onToggle(detection));
        }

        public AiClientDetectionResult Detection { get; }
        public string DisplayName { get; }
        public string StatusText { get; }
        public string StatusBrushKey { get; }
        public string StatusBgBrushKey { get; }
        public string ConfigPath { get; }
        public bool IsInstalled { get; }
        public bool IsConfigured { get; }
        public bool IsNotConnected { get; }
        public bool IsNotInstalled { get; }
        public bool UseOutlinedButton => !IsNotConnected;
        public double CardOpacity { get; }
        public string ActionButtonText { get; }
        public ICommand ToggleConnectionCommand { get; }
    }

    public sealed class ClientPairRowViewModel
    {
        public ClientPairRowViewModel(ClientItemViewModel left, ClientItemViewModel? right)
        {
            Left = left;
            Right = right;
        }

        public ClientItemViewModel Left { get; }
        public ClientItemViewModel? Right { get; }
        public bool HasRight => Right != null;
    }

    public sealed class ClientsHintRowViewModel
    {
        public ClientsHintRowViewModel(string text)
        {
            Text = text;
        }

        public string Text { get; }
    }

    public sealed class NotInstalledToggleRowViewModel
    {
        public NotInstalledToggleRowViewModel(int count, bool isExpanded, string lang, Action onToggle)
        {
            string arrow = isExpanded ? "▾" : "▸";
            Label = $"{arrow}  {AppStrings.Format("Clients.NotInstalledGroup", lang, count)}";
            ToggleCommand = new RelayCommand(onToggle);
        }

        public string Label { get; }
        public ICommand ToggleCommand { get; }
    }
}
