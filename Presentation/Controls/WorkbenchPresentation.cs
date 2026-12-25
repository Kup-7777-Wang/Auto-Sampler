using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace Autosampler.Presentation.Controls;

public static class WorkbenchIcon
{
    public static readonly DependencyProperty GeometryProperty = DependencyProperty.RegisterAttached(
        "Geometry", typeof(Geometry), typeof(WorkbenchIcon));

    public static Geometry? GetGeometry(DependencyObject element) => (Geometry?)element.GetValue(GeometryProperty);
    public static void SetGeometry(DependencyObject element, Geometry? value) => element.SetValue(GeometryProperty, value);
}

public sealed class TraySideConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture)
    {
        var position = (value as string)?.Trim();
        if (string.IsNullOrWhiteSpace(position))
            return "";
        if (position.StartsWith("L-", StringComparison.OrdinalIgnoreCase))
            return "L";
        return position.StartsWith("R-", StringComparison.OrdinalIgnoreCase) ? "R" : "Other";
    }

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class VialPositionColumn : DataGridTextColumn
{
    protected override FrameworkElement GenerateElement(DataGridCell cell, object dataItem)
    {
        var badge = new ContentControl
        {
            ContentTemplate = (DataTemplate)cell.FindResource("VialPositionBadge"),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            Focusable = false
        };
        badge.SetBinding(ContentControl.ContentProperty, Binding);
        return badge;
    }
}
