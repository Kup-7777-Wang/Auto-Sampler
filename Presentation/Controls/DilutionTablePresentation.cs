using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Autosampler.Domain.Sequences;

namespace Autosampler.Presentation.Controls;

public sealed class DilutionIssuePresentConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is string { Length: > 0 };
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}

public sealed class DilutionIntermediateColumn : DataGridTextColumn
{
    protected override FrameworkElement GenerateElement(DataGridCell cell, object dataItem)
    {
        var display = (TextBlock)base.GenerateElement(cell, dataItem);
        var value = new MultiBinding { Converter = new IntermediateDisplay(), Mode = BindingMode.OneWay };
        value.Bindings.Add(new Binding(nameof(DilutionRow.Intermediate)));
        value.Bindings.Add(new Binding("Configuration.CanEditIntermediate"));
        display.SetBinding(TextBlock.TextProperty, value);
        return display;
    }

    private sealed class IntermediateDisplay : IMultiValueConverter
    {
        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            values[0] is string { Length: > 0 } position ? position : values[1] is true ? "" : "—";
        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
