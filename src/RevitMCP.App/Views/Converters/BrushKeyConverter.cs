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
            if (value is string key && !string.IsNullOrWhiteSpace(key) &&
                Application.Current?.TryFindResource(key, out object? resource) == true &&
                resource is IBrush brush)
            {
                return brush;
            }

            return Brushes.Gray;
        }

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
            => throw new NotSupportedException();
    }
}
