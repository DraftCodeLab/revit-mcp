using System;
using System.Windows.Input;
using RevitMCP.App.Services;

namespace RevitMCP.App.ViewModels
{
    public sealed class ChangelogHeaderItemViewModel
    {
        public ChangelogHeaderItemViewModel(string title)
        {
            Title = title;
        }

        public string Title { get; }
    }

    public sealed class ChangelogReleaseItemViewModel
    {
        public ChangelogReleaseItemViewModel(string version, string date, string notes)
        {
            VersionBadge = $"v{version}";
            Date = date;
            HasDate = !string.IsNullOrWhiteSpace(date);
            Notes = notes;
        }

        public string VersionBadge { get; }
        public string Date { get; }
        public bool HasDate { get; }
        public string Notes { get; }
    }

    public sealed class ChangelogToggleItemViewModel
    {
        public ChangelogToggleItemViewModel(int totalCount, bool isExpanded, string lang, Action onToggle)
        {
            Label = isExpanded
                ? AppStrings.Get("Updates.HideOlderHistory", lang)
                : AppStrings.Format("Updates.ShowAllHistory", lang, totalCount);
            ToggleCommand = new RelayCommand(onToggle);
        }

        public string Label { get; }
        public ICommand ToggleCommand { get; }
    }
}
