using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Autosampler.Application.Dilution;
using Autosampler.Domain.Instruments;

namespace Autosampler.Presentation.Views;

internal sealed class DilutionDialog : Window
{
    private readonly StackPanel _form = new() { Margin = new(16) };
    private readonly TextBlock _message = new() { TextWrapping = TextWrapping.Wrap, Margin = new(0, 5, 0, 8) };
    private readonly WrapPanel _actions = new() { HorizontalAlignment = HorizontalAlignment.Right };

    private DilutionDialog(Window owner, string title, double width)
    {
        Owner = owner;
        Title = title;
        Width = width;
        MaxHeight = Math.Max(350, Math.Min(690, SystemParameters.WorkArea.Height - 28));
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        FontFamily = owner.FontFamily;
        FontSize = owner.FontSize;
        SetResourceReference(BackgroundProperty, "Surface");
        SetResourceReference(ForegroundProperty, "TextMain");
        var body = new DockPanel();
        _actions.Margin = new Thickness(16, 6, 16, 12);
        DockPanel.SetDock(_actions, Dock.Bottom);
        body.Children.Add(_actions);
        body.Children.Add(new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = _form });
        Content = body;
    }

    private TextBox Input(string label, string value)
    {
        var control = new TextBox { Text = value, MinHeight = 28 };
        Field(label, control);
        return control;
    }

    private CheckBox Check(string label, bool value)
    {
        var control = new CheckBox { Content = label, IsChecked = value, Margin = new(0, 5, 0, 5) };
        _form.Children.Add(control);
        return control;
    }

    private ComboBox Choose(string label, string[] choices, bool second = false)
    {
        var control = new ComboBox { ItemsSource = choices, SelectedIndex = second ? 1 : 0, MinHeight = 28 };
        Field(label, control);
        return control;
    }

    private void Field(string label, FrameworkElement control)
    {
        var row = new Grid { Margin = new(0, 0, 0, 6) };
        row.ColumnDefinitions.Add(new() { Width = new(126) });
        row.ColumnDefinitions.Add(new());
        row.Children.Add(new Label { Content = label, Target = control, VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        _form.Children.Add(row);
    }

    private void Message(string? text, bool error = false)
    {
        _message.SetResourceReference(TextBlock.ForegroundProperty, error ? "Warning" : "Muted");
        _message.Text = text ?? "";
        _message.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private Button Action(string label, bool isDefault = false)
    {
        var button = new Button { Content = label, IsDefault = isDefault, Margin = new(5, 0, 0, 0) };
        _actions.Children.Add(button);
        return button;
    }

    private void Finish()
    {
        _form.Children.Add(_message);
        var cancel = Action("取消");
        cancel.IsCancel = true;
    }

    public static DilutionAllocationSettings? Settings(Window owner, InstrumentProfile profile,
        DilutionAllocationSettings previous)
    {
        var dialog = new DilutionDialog(owner, "稀释序列瓶位设置", 475);
        var useMiddle = dialog.Check("自动分配中间瓶", previous.AllocateIntermediate);
        var middleStart = dialog.Input("中间瓶起始位置", previous.Intermediate.Start);
        var middleEnd = dialog.Input("中间瓶结束位置", previous.Intermediate.End);
        var middleOrder = dialog.Choose("中间瓶分配方向", ["从小到大", "从大到小"], previous.Intermediate.Descending);
        var useTarget = dialog.Check("自动分配目标瓶", previous.AllocateTarget);
        var targetStart = dialog.Input("目标瓶起始位置", previous.Target.Start);
        var targetEnd = dialog.Input("目标瓶结束位置", previous.Target.End);
        var targetOrder = dialog.Choose("目标瓶分配方向", ["从小到大", "从大到小"], previous.Target.Descending);
        var excluded = dialog.Input("已用或需保留瓶位", string.Join(", ", profile.Positions.Where(previous.Protected.Contains)));
        excluded.ToolTip = "输入已使用或需保留的瓶位，以逗号、空格或顿号分隔";
        var confirm = dialog.Check("我已确认分配区内的可用瓶位已放置空瓶", previous.Confirmed);
        foreach (var entry in new[] { middleStart, middleEnd, targetStart, targetEnd, excluded })
            entry.TextChanged += (_, _) => confirm.IsChecked = false;
        foreach (var entry in new[] { middleOrder, targetOrder })
            entry.SelectionChanged += (_, _) => confirm.IsChecked = false;
        useMiddle.Click += (_, _) => confirm.IsChecked = false;
        useTarget.Click += (_, _) => confirm.IsChecked = false;

        dialog.Message("自动分配只补齐已勾选任务的空缺瓶位，跳过进样表、稀释表已用瓶位及保留位。两区重叠时优先使用各自独占的瓶位。");
        var save = dialog.Action("应用", true);
        dialog.Finish();
        DilutionAllocationSettings? result = null;
        save.Click += (_, _) =>
        {
            var middle = Range(middleStart, middleEnd, middleOrder);
            var target = Range(targetStart, targetEnd, targetOrder);
            var entries = excluded.Text.Split([',', '，', '、', ';', '；', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            var positions = entries.Select(profile.ResolvePosition).ToArray();
            if (middle is null || target is null || positions.Any(position => position is null))
            {
                dialog.Message("请输入仪器盘面上的有效瓶号。", true);
                return;
            }
            result = new(middle, target, useMiddle.IsChecked == true, useTarget.IsChecked == true,
                confirm.IsChecked == true, positions.OfType<string>().ToHashSet());
            dialog.DialogResult = true;
        };
        return dialog.ShowDialog() == true ? result : null;

        BottleRange? Range(TextBox start, TextBox end, ComboBox order) =>
            profile.ResolvePosition(start.Text) is { } first && profile.ResolvePosition(end.Text) is { } last
                ? new(first, last, order.SelectedIndex == 1) : null;
    }

    public static DilutionBatchPreview? Batch(Window owner, InstrumentProfile profile,
        DilutionAllocationSettings settings, Func<DilutionBatchRequest, DilutionBatchPreview> preview)
    {
        var dialog = new DilutionDialog(owner, "批量添加稀释任务", Math.Min(560, SystemParameters.WorkArea.Width - 36));
        var prefix = dialog.Input("样品名称前缀", "样品");
        var number = dialog.Input("起始编号", "1");
        var count = dialog.Input("样品数量", "5");
        var source = dialog.Input("母液起始位置", profile.Positions[0]);
        var target = dialog.Input("目标瓶起始位置", settings.Target.Start);
        var factor = dialog.Input("稀释倍数", "10");
        var mode = dialog.Choose("中间瓶分配方式", ["自动分配", "稍后手动指定"],
            !settings.Confirmed || !settings.AllocateIntermediate);
        var order = dialog.Choose("瓶位递增方向", ["从小到大", "从大到小"]);
        var skip = dialog.Check("跳过已占用瓶位（含进样表）", true);
        skip.ToolTip = "取消勾选可指定与进样表共用的瓶位。稀释表已用瓶位和保留位始终不可覆盖。";
        var confirmShared = dialog.Check("我已核对与进样表共用的瓶位及操作顺序", false);
        confirmShared.Visibility = Visibility.Collapsed;
        var inspect = dialog.Action("生成预览", true);
        var apply = dialog.Action("添加到序列");
        apply.IsEnabled = false;
        dialog.Finish();
        DilutionBatchPreview? result = null;

        foreach (var entry in new[] { prefix, number, count, source, target, factor })
            entry.TextChanged += (_, _) => InvalidatePreview();
        foreach (var entry in new[] { mode, order })
            entry.SelectionChanged += (_, _) => InvalidatePreview();
        skip.Click += (_, _) => InvalidatePreview();
        confirmShared.Click += (_, _) => apply.IsEnabled = CanApply(result);
        inspect.Click += (_, _) =>
        {
            result = Build();
            dialog.UpdateLayout();
            if (confirmShared.IsVisible)
                confirmShared.BringIntoView();
            else
                dialog._message.BringIntoView(new Rect(0, 0, 1, 24));
        };
        apply.Click += (_, _) =>
        {
            if (CanApply(result))
                dialog.DialogResult = true;
        };
        return dialog.ShowDialog() == true ? result : null;

        bool CanApply(DilutionBatchPreview? candidate) => candidate is { CanApply: true } &&
            (candidate.SharedInjectionPositions.Count == 0 || confirmShared.IsChecked == true);

        void InvalidatePreview()
        {
            apply.IsEnabled = false;
            confirmShared.IsChecked = false;
            confirmShared.Visibility = Visibility.Collapsed;
            result = null;
            dialog.Message(null);
        }

        DilutionBatchPreview? Build()
        {
            InvalidatePreview();
            if (!int.TryParse(number.Text, out var first) || !int.TryParse(count.Text, out var size))
            {
                dialog.Message("请输入有效的起始编号和样品数量。", true);
                return null;
            }
            var candidate = preview(new(prefix.Text, first, size, source.Text, target.Text, factor.Text,
                mode.SelectedIndex == 0, order.SelectedIndex == 1, skip.IsChecked == true));
            if (candidate.CanApply && candidate.SharedInjectionPositions.Count > 0)
                confirmShared.Visibility = Visibility.Visible;
            apply.IsEnabled = CanApply(candidate);
            var total = candidate.Rows.Count;
            var message = string.Concat(candidate.Notices.Select(notice => notice + "\n"));
            if (total > 0)
                message +=
                $"样品 {total} 个 · 一级 {(candidate.StageCount == 1 ? total : 0)} · 二级 {(candidate.StageCount == 2 ? total : 0)}\n" +
                $"母液瓶 {total} · 需用中间瓶 {(candidate.StageCount == 2 ? total : 0)} · 目标瓶 {total} · 稀释液 {candidate.DiluentVolume:0.0} µL\n" +
                string.Join("\n", candidate.Rows.Select(row =>
                    $"第 {row.Number} 行　{row.Name}　{row.Source} → {(candidate.StageCount == 2 ? (string.IsNullOrEmpty(row.Intermediate) ? "待分配" : row.Intermediate) + " → " : "")}{row.Destination}"));
            dialog.Message(string.Join("\n", new[] { message, candidate.Error }.Where(text => !string.IsNullOrEmpty(text))),
                candidate.Error is not null || candidate.SharedInjectionPositions.Count > 0);
            return candidate;
        }
    }
}
