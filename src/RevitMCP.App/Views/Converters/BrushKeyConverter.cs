using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using Avalonia.Media;

namespace RevitMCP.App.Views.Converters
{
    public sealed class BrushKeyConverter : IValueConverter
    {
        public static readonly BrushKeyConverter Instance = new();

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is string key && !string.IsNullOrWhiteSpace(key) && Application.Current is { } app)
            {
                if (app.TryFindResource(key, app.ActualThemeVariant, out object? themedResource) &&
                    themedResource is IBrush themedBrush)
                {
                    return themedBrush;
                }

                if (app.TryFindResource(key, out object? resource) &&
                    resource is IBrush brush)
                {
                    return brush;
                }
            }

            return Brushes.Gray;
        }

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
