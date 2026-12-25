using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Sequences;

namespace Autosampler.Presentation.Controls;

public enum TrayViewMode { Overview, Injection, Dilution }
public enum TrayRole { Sample, Source, Intermediate, Target, Multiple }

public sealed class TrayWellClickEventArgs(string position) : EventArgs
{
    public string Position { get; } = position;
    public bool Handled { get; set; }
    public bool SelectWell { get; set; } = true;
}

public sealed record TrayReference(string Position, TrayRole Role, SequenceRow Row)
{
    public string SampleName => string.IsNullOrWhiteSpace(Row.Name) ? "未命名样品" : Row.Name.Trim();

    public string Description =>
        $"{RoleText(Role)} · 第 {Row.Number} 行 · {(Row.Enabled ? "已勾选" : "未勾选")}";

    public string Detail => Row is InjectionRow injection
        ? $"第 {Row.Number} 行 · {injection.Volume} µL" : $"{RoleText(Role)} · 第 {Row.Number} 行";

    internal static string RoleText(TrayRole role) => role switch
    {
        TrayRole.Sample => "进样样品",
        TrayRole.Source => "母液",
        TrayRole.Intermediate => "中间瓶",
        TrayRole.Target => "目标瓶",
        _ => "多角色"
    };
}

public partial class SampleTrayView : UserControl
{
    private Well? _selected;
    private SequenceRow? _currentRow;
    private InstrumentProfile? _layoutProfile;
    private IReadOnlyDictionary<string, Well> _wells = new Dictionary<string, Well>();

    public TrayViewMode Mode { get; set; }
    public bool CanNavigateReferences { get; set; }
    public bool ShowHeading { get; set; } = true;
    public bool ShowOverviewButton { get; set; }
    public string? SelectedPosition => _selected?.Position;
    public event EventHandler? SelectionChanged;
    public event EventHandler<TrayWellClickEventArgs>? WellClicked;
    public event EventHandler<TrayReference>? ReferenceActivated;
    public event EventHandler? OverviewRequested;

    public SampleTrayView() => InitializeComponent();

    public void SetPositionEntryHint(string? hint)
    {
        PositionEntryHint.Text = hint ?? "";
        PositionEntryHint.Visibility = hint is null ? Visibility.Collapsed : Visibility.Visible;
    }

    public void SetWellStates(IReadOnlySet<string>? conflicts, IReadOnlyDictionary<string, string?>? choices)
    {
        foreach (var well in _wells.Values)
            well.SetChoice(conflicts?.Contains(well.Position) == true, choices is not null,
                choices?.GetValueOrDefault(well.Position));
    }

    public void UpdateExecutionAt(string position)
    {
        if (_wells.TryGetValue(position, out var well))
            well.UpdateExecution();
    }

    public void SetLayout(InstrumentProfile profile, IEnumerable<TrayReference> references, string? selectedPosition)
    {
        if (!ReferenceEquals(_layoutProfile, profile))
        {
            _layoutProfile = profile;
            var overview = Mode == TrayViewMode.Overview;
            TrayScroll.VerticalScrollBarVisibility = overview ? ScrollBarVisibility.Auto : ScrollBarVisibility.Visible;
            var layouts = profile.Trays.Select(CreateLayout).ToArray();
            _wells = layouts.SelectMany(tray => tray.Wells).ToDictionary(well => well.Position);
            TrayCards.ItemsSource = layouts;
            LegendItems.ItemsSource = CreateLegend();
            if (Mode == TrayViewMode.Dilution)
                LegendItems.ToolTip = "单击瓶位单元格后，可从盘面填入瓶号。再次点击单元格可手动编辑。";
            LayoutCaption.Text = overview ? $"样品盘 · {profile.Positions.Count} 位" : "样品盘映射";
            MapHeader.Visibility = ShowHeading ? Visibility.Visible : Visibility.Collapsed;
            OverviewButton.Visibility = ShowOverviewButton ? Visibility.Visible : Visibility.Collapsed;
            if (overview)
            {
                RacksColumn.Width = new(4, GridUnitType.Star);
                DetailsGutter.Width = new(11);
                DetailsColumn.Width = new(1, GridUnitType.Star);
                DetailsColumn.MinWidth = 170;
                DetailsPanel.Margin = new(0);
                Grid.SetRow(DetailsPanel, 0);
                Grid.SetColumn(DetailsPanel, 2);
            }
            ReflowTray(this, null);
        }

        var referencesByPosition = references
            .Select(reference => (Position: profile.ResolvePosition(reference.Position), Reference: reference))
            .ToLookup(item => item.Position, item => item.Reference);
        foreach (var well in _wells.Values)
            well.SetReferences(referencesByPosition[well.Position].ToArray(), Mode == TrayViewMode.Overview);
        var activePosition = profile.ResolvePosition(selectedPosition ?? "");
        Select(activePosition is null ? null : _wells.GetValueOrDefault(activePosition));
    }

    private void ReflowTray(object sender, SizeChangedEventArgs? e)
    {
        if (_layoutProfile is null || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        var headerHeight = ShowHeading ? 38 : 0;
        var availableHeight = Math.Max(0, ActualHeight - headerHeight - LegendBand.ActualHeight);
        if (Mode == TrayViewMode.Overview)
        {
            TrayCards.Height = Math.Max(205, availableHeight);
            return;
        }

        var widthPerCard = (ActualWidth - 20) / Math.Max(1, _layoutProfile.Trays.Count);
        var desiredHeight = widthPerCard * 1.20 + 52;
        TrayCards.Height = Math.Clamp(desiredHeight, 198, Math.Max(198, availableHeight - 166));
    }

    private void OpenOverview(object sender, RoutedEventArgs e) => OverviewRequested?.Invoke(this, EventArgs.Empty);

    public void FocusRow(SequenceRow? row, IEnumerable<string> positions, string? preferredPosition)
    {
        _currentRow = row;
        var validPositions = positions.Where(_wells.ContainsKey).ToArray();
        var positionsOnRow = validPositions.ToHashSet();
        foreach (var well in _wells.Values)
            well.IsOnCurrentRow = positionsOnRow.Contains(well.Position);

        var position = preferredPosition is not null && positionsOnRow.Contains(preferredPosition)
            ? preferredPosition : validPositions.FirstOrDefault();
        var focus = position is null ? null : _wells[position];
        Select(focus);
        if (focus is not null)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, (Action)(() =>
            {
                if (ReferenceEquals(_selected, focus) && IsVisible)
                    FindWellButton(TrayCards, focus)?.BringIntoView();
            }));
        }
    }

    private static Button? FindWellButton(DependencyObject parent, Well well)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is Button button && ReferenceEquals(button.DataContext, well))
                return button;
            if (FindWellButton(child, well) is { } match)
                return match;
        }
        return null;
    }

    private IEnumerable<LegendEntry> CreateLegend()
    {
        LegendEntry Entry(string label, string fill, string border) =>
            new(label, (Brush)FindResource(fill), (Brush)FindResource(border));
        yield return Entry("未引用", "TrayUnassigned", "TrayWellLine");
        if (Mode == TrayViewMode.Dilution)
        {
            yield return Entry("母液", "TraySource", "TraySourceLine");
            yield return Entry("中间瓶", "TrayIntermediate", "TrayIntermediateLine");
            yield return Entry("目标瓶", "TrayTarget", "TrayTargetLine");
            yield return Entry("多角色", "TrayMultiple", "TrayMultipleLine");
            yield return Entry("冲突", "TrayConflict", "TrayConflictLine");
        }
        else
        {
            yield return Entry("已配置", "TraySample", "TraySampleLine");
            yield return Entry("当前执行样品", "TrayRunning", "TrayRunningLine");
            yield return Entry("已完成", "TrayComplete", "TrayCompleteLine");
            yield return Entry("异常", "TrayError", "TrayErrorLine");
        }
        yield return new("当前选中", Brushes.Transparent, (Brush)FindResource("TraySelected"), 2.3);
    }

    private static TrayLayout CreateLayout(Tray tray)
    {
        var title = tray.Label switch
        {
            "L" => "左盘 L",
            "R" => "右盘 R",
            _ => $"样品盘 {tray.Label}"
        };
        var rows = Enumerable.Range(1, tray.Rows).Reverse().ToArray();
        var columns = Enumerable.Range(1, tray.Columns).ToArray();
        var wells = (
            from row in rows
            from column in columns
            let number = (row - 1) * tray.Columns + column
            let position = $"{tray.Label}-{number}"
            select new Well(position, number, row, column, tray.Label)
        ).ToArray();
        return new(title, tray.Columns, rows, columns, wells, $"前侧 1 → {tray.Columns}");
    }

    private void PickWell(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Well well }) return;

        if (TryFillWell(well)) return;
        Select(well);
        if (CanNavigateReferences && Mode != TrayViewMode.Overview && well.References.Count == 1)
            ReferenceActivated?.Invoke(this, well.References[0]);
    }

    private void FillWellOnPress(object sender, MouseButtonEventArgs e)
    {
        if (sender is Button { DataContext: Well well } && TryFillWell(well))
            e.Handled = true;
    }

    private bool TryFillWell(Well well)
    {
        if (WellClicked is not { } fill) return false;
        var click = new TrayWellClickEventArgs(well.Position);
        fill(this, click);
        if (click.Handled && click.SelectWell)
            Select(well);
        return click.Handled;
    }

    private void OpenReference(object sender, RoutedEventArgs e)
    {
        if (CanNavigateReferences && sender is Button { DataContext: TrayReference reference })
            ReferenceActivated?.Invoke(this, reference);
    }

    private void Select(Well? well)
    {
        var selectionChanged = !ReferenceEquals(_selected, well);
        if (selectionChanged)
        {
            if (_selected is not null)
                _selected.IsSelected = false;
            _selected = well;
            if (well is not null)
                well.IsSelected = true;
        }

        var references = well?.References ?? [];
        var active = references.FirstOrDefault(reference => ReferenceEquals(reference.Row, _currentRow));
        active ??= references.Count == 1 ? references[0] : null;
        var row = active?.Row;
        SelectedLabel.Text = well?.Position ?? "";
        SelectedLabel.Visibility = well is null ? Visibility.Collapsed : Visibility.Visible;
        SelectedName.Text = SampleNameFor(well);
        SelectedName.Visibility = references.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectedLocation.Text = well is null ? "点击瓶位查看详情" : references.Count == 0
            ? $"{well.Location} · 当前序列未引用该瓶位" : $"{well.TrayName} · {well.Location}";
        SelectedLocation.Visibility = row is null ? Visibility.Visible : Visibility.Collapsed;

        SelectedStatus.Content = null;
        SelectedStatus.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        if (row is not null && well is not null)
        {
            SelectedStatus.SetBinding(ContentControl.ContentProperty,
                new Binding(row is DilutionRow ? "Configuration.Status" : nameof(SequenceRow.Status)) { Source = row });
            SelectedFacts.ContentTemplate = (DataTemplate)FindResource(row is InjectionRow ? "InjectionFacts" : "DilutionFacts");
            SelectedFacts.Content = new TrayFacts(row, well.TrayName, well.Location);
        }
        else
            SelectedFacts.Content = null;
        SelectedFacts.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;

        var single = references.Count == 1 && CanNavigateReferences;
        SingleReference.Visibility = single ? Visibility.Visible : Visibility.Collapsed;
        SingleReference.DataContext = single ? references[0] : null;
        ReferenceArea.Visibility = references.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        ReferenceLabel.Text = $"关联序列（{references.Count}）";
        ReferenceList.ItemsSource = references.Count > 1 ? references : null;
        if (selectionChanged)
            SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private string SampleNameFor(Well? well)
    {
        if (well is null)
            return "未选择样品";
        if (well.References.FirstOrDefault(reference => ReferenceEquals(reference.Row, _currentRow)) is { } current)
            return current.SampleName;

        var names = well.References.Select(reference => reference.SampleName).Distinct().Take(2).ToArray();
        return names.Length switch
        {
            0 => "未关联样品",
            1 => names[0],
            _ => "多个样品"
        };
    }

    private sealed record TrayLayout(string Title, int Columns,
        IReadOnlyList<int> RowNumbers, IReadOnlyList<int> ColumnNumbers, IReadOnlyList<Well> Wells, string OrientationLabel)
    {
        public double WellAreaHeight => RowNumbers.Count * 34;
        public double WellAreaWidth => Columns * 34;
    }

    private sealed record LegendEntry(string Label, Brush Swatch, Brush Outline, double Thickness = 1);

    private sealed record TrayFacts(SequenceRow Row, string TrayName, string Location);

    private sealed class Well(string position, int number, int row, int column, string trayLabel) : INotifyPropertyChanged
    {
        private bool _isSelected;
        private bool _isOnCurrentRow;

        public string Position { get; } = position;
        public int Number { get; } = number;
        public IReadOnlyList<TrayReference> References { get; private set; } = [];
        public TrayRole? VisualRole { get; private set; }
        public string Location => $"第 {row} 排 第 {column} 列";
        public string TrayName => trayLabel == "L" ? "左盘" : trayLabel == "R" ? "右盘" : trayLabel;
        public string? BlockReason { get; private set; }
        public bool IsConflict { get; private set; }
        public bool IsCandidate { get; private set; }
        public bool IsBlocked => BlockReason is not null;
        public StatusTone ExecutionTone { get; private set; }
        public string Description => BlockReason is null ? $"{Position} · {Location}" : $"{Position} · {BlockReason}";
        public bool IsReferenced => References.Count != 0;
        public bool IsOnCurrentRow
        {
            get => _isOnCurrentRow;
            set
            {
                if (_isOnCurrentRow == value) return;
                _isOnCurrentRow = value;
                PropertyChanged?.Invoke(this, new(nameof(IsOnCurrentRow)));
            }
        }
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetChoice(bool conflict, bool choosing, string? reason)
        {
            var candidate = choosing && reason is null;
            if (IsConflict == conflict && IsCandidate == candidate && BlockReason == reason)
                return;
            IsConflict = conflict;
            IsCandidate = candidate;
            BlockReason = reason;
            foreach (var property in new[] { nameof(IsConflict), nameof(IsCandidate), nameof(IsBlocked), nameof(Description) })
                PropertyChanged?.Invoke(this, new(property));
        }

        public void SetReferences(IReadOnlyList<TrayReference> references, bool overview)
        {
            References = references;
            UpdateExecution();
            var role = GetVisualRole(references, overview);
            if (VisualRole == role) return;
            VisualRole = role;
            PropertyChanged?.Invoke(this, new(nameof(VisualRole)));
        }

        public void UpdateExecution()
        {
            var statuses = References.Select(reference => reference.Row).OfType<InjectionRow>();
            var tone = StatusTone.Idle;
            foreach (var row in statuses)
            {
                if (row.Status is "等待切阀" or "采集中")
                {
                    tone = StatusTone.Running;
                    break;
                }
                if (row.Status is not ("待处理" or "待进样" or "已停止" or "未勾选" or "已完成" or ""))
                    tone = StatusTone.Error;
                else if (row.Status == "已完成" && tone == StatusTone.Idle)
                    tone = StatusTone.Complete;
            }
            if (ExecutionTone == tone)
                return;
            ExecutionTone = tone;
            PropertyChanged?.Invoke(this, new(nameof(ExecutionTone)));
        }

        private static TrayRole? GetVisualRole(IReadOnlyList<TrayReference> references, bool overview)
        {
            if (references.Count == 0) return null;
            if (overview) return TrayRole.Sample;
            var first = references[0].Role;
            return references.Any(reference => reference.Role != first) ? TrayRole.Multiple : first;
        }
    }
}
