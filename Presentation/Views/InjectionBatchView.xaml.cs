using System.Windows;
using System.Windows.Controls;
using Autosampler.Application.Common;
using Autosampler.Application.Injection;
using Autosampler.Domain.Methods;
using Autosampler.Domain.Sequences;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class InjectionBatchView : UserControl
{
    private sealed record MethodOption(string Label, InjectorMethod? Value);

    public InjectionBatchView() => InitializeComponent();

    internal static InjectionBatchPreview? Show(MainWindow owner, Size area, InjectionRow? selected, int existingCount, string firstPosition,
        Func<InjectionBatchRequest, InjectionBatchPreview> preview)
    {
        var view = new InjectionBatchView();
        var body = new ScrollViewer
        {
            MaxHeight = Math.Clamp(area.Height - 156, 170, 585),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = view
        };
        var dialog = new WorkbenchDialog(owner, "批量添加进样任务", "IconBatch",
            Math.Clamp(area.Width - 60, 482, 790), body);
        dialog.AddAction("取消", cancel: true);
        var add = dialog.AddAction("添加到序列", WorkbenchDialogTone.Primary);
        dialog.FooterMessage.Visibility = Visibility.Visible;
        view.FirstNumber.Text = (existingCount + 1).ToString();
        view.FirstPosition.Text = firstPosition;
        view.Order.ItemsSource = new[] { "从小到大", "从大到小" };
        view.Order.SelectedIndex = 0;
        view.Volume.Text = selected?.Volume ?? "";
        view.Minutes.Text = selected?.AcquisitionTime ?? "";
        var options = new List<MethodOption> { new("稍后选择", null) };
        options.AddRange(owner.Methods.Select(m => new MethodOption(m.DisplayName, m)));
        if (selected?.Method is { } original && !owner.Methods.Contains(original))
            options.Add(new($"{original.DisplayName}（当前行）", original));
        view.Method.ItemsSource = options;
        view.Method.SelectedIndex = options.FindIndex(m => m.Value == selected?.Method);

        InjectionBatchPreview? current = null;
        foreach (var field in new[] { view.Prefix, view.FirstNumber, view.Count, view.Repeats, view.FirstPosition,
                     view.Volume, view.Minutes })
            field.TextChanged += (_, _) => Refresh();
        view.Order.SelectionChanged += (_, _) => Refresh();
        view.Method.SelectionChanged += (_, _) => Refresh();
        view.SkipOccupied.Checked += (_, _) => Refresh();
        view.SkipOccupied.Unchecked += (_, _) => Refresh();
        view.ConfirmShared.Checked += (_, _) => UpdateAction();
        view.ConfirmShared.Unchecked += (_, _) => UpdateAction();
        add.Click += (_, _) => { if (Ready()) dialog.Accept(); };
        Refresh();
        return dialog.ShowWithShade(view.Prefix) == true && Ready() ? current : null;

        void Refresh()
        {
            current = null;
            add.IsEnabled = false;
            view.ConfirmShared.IsChecked = false;
            var method = (view.Method.SelectedItem as MethodOption)?.Value;
            if (!int.TryParse(view.FirstNumber.Text, out var first))
                current = new([], "起始编号须为非负整数。");
            else if (!int.TryParse(view.Count.Text, out var count))
                current = new([], "样品数量须为正整数。");
            else if (!int.TryParse(view.Repeats.Text, out var repeats))
                current = new([], "每瓶进样次数须为正整数。");
            else
                current = preview(new(view.Prefix.Text, first, count, repeats, view.FirstPosition.Text,
                    view.Order.SelectedIndex == 1, view.SkipOccupied.IsChecked == true, view.Volume.Text, view.Minutes.Text, method));

            var rows = current.Rows;
            view.Preview.ItemsSource = rows;
            view.Summary.Text = rows.Count == 0 ? "任务预览" :
                $"任务预览　{view.Count.Text} 个样品 · {rows.Count} 针";
            view.Duration.Text = rows.Count > 0 && SequenceInput.TryAcquisitionSeconds(view.Minutes.Text, out var seconds)
                ? $"采集计时合计 {(long)seconds * rows.Count / 60m:0.##} min" : "";
            view.EmptyMessage.Text = rows.Count == 0 ? "修改参数后将自动更新预览" : "";
            var notes = current.Notices.ToList();
            if (method?.RequiresPreWash == true && current.Error is null)
                notes.Add($"每针进样前清洗 1 次，每次 {method.WashVolume} µL。");
            if (current.MissingFields.Count > 0)
                notes.Add($"可先添加，运行前请补齐{string.Join("、", current.MissingFields)}。");
            view.Notice.Text = string.Join(Environment.NewLine, notes);
            view.Notice.Visibility = notes.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            view.ConfirmShared.Visibility = current.NeedsConfirmation ? Visibility.Visible : Visibility.Collapsed;
            UpdateAction();
        }

        bool Ready() => current?.CanAdd(view.ConfirmShared.IsChecked == true) == true;

        void UpdateAction()
        {
            if (current is null) return;
            add.IsEnabled = Ready();
            dialog.FooterMessage.SetResourceReference(TextBlock.ForegroundProperty, add.IsEnabled ? "ToolbarText" : "Warning");
            dialog.FooterMessage.Text = current.Error ?? (add.IsEnabled
                ? $"可添加 {current.Rows.Count} 针，添加后可用 Ctrl+Z 撤销。" : "请先核对并勾选复用瓶位确认项。");
        }
    }
}
