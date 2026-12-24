using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Sequences;

namespace Autosampler.Presentation.Controls;

public enum TrayViewMode { Overview, Injection, Dilution }
public enum TrayRole { Sample, Source, Intermediate, Target, Multiple }

public sealed record TrayReference(string Position, TrayRole Role, SequenceRow Row)
{
    public string SampleName => string.IsNullOrWhiteSpace(Row.Name) ? "未命名样品" : Row.Name.Trim();

    public string Description =>
        $"{RoleText(Role)} · 第 {Row.Number} 行 · {(Row.Enabled ? "已勾选" : "未勾选")}";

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
    private IReadOnlyDictionary<string, Well> _wells = new Dictionary<string, Well>();

    public TrayViewMode Mode { get; set; }
    public bool CanNavigateReferences { get; set; }
    public string? SelectedPosition => _selected?.Position;
    public event EventHandler? SelectionChanged;
    public event EventHandler<TrayReference>? ReferenceActivated;

    public SampleTrayView() => InitializeComponent();

    public void SetLayout(InstrumentProfile profile, IEnumerable<TrayReference> references, string? selectedPosition)
    {
        var referencesByPosition = references
            .Select(reference => (Position: profile.ResolvePosition(reference.Position), Reference: reference))
            .ToLookup(item => item.Position, item => item.Reference);
        var compact = Mode != TrayViewMode.Overview;
        var layouts = profile.Trays.Select(tray => CreateLayout(tray, referencesByPosition, compact)).ToArray();
        _wells = layouts.SelectMany(tray => tray.Wells).ToDictionary(well => well.Position);
        TrayCards.ItemsSource = layouts;
        LegendItems.ItemsSource = CreateLegend();
        MapHeader.Margin = compact ? new Thickness(0, 0, 0, 6) : new Thickness(0, 0, 0, 11);
        LayoutCaption.Text = compact ? "选中表格行可定位瓶位，点击瓶位可反查序列。" : "俯视图 · 从前侧起，每排从左向右编号";
        var activePosition = profile.ResolvePosition(selectedPosition ?? "");
        Select(activePosition is null ? null : _wells.GetValueOrDefault(activePosition));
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
        LegendEntry Entry(string label, string brush) => new(label, (Brush)FindResource(brush));
        if (Mode == TrayViewMode.Dilution)
        {
            yield return Entry("母液", "TraySource");
            yield return Entry("中间瓶", "TrayIntermediate");
            yield return Entry("目标瓶", "TrayTarget");
            yield return Entry("多角色", "TrayMultiple");
            yield return Entry("当前行", "TraySelected");
        }
        else
        {
            yield return Entry("未引用", "TrayUnassigned");
            yield return Entry(Mode == TrayViewMode.Overview ? "已引用" : "进样样品", "TraySample");
            yield return Entry(Mode == TrayViewMode.Overview ? "当前选中" : "当前行", "TraySelected");
        }
    }

    private static TrayLayout CreateLayout(Tray tray, ILookup<string?, TrayReference> references, bool compact)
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
            select new Well(position, number, row, column, references[position].ToArray(), compact)
        ).ToArray();
        var range = $"{tray.Label}-1 – {tray.Label}-{tray.Positions}";
        if (compact)
            range += $"  ·  前侧 1–{tray.Columns} →";
        return new(title, range, tray.Columns, rows, columns, wells, compact);
    }

    private void PickWell(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Well well }) return;

        Select(well);
        if (CanNavigateReferences && Mode != TrayViewMode.Overview && well.References.Count == 1)
            ReferenceActivated?.Invoke(this, well.References[0]);
    }

    private void OpenReference(object sender, RoutedEventArgs e)
    {
        if (CanNavigateReferences && sender is Button { DataContext: TrayReference reference })
            ReferenceActivated?.Invoke(this, reference);
    }

    private void Select(Well? well)
    {
        SelectedName.Text = SampleNameFor(well);
        if (ReferenceEquals(_selected, well) && well is not null)
            return;
        if (_selected is not null)
            _selected.IsSelected = false;
        _selected = well;
        if (well is not null)
            well.IsSelected = true;

        SelectedLabel.Text = well is null ? "" : $"样品位 {well.Position}";
        SelectedLabel.Visibility = well is null ? Visibility.Collapsed : Visibility.Visible;
        SelectedLocation.Text = well?.Location ?? "点击圆孔查看瓶位";
        ReferenceLabel.Text = well is null ? "当前序列引用"
            : well.IsReferenced ? $"当前序列引用 · {well.References.Count} 条" : "当前序列未引用";
        ReferenceList.ItemsSource = well?.References;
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

    private sealed record TrayLayout(string Title, string Range, int Columns,
        IReadOnlyList<int> RowNumbers, IReadOnlyList<int> ColumnNumbers, IReadOnlyList<Well> Wells, bool Compact)
    {
        public double Pitch => Compact ? 23 : 36;
        public double WellAreaHeight => RowNumbers.Count * Pitch;
        public double PlateWidth => Columns * Pitch + 35;
        public Thickness CardPadding => Compact ? new(9, 4, 9, 3) : new(11, 10, 11, 10);
        public Thickness PlatePadding => Compact ? new(6, 2, 6, 2) : new(6, 4, 6, 4);
        public GridLength ColumnHeaderHeight => new(Compact ? 17 : 19);
        public double TitleSize => Compact ? 14 : 17;
        public Thickness TitleGap => Compact ? new(2, 0, 0, 4) : new(2, 0, 0, 8);
        public Visibility OrientationMark => Compact ? Visibility.Collapsed : Visibility.Visible;
    }

    private sealed record LegendEntry(string Label, Brush Swatch);

    private sealed class Well(string position, int number, int row, int column,
        IReadOnlyList<TrayReference> references, bool compact) : INotifyPropertyChanged
    {
        private bool _isSelected;
        private bool _isOnCurrentRow;

        public string Position { get; } = position;
        public int Number { get; } = number;
        public IReadOnlyList<TrayReference> References { get; } = references;
        public double Diameter => compact ? 20 : 31;
        public double FontSize => compact ? 10 : 12;
        public TrayRole? VisualRole { get; } = GetVisualRole(references, compact);
        public string Location => $"前起第 {row} 排 · 左起第 {column} 列";
        public string Description => $"{Position} · {Location}";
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

        private static TrayRole? GetVisualRole(IReadOnlyList<TrayReference> references, bool compact)
        {
            if (references.Count == 0) return null;
            if (!compact) return TrayRole.Sample;
            var first = references[0].Role;
            return references.Any(reference => reference.Role != first) ? TrayRole.Multiple : first;
        }
    }
}
