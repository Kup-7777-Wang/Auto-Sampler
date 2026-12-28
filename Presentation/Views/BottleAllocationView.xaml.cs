using System.Windows;
using System.Windows.Controls;
using Autosampler.Application.Dilution;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Sequences;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class BottleAllocationView : UserControl
{
    public BottleAllocationView() => InitializeComponent();

    internal static DilutionAllocationPreview? Show(MainWindow owner, InstrumentProfile profile, Size area,
        IReadOnlyList<DilutionRow> rows, IReadOnlySet<DilutionRow> selected, bool sourceSelection,
        DilutionAllocationSettings settings, bool reassign, IReadOnlyList<string> shared,
        out DilutionAllocationSettings? editedSettings)
    {
        editedSettings = null;
        var view = new BottleAllocationView();
        var body = new ScrollViewer
        {
            MaxHeight = Math.Clamp(area.Height - 160, 170, 575),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Content = view
        };
        var dialog = new WorkbenchDialog(owner, reassign ? "重新分配自动瓶位" : "自动分配瓶位",
            "IconAssign", Math.Clamp(area.Width - 60, 450, 720), body);
        var cancel = dialog.AddAction("取消", cancel: true);
        var apply = dialog.AddAction("确认分配", WorkbenchDialogTone.Primary);
        var selectionCount = selected.Count(r => r.Enabled);
        var allCount = rows.Count(r => r.Enabled);
        view.Scope.Items.Add($"全部勾选行（{allCount} 行）");
        if (selected.Count > 0)
            view.Scope.Items.Add($"选区内勾选行（{selectionCount} 行）");
        view.Scope.SelectedIndex = selected.Count > 1 ? 1 : 0;
        view.Scope.IsEnabled = selected.Count > 0;
        view.SourceMode.ItemsSource = new[] { "保留原值", "按瓶号递增", "按瓶号递减", "空白行共用一瓶" };
        if (reassign)
            view.SourceBox.Visibility = view.FactorBox.Visibility = view.FactorLabel.Visibility = Visibility.Collapsed;
        var ranges = settings;
        var busy = false;
        DilutionAllocationPreview? current = null;
        InitializeScope();
        UpdateRanges();
        Refresh();

        view.Scope.SelectionChanged += (_, _) => { InitializeScope(); Refresh(); };
        view.SourceMode.SelectionChanged += (_, _) => Refresh();
        view.Factor.TextChanged += (_, _) => Refresh();
        view.FirstSource.TextChanged += (_, _) => Refresh();
        view.UseMiddle.Click += (_, _) => Refresh();
        view.UseTarget.Click += (_, _) => Refresh();
        view.ConfirmEmpty.Click += (_, _) => UpdateAccept();
        view.EditRanges.Click += (_, _) =>
        {
            if (DilutionDialog.Settings(dialog, profile, ranges) is not { } updated) return;
            ranges = updated with { InjectionPositions = settings.InjectionPositions };
            UpdateRanges();
            Refresh();
        };
        apply.Click += (_, _) => { if (apply.IsEnabled && current?.CanApply == true) dialog.Accept(); };
        if (dialog.ShowWithShade(cancel) != true || current?.CanApply != true) return null;
        if (!ReferenceEquals(ranges, settings))
            editedSettings = ranges with { InjectionPositions = new HashSet<string>() };
        return current;

        void InitializeScope()
        {
            busy = true;
            var scoped = rows.Where(r => r.Enabled && (view.Scope.SelectedIndex == 0 || selected.Contains(r))).ToArray();
            var first = scoped.FirstOrDefault();
            var hasGap = scoped.Any(r => string.IsNullOrWhiteSpace(r.Source));
            view.FirstSource.Text = first?.Source.Trim() ?? "";
            view.SourceMode.SelectedIndex = !reassign && hasGap && sourceSelection && view.Scope.SelectedIndex == 1 ? 1 : 0;
            view.SourceMode.IsEnabled = hasGap;
            view.Factor.IsEnabled = scoped.Any(r => string.IsNullOrWhiteSpace(r.Factor));
            view.Factor.Text = "";
            busy = false;
        }

        void UpdateRanges()
        {
            static string Span(BottleRange range, InstrumentProfile p)
            {
                var a = range.Positions(p).ToArray();
                return a.Length > 0 ? $"{a[0]} → {a[^1]}" : "未设置";
            }
            view.UseTarget.Content = $"目标瓶  {Span(ranges.Target, profile)}";
            view.UseMiddle.Content = $"中间瓶  {Span(ranges.Intermediate, profile)}";
            view.UseTarget.IsChecked = ranges.AllocateTarget;
            view.UseMiddle.IsChecked = ranges.AllocateIntermediate;
        }

        void Refresh()
        {
            if (busy) return;
            var sourceMode = (SourceFill)view.SourceMode.SelectedIndex;
            view.FirstSource.IsEnabled = sourceMode != SourceFill.Keep;
            var options = ranges with
            {
                AllocateIntermediate = view.UseMiddle.IsChecked == true,
                AllocateTarget = view.UseTarget.IsChecked == true
            };
            current = DilutionAllocationPreview.Prepare(profile, rows, view.Scope.SelectedIndex == 1 ? selected : null,
                options, sourceMode, view.FirstSource.Text, view.Factor.Text, reassign);
            var count = current.Rows.Count(r => r.Changed);
            view.Preview.ItemsSource = current.Rows;
            view.Preview.Visibility = current.Rows.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            view.Summary.Text = count > 0 ? $"分配预览　更新 {count} / {current.Rows.Count} 行" : "暂无可应用的变更";
            view.Info.Text = reassign
                ? "重排蓝色「自」标记的瓶位，保留手动锁定和被引用的瓶位。"
                : "只补空白，保留已有值。超过 100 倍时才需要中间瓶。请按实际装瓶核对母液位置。";
            var notes = current.Error is { } error ? new List<string> { error } : current.Notes.ToList();
            if (current.Error is null)
            {
                if (count == 0 && notes.Count == 0)
                    notes.Add(reassign ? "没有可重排的瓶位。请检查分配区或右键解除手动锁定。" :
                        "当前范围没有可补齐的空位。若需换瓶，请右键「自动分配」选择重新分配。");
                notes.AddRange(shared);
            }
            view.Notice.Text = string.Join(Environment.NewLine, notes);
            view.Notice.Visibility = notes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            var confirmed = ranges.Confirmed && (!options.AllocateTarget || ranges.AllocateTarget) &&
                (!options.AllocateIntermediate || ranges.AllocateIntermediate);
            view.ConfirmEmpty.IsChecked = false;
            view.ConfirmEmpty.Visibility = current.HasOutputs && !confirmed ? Visibility.Visible : Visibility.Collapsed;
            UpdateAccept();
        }

        void UpdateAccept() => apply.IsEnabled = current?.CanApply == true &&
            (view.ConfirmEmpty.Visibility != Visibility.Visible || view.ConfirmEmpty.IsChecked == true);
    }
}
