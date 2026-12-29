using System;
using Avalonia.Data;
using Avalonia.Markup.Xaml;
using RevitMCP.App.Services;

namespace RevitMCP.App.Localization
{
    /// <summary>
    /// XAML markup extension for live-updating localized strings: <c>{loc:Tr Activity.Title}</c>.
    /// </summary>
    public sealed class TrExtension : MarkupExtension
    {
        public TrExtension()
        {
        }

        public TrExtension(string key)
        {
            Key = key;
        }

        public string Key { get; set; } = string.Empty;

        public override object ProvideValue(IServiceProvider serviceProvider)
        {
            return new Binding($"[{Key}]")
            {
                Source = LocalizationManager.Instance,
                Mode = BindingMode.OneWay
            };
        }
    }
}
