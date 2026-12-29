using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows.Input;
using RevitMCP.App.Services;
using RevitMCP.Shared.Setup;

namespace RevitMCP.App.ViewModels
{
    public sealed record ClientPairRow(AiClientDetectionResult Left, AiClientDetectionResult? Right);
    public sealed record ClientsHintRow(string Text);
    public sealed record NotInstalledToggleRow(int Count, bool IsExpanded);

    public sealed class ClientsTabViewModel : ViewModelBase
    {
        private readonly List<AiClientDetectionResult> _clients = new();
        private bool _showNotInstalledClients;
        private Func<string> _getLanguage = () => AppStrings.DefaultLanguage;
        private Action<string>? _showSnackbar;

        public ClientsTabViewModel()
        {
            RefreshCommand = new RelayCommand(Refresh);
            ConnectDetectedCommand = new RelayCommand(ConnectDetected);
        }

        public ObservableCollection<object> Rows { get; } = new();

        public ICommand RefreshCommand { get; }
        public ICommand ConnectDetectedCommand { get; }

        public void BindHost(Func<string> getLanguage, Action<string> showSnackbar)
        {
            _getLanguage = getLanguage ?? throw new ArgumentNullException(nameof(getLanguage));
            _showSnackbar = showSnackbar ?? throw new ArgumentNullException(nameof(showSnackbar));
        }

        public void Refresh()
        {
            SetClients(new AiClientConfigRegistrar().DetectAll());
            RenderRows();
        }

        public void RenderRows()
        {
            RefreshRows(
                _getLanguage(),
                ToggleClientConnection,
                () =>
                {
                    ToggleShowNotInstalled();
                    RenderRows();
                });
        }

        public void ConnectDetected()
        {
            var registrar = new AiClientConfigRegistrar();
            SetClients(registrar.DetectAll());
            var targets = GetConnectableClients();
            string lang = _getLanguage();
            if (targets.Count == 0)
            {
                _showSnackbar?.Invoke(AppStrings.Get("Clients.ConnectAllNone", lang));
                return;
            }

            string cliPath = AiClientConfigRegistrar.ResolveCliExecutablePath();
            int connected = targets.Count(item => registrar.Connect(item.Client, cliPath).Success);
            Refresh();
            _showSnackbar?.Invoke(AppStrings.Format("Clients.ConnectAllDone", lang, connected));
        }

        private void ToggleClientConnection(AiClientDetectionResult item)
        {
            var registrar = new AiClientConfigRegistrar();
            bool disconnecting = item.Status == AiClientStatus.Connected;
            AiClientOperationResult res = disconnecting
                ? registrar.Disconnect(item.Client)
                : registrar.Connect(item.Client, AiClientConfigRegistrar.ResolveCliExecutablePath());

            string lang = _getLanguage();
            _showSnackbar?.Invoke(res.Success
                ? AppStrings.Format(disconnecting ? "Clients.DisconnectedMsg" : "Clients.ConnectedMsg", lang, item.Client.DisplayName)
                : AppStrings.Format("Clients.ErrorMsg", lang, item.Client.DisplayName, res.ErrorMessage ?? "Error"));
            Refresh();
        }

        public IReadOnlyList<AiClientDetectionResult> Clients => _clients;
        public bool ShowNotInstalledClients
        {
            get => _showNotInstalledClients;
            set => SetProperty(ref _showNotInstalledClients, value);
        }

        public void SetClients(IEnumerable<AiClientDetectionResult> clients)
        {
            _clients.Clear();
            _clients.AddRange(clients);
        }

        public void ToggleShowNotInstalled()
        {
            ShowNotInstalledClients = !ShowNotInstalledClients;
        }

        public List<AiClientDetectionResult> GetConnectableClients()
            => _clients.Where(d => d.Status == AiClientStatus.NotConnected).ToList();

        public void RefreshRows(string lang, Action<AiClientDetectionResult> onToggleClient, Action onToggleNotInstalled)
        {
            Rows.Clear();
            foreach (object row in BuildRows(lang))
            {
                switch (row)
                {
                    case ClientPairRow pair:
                        Rows.Add(new ClientPairRowViewModel(
                            new ClientItemViewModel(pair.Left, lang, onToggleClient),
                            pair.Right != null ? new ClientItemViewModel(pair.Right, lang, onToggleClient) : null));
                        break;
                    case ClientsHintRow hint:
                        Rows.Add(new ClientsHintRowViewModel(hint.Text));
                        break;
                    case NotInstalledToggleRow toggle:
                        Rows.Add(new NotInstalledToggleRowViewModel(toggle.Count, toggle.IsExpanded, lang, onToggleNotInstalled));
                        break;
                }
            }
        }

        public List<object> BuildRows(string lang)
        {
            var installed = _clients
                .Where(d => d.Status != AiClientStatus.NotInstalled)
                .OrderBy(d => d.Status == AiClientStatus.Connected ? 0 : 1)
                .ThenBy(d => d.Client.DisplayName, NaturalStringComparer.Instance)
                .ToList();

            var notInstalled = _clients
                .Where(d => d.Status == AiClientStatus.NotInstalled)
                .OrderBy(d => d.Client.DisplayName, NaturalStringComparer.Instance)
                .ToList();

            var rows = new List<object>();

            if (installed.Count == 0)
            {
                rows.Add(new ClientsHintRow(AppStrings.Get("Clients.NoneInstalledHint", lang)));
            }
            else
            {
                AppendPairs(rows, installed);
            }

            if (notInstalled.Count > 0)
            {
                rows.Add(new NotInstalledToggleRow(notInstalled.Count, ShowNotInstalledClients));
                if (ShowNotInstalledClients)
                {
                    AppendPairs(rows, notInstalled);
                }
            }

            return rows;
        }

        private static void AppendPairs(List<object> rows, List<AiClientDetectionResult> items)
        {
            for (int i = 0; i < items.Count; i += 2)
            {
                rows.Add(new ClientPairRow(items[i], i + 1 < items.Count ? items[i + 1] : null));
            }
        }
    }
}
