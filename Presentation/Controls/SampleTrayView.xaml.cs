using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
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
        ? $"进样 · 第 {Row.Number} 行 · {WithUnit(injection.Volume, "µL")}" : $"稀释 · 第 {Row.Number} 行 · {RoleText(Role)}";

    internal static string WithUnit(string? value, string unit) =>
        string.IsNullOrWhiteSpace(value) ? "—" : $"{value.Trim()} {unit}";

    public string StatusText => !Row.Enabled ? "未勾选" : Row is DilutionRow dilution
        ? $"配置 {dilution.Configuration.Status} · 执行 {dilution.Status}" : Row.Status;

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
    private TrayReference[] _overviewReferences = [];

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
        {
            well.UpdateExecution();
            if (well == _selected)
                Select(well);
            if (Mode == TrayViewMode.Overview)
                UpdateChecklistAvailability();
        }
    }

    public void SetLayout(InstrumentProfile profile, IEnumerable<TrayReference> references, string? selectedPosition,
        IEnumerable<TrayReference>? otherSequence = null)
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
            OverviewTools.Visibility = overview && ShowHeading ? Visibility.Visible : Visibility.Collapsed;
            if (overview)
            {
                RacksColumn.Width = new(4, GridUnitType.Star);
                DetailsGutter.Width = new(11);
                DetailsColumn.Width = new(1, GridUnitType.Star);
                DetailsColumn.MinWidth = 208;
                DetailsPanel.Margin = new(0);
                Grid.SetRow(DetailsPanel, 0);
                Grid.SetColumn(DetailsPanel, 2);
            }
            ReflowTray(this, null);
        }

        if (Mode == TrayViewMode.Overview)
            references = _overviewReferences = references.ToArray();
        var referencesByPosition = references
            .Select(reference => (Position: profile.ResolvePosition(reference.Position), Reference: reference))
            .ToLookup(item => item.Position, item => item.Reference);
        var otherPositions = otherSequence?.Where(r => r.Row.Enabled)
            .Select(r => profile.ResolvePosition(r.Position)).OfType<string>().ToHashSet();
        foreach (var well in _wells.Values)
            well.SetReferences(referencesByPosition[well.Position].ToArray(), Mode == TrayViewMode.Overview,
                otherPositions?.Contains(well.Position) == true);
        if (Mode == TrayViewMode.Overview)
        {
            var shared = _wells.Values.Count(w => w.IsShared);
            NextShared.Visibility = shared > 0 ? Visibility.Visible : Visibility.Collapsed;
            NextShared.Content = $"◆ 共用瓶位 {shared}";
            UpdateChecklistAvailability();
        }
        var activePosition = profile.ResolvePosition(selectedPosition ?? "");
        Select(activePosition is null ? null : _wells.GetValueOrDefault(activePosition));
    }

    private void ReflowTray(object sender, SizeChangedEventArgs? e)
    {
        if (_layoutProfile is null || ActualWidth <= 0 || ActualHeight <= 0)
            return;

        var availableHeight = TrayScroll.ActualHeight;
        if (Mode == TrayViewMode.Overview)
        {
            TrayCards.Height = Math.Max(305, availableHeight);
            return;
        }

        var widthPerCard = (ActualWidth - 20) / Math.Max(1, _layoutProfile.Trays.Count);
        var desiredHeight = widthPerCard * 1.20 + 52;
        TrayCards.Height = Math.Clamp(desiredHeight, 198, Math.Max(198, availableHeight - 166));
    }

    private void OpenOverview(object sender, RoutedEventArgs e) => OverviewRequested?.Invoke(this, EventArgs.Empty);

    private void SearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        SearchPosition(sender, e);
    }

    private void SearchPosition(object sender, RoutedEventArgs e)
    {
        var query = PositionSearch.Text.Trim();
        if (query.Length > 1 && char.IsLetter(query[0]) && char.IsDigit(query[1]))
            query = query.Insert(1, "-");
        if (_layoutProfile?.ResolvePosition(query) is not { } position)
        {
            SearchMessage.Text = "未找到瓶位，请输入有效瓶号，例如 L-1 或 R-1。";
            SearchMessage.Visibility = Visibility.Visible;
            PositionSearch.Focus();
            PositionSearch.SelectAll();
            return;
        }
        Reveal(_wells[position]);
    }

    private void ShowNextShared(object sender, RoutedEventArgs e)
    {
        if (_layoutProfile is null) return;
        var shared = _layoutProfile.Positions.Select(p => _wells[p]).Where(w => w.IsShared).ToArray();
        if (shared.Length == 0) return;
        var previous = Array.FindIndex(shared, w => w == _selected);
        Reveal(shared[(previous + 1) % shared.Length]);
    }

    private void Reveal(Well well)
    {
        Select(well);
        PositionSearch.Text = well.Position;
        PositionSearch.SelectAll();
        FindWellButton(TrayCards, well)?.BringIntoView();
    }

    private void UpdateChecklistAvailability()
    {
        var running = _wells.Values.Any(w => w.ExecutionTone == StatusTone.Running);
        var any = _overviewReferences.Any(r => r.Row.Enabled);
        ChecklistButton.IsEnabled = any && !running;
        ChecklistButton.ToolTip = running ? "请在序列停止后核对装瓶清单" :
            any ? "按左右盘的物理顺序预览和打印已勾选任务" : "请先勾选进样或稀释任务";
    }

    private void OpenChecklist(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is { } owner && _layoutProfile is not null && ChecklistButton.IsEnabled)
            TrayChecklist.Show(owner, _layoutProfile, _overviewReferences);
    }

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
            yield return Entry(Mode == TrayViewMode.Overview ? "已引用" : "待进样", "TraySample", "TraySampleLine");
        }
        yield return Entry("部分完成", "TrayRightText", "TrayRightText");
        yield return Entry("执行中", "TrayRunning", "TrayRunningLine");
        yield return Entry("已完成", "TrayComplete", "TrayCompleteLine");
        yield return Entry("已停止", "StateStoppedFill", "StateStoppedText");
        yield return Entry("未勾选", "StateSkippedFill", "ScrollThumb");
        yield return Entry("异常", "TrayError", "TrayErrorLine");
        yield return new("选中", Brushes.Transparent, (Brush)FindResource("TraySelected"), 2.3);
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
        SelectedName.Text = active?.Row is DilutionRow
            ? $"{active.SampleName} · {TrayReference.RoleText(active.Role)}" : SampleNameFor(well);
        SelectedName.Visibility = references.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectedLocation.Text = well is null ? "点击瓶位查看详情" : references.Count == 0
            ? $"{well.Location} · 当前序列未引用该瓶位" : $"{well.TrayName} · {well.Location}";
        SelectedLocation.Visibility = row is null ? Visibility.Visible : Visibility.Collapsed;

        SearchMessage.Visibility = Visibility.Collapsed;
        if (Mode == TrayViewMode.Overview && selectionChanged)
            PositionSearch.Text = well?.Position ?? "";
        SelectedStatus.Content = row is null ? null : row.Enabled ? row.Status : "未勾选";
        // 关联多行时，单行的“已完成”不能代表整瓶。
        SelectedStatus.Visibility = references.Count == 1 ? Visibility.Visible : Visibility.Collapsed;
        ExecutionSummary.Text = well?.Summary ?? "";
        ExecutionSummary.Visibility = ExecutionSummary.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        SharedHint.Visibility = well?.IsShared == true ? Visibility.Visible : Visibility.Collapsed;
        if (row is not null && well is not null)
        {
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
        ReferenceList.ItemsSource = references.Count > 1 ? references.ToArray() : null;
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

    private sealed record TrayFacts(SequenceRow Row, string TrayName, string Location)
    {
        public string Volume => TrayReference.WithUnit((Row as InjectionRow)?.Volume, "µL");
        public string AcquisitionTime => TrayReference.WithUnit((Row as InjectionRow)?.AcquisitionTime, "min");
        public string Intermediate => Row is DilutionRow { Configuration.CanEditIntermediate: true } dilution
            ? string.IsNullOrWhiteSpace(dilution.Intermediate) ? "待分配" : dilution.Intermediate
            : "—";
    }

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
        public bool IsShared { get; private set; }
        public bool IsPartial { get; private set; }
        public string Summary { get; private set; } = "";
        public string Description => string.Join("\n", new[]
        {
            $"{Position} · {Location}", BlockReason, IsShared ? "进样和稀释共用，请核对用途" : null,
            Summary, References.Count == 1 ? $"{References[0].SampleName} · {References[0].StatusText}" : null
        }.Where(s => !string.IsNullOrEmpty(s)));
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

        public void SetReferences(IReadOnlyList<TrayReference> references, bool overview, bool usedElsewhere)
        {
            References = references;
            var enabled = references.Where(r => r.Row.Enabled).ToArray();
            IsShared = usedElsewhere && enabled.Length != 0 ||
                enabled.Any(r => r.Row is InjectionRow) && enabled.Any(r => r.Row is DilutionRow);
            PropertyChanged?.Invoke(this, new(nameof(IsShared)));
            UpdateExecution();
            var role = GetVisualRole(references, overview);
            if (VisualRole == role) return;
            VisualRole = role;
            PropertyChanged?.Invoke(this, new(nameof(VisualRole)));
        }

        public void UpdateExecution()
        {
            var progress = TrayProgress.From(References);
            ExecutionTone = progress.Tone;
            IsPartial = progress.IsPartial;
            Summary = progress.Summary;
            PropertyChanged?.Invoke(this, new(nameof(Description)));
            PropertyChanged?.Invoke(this, new(nameof(IsPartial)));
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
