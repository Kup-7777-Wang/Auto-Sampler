using System.Windows;
using System.Windows.Controls;
using Autosampler.Application.Common;
using Autosampler.Application.Dilution;
using Autosampler.Domain.Instruments;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class DilutionBatchView : UserControl
{
    public DilutionBatchView() => InitializeComponent();

    internal static DilutionBatchPreview? Show(MainWindow owner, InstrumentProfile profile, Size area,
        DilutionAllocationSettings settings, Func<DilutionBatchRequest, DilutionBatchPreview> preview)
    {
        var view = new DilutionBatchView();
        var body = new ScrollViewer
        {
            MaxHeight = Math.Clamp(area.Height - 156, 170, 570),
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = view
        };
        var dialog = new WorkbenchDialog(owner, "批量添加稀释任务", "IconBatch",
            Math.Clamp(area.Width - 60, 482, 720), body);
        dialog.AddAction("取消", cancel: true);
        var add = dialog.AddAction("添加到序列", WorkbenchDialogTone.Primary);
        dialog.FooterMessage.Visibility = Visibility.Visible;

        view.FirstSource.Text = profile.Positions[0];
        view.FirstTarget.Text = settings.Target.Start;
        view.Order.ItemsSource = new[] { "从小到大", "从大到小" };
        view.Order.SelectedIndex = 0;
        view.MiddleMode.ItemsSource = new[] { "自动分配", "稍后手动指定" };
        view.MiddleMode.SelectedIndex = settings.AllocateIntermediate ? 0 : 1;
        view.MiddleHint.Text = $"超过 {profile.MaxStageFactor} 倍时需要中间瓶";

        DilutionBatchPreview? current = null;
        foreach (var input in new[] { view.Prefix, view.FirstNumber, view.Count, view.FirstSource, view.FirstTarget, view.Factor })
            input.TextChanged += (_, _) => Refresh();
        view.Order.SelectionChanged += (_, _) => Refresh();
        view.MiddleMode.SelectionChanged += (_, _) => Refresh();
        view.SkipOccupied.Checked += (_, _) => Refresh();
        view.SkipOccupied.Unchecked += (_, _) => Refresh();
        foreach (var box in new[] { view.ConfirmShared, view.ConfirmMiddle })
        {
            box.Checked += (_, _) => UpdateAction();
            box.Unchecked += (_, _) => UpdateAction();
        }
        add.Click += (_, _) => { if (Ready()) dialog.Accept(); };

        Refresh();
        return dialog.ShowWithShade(view.Prefix) == true && Ready() ? current : null;

        void Refresh()
        {
            // Any edit invalidates consent, including changes back to a previously reviewed value.
            current = null;
            add.IsEnabled = false;
            view.ConfirmMiddle.IsChecked = view.ConfirmShared.IsChecked = false;
            var twoStages = SequenceInput.TryNumber(view.Factor.Text, out var factor) &&
                factor > profile.MaxStageFactor && factor <= profile.MaxDilutionFactor;
            view.MiddleMode.Visibility = twoStages ? Visibility.Visible : Visibility.Collapsed;
            view.MiddleHint.Visibility = twoStages ? Visibility.Collapsed : Visibility.Visible;
            view.MiddleColumn.Visibility = twoStages ? Visibility.Visible : Visibility.Collapsed;
            var automatic = twoStages && view.MiddleMode.SelectedIndex == 0;

            if (!int.TryParse(view.FirstNumber.Text, out var first))
                current = new([], 0, 0, "起始编号须为非负整数。");
            else if (!int.TryParse(view.Count.Text, out var count))
                current = new([], 0, 0, $"样品数量须为 1–{profile.Positions.Count} 的整数。");
            else
                current = preview(new(view.Prefix.Text, first, count, view.FirstSource.Text, view.FirstTarget.Text,
                    view.Factor.Text, automatic, view.Order.SelectedIndex == 1, view.SkipOccupied.IsChecked == true));

            var rows = current.Rows;
            view.Preview.ItemsSource = rows;
            view.Summary.Text = rows.Count == 0 ? "任务预览" :
                $"任务预览　{rows.Count} 个样品 · {(twoStages ? "二级" : "一级")}稀释";
            view.Volume.Text = rows.Count > 0 ? $"稀释液净用量 {current.DiluentVolume:0.0} µL" : "";
            view.EmptyMessage.Text = rows.Count == 0 ? "修改参数后将自动更新预览" : "";
            var notes = current.Notices.ToList();
            if (current.Error is not null && rows.Count > 0 && automatic && rows.Any(r => r.Intermediate.Length == 0))
                notes.Insert(0, "可减少样品数量，或将中间瓶分配方式改为「稍后手动指定」。");
            else if (current.Error is null && twoStages && !automatic)
                notes.Add("添加后请补齐中间瓶位，再计算稀释。");
            view.Notice.Text = string.Join(Environment.NewLine, notes);
            view.Notice.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            view.ConfirmMiddle.Visibility = current.CanApply && current.RequiresIntermediateConfirmation
                ? Visibility.Visible : Visibility.Collapsed;
            view.ConfirmShared.Visibility = current.CanApply && current.SharedInjectionPositions.Count > 0
                ? Visibility.Visible : Visibility.Collapsed;
            UpdateAction();
        }

        bool Ready() => current?.CanAdd(view.ConfirmMiddle.IsChecked == true, view.ConfirmShared.IsChecked == true) == true;

        void UpdateAction()
        {
            if (current is null) return;
            add.IsEnabled = Ready();
            dialog.FooterMessage.SetResourceReference(TextBlock.ForegroundProperty, add.IsEnabled ? "ToolbarText" : "Warning");
            dialog.FooterMessage.Text = current.Error ??
                (current.RequiresIntermediateConfirmation && view.ConfirmMiddle.IsChecked != true ? "请先核对并勾选中间瓶空瓶确认项。" :
                 current.SharedInjectionPositions.Count > 0 && view.ConfirmShared.IsChecked != true ? "请先核对并勾选共用瓶位确认项。" :
                 $"可添加 {current.Rows.Count} 条任务，添加后可用 Ctrl+Z 撤销。");
        }
    }
}
