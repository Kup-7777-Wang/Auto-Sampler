using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace Autosampler.Presentation.Controls;

public sealed class CurrentTableRowConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values.Length == 3 && values[0] is not null && values[0] != DependencyProperty.UnsetValue &&
        ReferenceEquals(values[0], values[1] is null || values[1] == DependencyProperty.UnsetValue ? values[2] : values[1]);

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class SequenceValidationMessageConverter : IMultiValueConverter
{
    public object? Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        var message = values[0] is IReadOnlyDictionary<string, string> messages && values[1] is string field
            ? messages.GetValueOrDefault(field) : null;
        return parameter is "HasError" ? message is not null : message;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class SequenceCellToolTipConverter : IMultiValueConverter
{
    public object? Convert(object[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values[0] as string ?? (values[1] == DependencyProperty.UnsetValue ? null : values[1]);

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public enum StatusTone { Idle, Running, Complete, Stopped, Error, Skipped }

public sealed class SequenceStatusToneConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object? parameter, CultureInfo culture) => Classify(value);

    public static StatusTone Classify(object? value) => value switch
    {
        "进样前清洗" or "等待切阀" or "采集中" or "等待设备完成" or "运行中" => StatusTone.Running,
        "已完成" or "已计算" or "正常" or "就绪" => StatusTone.Complete,
        "已停止" or "待分配" => StatusTone.Stopped,
        "未勾选" or "跳过" or "已跳过" => StatusTone.Skipped,
        null or "" or "待处理" or "待进样" or "待配置" or "待计算" => StatusTone.Idle,
        _ => StatusTone.Error
    };

    public object ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
