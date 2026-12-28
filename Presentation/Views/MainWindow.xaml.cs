using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Autosampler.Application.Common;
using Autosampler.Application.Devices;
using Autosampler.Application.Dilution;
using Autosampler.Application.Injection;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Methods;
using Autosampler.Domain.Sequences;
using Autosampler.Infrastructure.Devices;
using Autosampler.Infrastructure.Devices.As160;
using Autosampler.Infrastructure.Persistence;
using Autosampler.Presentation.Controls;
using Microsoft.Win32;

namespace Autosampler.Presentation.Views;

public partial class MainWindow : Window, INotifyPropertyChanged
{
    private readonly InstrumentProfile Profile;
    private const string InjectionKind = "injection-sequence";
    private const int InjectionFileSchema = 2;
    private const string DilutionKind = "dilution-sequence";
    private readonly DilutionPlanner _dilutionPlanner;
    public event PropertyChangedEventHandler? PropertyChanged;
    private readonly MethodLibraryStore _methodLibrary;
    private readonly Dictionary<InjectorMethod, HashSet<string>> _methodFiles = new(ReferenceEqualityComparer.Instance);
    private GridLength _injectionMapWidth;
    private GridLength _dilutionDetailsWidth;
    private readonly double _injectionMapMinWidth;
    private readonly double _dilutionDetailsMinWidth;
    private string? _injectionPath;
    private string? _dilutionPath;
    private bool _injectionDirty;
    private bool _showInjectionValidation;
    private InjectionRunCursor _simulationCursor = new();
    private readonly InjectionRunCursor _deviceCursor = new();
    private InjectionRunCursor InjectionCursor => UsesSimulation ? _simulationCursor : _deviceCursor;
    private bool _dilutionDirty;
    private CancellationTokenSource? _running;
    private readonly HashSet<SampleTrayView> _pendingTrayRefresh = [];
    private readonly Dictionary<DataGrid, DataGridCellInfo> _positionTargets = [];
    private DataGrid? _navigatingTrayGrid;

    public ObservableCollection<InjectionRow> Injections { get; } = [];
    public ObservableCollection<DilutionRow> Dilutions { get; } = [];
    public ObservableCollection<InjectorMethod> Methods { get; } = [];
    public string MethodDirectory => _methodLibrary.DirectoryPath;

    public string TrayStatusText => string.Join("  /  ", Profile.Trays.Select(tray =>
        $"{(tray.Label == "L" ? "左盘" : tray.Label == "R" ? "右盘" : tray.Label)} {tray.Positions} 位")) + $"    ·    {DeviceModeText}";

    public MainWindow() : this(InstrumentProfile.Ic160, null, MethodLibraryStore.ForProfile(InstrumentProfile.Ic160.Id))
    {
        EnableAs160Discovery(As160Discovery.ForSerialPorts());
    }

    public MainWindow(InstrumentProfile profile, IInjectionDevice device)
        : this(profile, device, MethodLibraryStore.ForProfile(profile.Id)) { }

    internal MainWindow(InstrumentProfile profile, IInjectionDevice? device, MethodLibraryStore methodLibrary)
    {
        Profile = profile;
        _dilutionPlanner = new(profile);
        _dilutionBottles = new(profile);
        _dilutionBatchBuilder = new(profile);
        _dilutionSettings = DilutionAllocationSettings.Default(profile);
        _defaultInjectionDevice = device;
        _methodLibrary = methodLibrary;
        InitializeComponent();
        _injectionMapWidth = InjectionMapColumn.Width;
        _dilutionDetailsWidth = DilutionDetailsColumn.Width;
        _injectionMapMinWidth = InjectionMapColumn.MinWidth;
        _dilutionDetailsMinWidth = DilutionDetailsColumn.MinWidth;
        DataContext = this;
        Injections.CollectionChanged += (_, change) =>
        {
            _simulationCursor.Update(change);
            _deviceCursor.Update(change);
            QueueTrayRefresh(InjectionTrayMap);
            QueueDilutionUpdate(null);
        };
        Dilutions.CollectionChanged += (_, _) => QueueTrayRefresh(DilutionTrayMap);
        MethodWash.ItemsSource = new Choice<WashMode>[]
        {
            new("不清洗", WashMode.None), new("进样前清洗", WashMode.Before),
            new("进样后清洗", WashMode.After), new("进样前后都清洗", WashMode.BeforeAndAfter)
        };
        MethodInjection.ItemsSource = new Choice<InjectionMode>[]
        {
            new("无损", InjectionMode.Lossless), new("部分", InjectionMode.Partial), new("满环", InjectionMode.FullLoop)
        };
        ResetMethodEditor();
        ResetDilutionPreview();
        UpdateFileNames();
        UpdateSequenceSummary(TrayViewMode.Injection);
        UpdateSequenceSummary(TrayViewMode.Dilution);
        InitializeWorkflow();
        LoadMethodLibrary();
        UpdateDeviceControls();
    }

    private sealed record Choice<T>(string Label, T Value);

    private void UpdateFileNames()
    {
        UpdateFileCaption(InjectionFileName, _injectionPath, _injectionDirty);
        UpdateFileCaption(DilutionFileName, _dilutionPath, _dilutionDirty);
    }

    private static void UpdateFileCaption(TextBlock caption, string? path, bool dirty)
    {
        caption.Visibility = path is null && !dirty ? Visibility.Collapsed : Visibility.Visible;
        caption.Text = path is null ? "未保存" : (dirty ? "* " : "") + Path.GetFileName(path);
    }

    private void Attach(SequenceRow row)
    {
        row.PropertyChanged += RowChanged;
        if (row is InjectionRow injection)
            RefreshInjectionValidation(injection);
    }

    private void Detach(SequenceRow row)
    {
        row.PropertyChanged -= RowChanged;
        if (row is InjectionRow injection)
            UpdateInjectionErrorMarks(injection, []);
    }

    private void RowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SequenceRow.DisplayStatus) or nameof(SequenceRow.IsLocked)) return;
        if (e.PropertyName == nameof(SequenceRow.Status) && sender is SequenceRow task)
        {
            RecordExecution(task);
            if (task is InjectionRow injection)
                UpdateInjectionExecution(injection);
            else
                foreach (var reference in ReferencesFor(task))
                    if (Profile.ResolvePosition(reference.Position) is { } p)
                    {
                        DilutionTrayMap.UpdateExecutionAt(p);
                        OverviewTray.UpdateExecutionAt(p);
                    }
            return;
        }
        if (sender is InjectionRow timing && e.PropertyName is nameof(InjectionRow.TimeProgress) or nameof(InjectionRow.Progress) && timing == _activeInjection)
            UpdateWorkbenchStatus();
        if (e.PropertyName is nameof(SequenceRow.Number) or nameof(SequenceRow.Status) or
            nameof(InjectionRow.Progress) or nameof(InjectionRow.TimeProgress) or
            nameof(InjectionRow.ValidationMessages) or nameof(DilutionRow.Configuration))
            return;
        if (sender is InjectionRow changedInjection && e.PropertyName is nameof(InjectionRow.Enabled) or
            nameof(InjectionRow.Volume) or nameof(InjectionRow.Position) or nameof(InjectionRow.Method) or
            nameof(InjectionRow.AcquisitionTime))
            RefreshInjectionValidation(changedInjection);
        if (sender is InjectionRow && e.PropertyName == nameof(InjectionRow.Position))
            QueueDilutionUpdate(null);
        var allocateFor = sender is DilutionRow row && e.PropertyName is
            nameof(DilutionRow.Factor) or nameof(DilutionRow.Source) or nameof(DilutionRow.Intermediate) or
            nameof(DilutionRow.Destination) ? row : null;
        MarkChanged(sender is InjectionRow, allocateFor);
    }

    private void MarkChanged(bool injection, DilutionRow? allocateFor = null)
    {
        if (injection)
        {
            _injectionDirty = true;
            if (!UsesSimulation && _otherResults.Count > 0)
            {
                // A simulated result belongs only to the configuration that produced it.
                _simulationCursor = new();
                _otherResults.Clear();
                _otherInterruption = null;
            }
        }
        else
        {
            _dilutionDirty = true;
            _dilutionCalculated = false;
            QueueDilutionUpdate(allocateFor);
        }
        UpdateFileNames();
        QueueTrayRefresh(injection ? InjectionTrayMap : DilutionTrayMap);
    }

    private void NewInjection(object sender, RoutedEventArgs e)
    {
        if (!CanReplace(injection: true)) return;
        var row = new InjectionRow();
        Replace(Injections, [row]);
        _injectionPath = null;
        _injectionDirty = false;
        UpdateFileNames();
        SequenceGridEditing.FocusSampleName(InjectionGrid, row);
        StatusLine.Text = "已新建进样序列。";
    }

    private void NewDilution(object sender, RoutedEventArgs e)
    {
        if (!CanReplace(injection: false)) return;
        var row = new DilutionRow();
        Replace(Dilutions, [row]);
        _dilutionPath = null;
        _dilutionDirty = false;
        UpdateFileNames();
        ResetDilutionPreview();
        RefreshDilutionLock();
        SequenceGridEditing.FocusSampleName(DilutionGrid, row);
        StatusLine.Text = "已新建稀释序列。";
    }

    private bool CanReplace(bool injection)
    {
        SequenceGridEditing.Commit(injection ? InjectionGrid : DilutionGrid);
        if (!(injection ? _injectionDirty : _dilutionDirty))
            return true;
        var title = injection ? "进样序列" : "稀释序列";
        return MessageBox.Show(this, $"保存当前{title}的修改？", title, MessageBoxButton.YesNoCancel,
            MessageBoxImage.Question) switch
        {
            MessageBoxResult.Yes => SaveSequence(injection, saveAs: false),
            MessageBoxResult.No => true,
            _ => false
        };
    }

    private void Replace<T>(ObservableCollection<T> target, IEnumerable<T> rows) where T : SequenceRow
    {
        ClearUndo(ReferenceEquals(target, Injections));
        if (ReferenceEquals(target, Injections))
        {
            _showInjectionValidation = false;
            _lastInterruption = null;
            _otherInterruption = null;
            _otherResults.Clear();
            _positionTargets.Remove(InjectionGrid);
        }
        foreach (var row in target)
            Detach(row);
        target.Clear();
        foreach (var row in rows)
        {
            target.Add(row);
            Attach(row);
        }
        SequenceGridEditing.Renumber(target);
    }

    private void OpenInjection(object sender, RoutedEventArgs e)
    {
        var path = ChooseOpen("进样序列", ".ic-injection.json");
        if (path is null || !CanReplace(injection: true)) return;
        HandleFile(() =>
        {
            var (schema, rows) = JsonWorkspaceStore.ReadVersioned<InjectionRow[]>(path, InjectionKind, Profile.Id, InjectionFileSchema);
            VerifyRows(rows);
            foreach (var method in rows.Select(row => row.Method).OfType<InjectorMethod>())
                MethodLibraryStore.Validate(method);
            foreach (var row in rows)
            {
                if (schema == 1)
                    row.AcquisitionTime = SequenceInput.MinutesFromLegacyTime(row.AcquisitionTime);
                if (row.Method is { } method)
                    row.Method = RegisterMethod(method);
            }
            Replace(Injections, rows);
            _injectionPath = path;
            _injectionDirty = false;
            UpdateFileNames();
            StatusLine.Text = $"已作为新批次打开 {rows.Length} 行，不继承执行进度。";
        });
    }

    private void OpenDilution(object sender, RoutedEventArgs e)
    {
        var path = ChooseOpen("稀释序列", ".ic-dilution.json");
        if (path is null || !CanReplace(injection: false)) return;
        HandleFile(() =>
        {
            var rows = JsonWorkspaceStore.Read<DilutionRow[]>(path, DilutionKind, Profile.Id);
            VerifyRows(rows);
            _dilutionBottles.ClearUnusedIntermediates(rows);
            Replace(Dilutions, rows);
            _dilutionPath = path;
            _dilutionDirty = false;
            ResetDilutionPreview();
            RefreshDilutionLock();
            UpdateFileNames();
            StatusLine.Text = $"已作为新批次打开 {rows.Length} 行，请确认实际液量及空瓶。";
        });
    }

    private static void VerifyRows<T>(IEnumerable<T> rows) where T : SequenceRow
    {
        if (rows.Any(row => row is null))
            throw new InvalidDataException("序列文件含有空记录。");
    }

    private void SaveInjection(object sender, RoutedEventArgs e) => SaveSequence(true, false);
    private void SaveInjectionAs(object sender, RoutedEventArgs e) => SaveSequence(true, true);
    private void SaveDilution(object sender, RoutedEventArgs e) => SaveSequence(false, false);
    private void SaveDilutionAs(object sender, RoutedEventArgs e) => SaveSequence(false, true);

    private bool SaveSequence(bool injection, bool saveAs)
    {
        if (!SequenceGridEditing.Commit(injection ? InjectionGrid : DilutionGrid)) return false;
        var oldPath = injection ? _injectionPath : _dilutionPath;
        var name = injection ? "进样序列" : "稀释序列";
        var extension = injection ? ".ic-injection.json" : ".ic-dilution.json";
        var path = (saveAs ? null : oldPath) ?? ChooseSave(name, extension, oldPath);
        if (path is null) return false;
        return HandleFile(() =>
        {
            if (injection)
            {
                JsonWorkspaceStore.Write(path, InjectionKind, Profile.Id, Injections, InjectionFileSchema);
                _injectionPath = path;
                _injectionDirty = false;
            }
            else
            {
                RefreshDilution();
                JsonWorkspaceStore.Write(path, DilutionKind, Profile.Id, Dilutions);
                _dilutionPath = path;
                _dilutionDirty = false;
            }
            UpdateFileNames();
            StatusLine.Text = $"已保存{name}。";
        });
    }

    private string? ChooseOpen(string name, string extension, string? initialDirectory = null)
    {
        var dialog = new OpenFileDialog
        {
            Title = $"打开{name}", Filter = $"{name}|*{extension}|JSON 文件|*.json",
            InitialDirectory = Directory.Exists(initialDirectory) ? initialDirectory : ""
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private string? ChooseSave(string name, string extension, string? previous = null, string? defaultName = null)
    {
        var safeName = string.Concat((defaultName ?? name).Select(character =>
            Path.GetInvalidFileNameChars().Contains(character) ? '_' : character));
        var dialog = new SaveFileDialog
        {
            Title = $"保存{name}", Filter = $"{name}|*{extension}", DefaultExt = extension,
            FileName = previous is null ? safeName + extension : Path.GetFileName(previous),
            InitialDirectory = previous is null ? "" : Path.GetDirectoryName(previous)
        };
        return dialog.ShowDialog(this) == true ? dialog.FileName : null;
    }

    private bool HandleFile(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception error) when (IsFileError(error) || error is Win32Exception)
        {
            MessageBox.Show(this, error.Message, "文件操作失败", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private static bool IsFileError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException;

    private void SelectSequenceContextTarget(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid { IsReadOnly: false } grid)
        {
            SequenceGridEditing.SelectContextTarget(grid, e.OriginalSource as DependencyObject);
            RememberPositionTarget(grid, grid.CurrentCell);
        }
    }

    private void SequenceCellLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_running is not null) _followExecution = false;
        if (sender is not DataGrid { IsReadOnly: false } grid ||
            SequenceGridEditing.FindCell(grid, e.OriginalSource as DependencyObject) is not { } cell)
            return;

        RememberPositionTarget(grid, new DataGridCellInfo(cell));
    }

    private void PrepareSequenceContextMenu(object sender, ContextMenuEventArgs e)
    {
        if (sender is not DataGrid { IsReadOnly: false, ContextMenu: { } menu } grid)
        {
            e.Handled = true;
            return;
        }

        var selected = grid.SelectedCells;
        var fillColumns = selected.Where(cell => !cell.Column.IsReadOnly)
            .GroupBy(cell => cell.Column).Where(cells => cells.Count() > 1)
            .Select(cells => cells.Key).ToArray();
        var canPick = grid.CurrentCell.Item is InjectionRow ||
            (ReferenceEquals(grid, DilutionGrid) && GetDilutionPositionTarget(grid.CurrentCell) is not null);
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (item.Tag is "Selection")
                item.Header = $"删除所选 {selected.Select(cell => cell.Item).Distinct().Count()} 行";
            item.IsEnabled = item.Tag switch
            {
                "Fill" => fillColumns.Length > 0,
                "Series" => grid.CurrentCell.Column is { } column && SequenceGridEditing.SupportsSeriesFill(column)
                    && fillColumns.Any(SequenceGridEditing.SupportsSeriesFill),
                "Position" => canPick && grid.CurrentCell.Item is not SequenceRow { IsLocked: true },
                "Copy" => SequenceTableView.ViewedCell(grid).Item is SequenceRow,
                "Selection" => selected.Count > 0,
                _ => true
            };
        }
        if (ReferenceEquals(grid, DilutionGrid)) PrepareBottleLockMenu();
    }

    private void InsertInjection(object sender, RoutedEventArgs e) => InsertInjectionRows(1);
    private void InsertDilution(object sender, RoutedEventArgs e) => InsertDilutionRows(1);

    private void InsertMultipleInjection(object sender, RoutedEventArgs e) =>
        InsertInjectionRows(SequenceGridEditing.PromptCount(this, InjectionGrid));

    private void InsertMultipleDilution(object sender, RoutedEventArgs e) =>
        InsertDilutionRows(SequenceGridEditing.PromptCount(this, DilutionGrid));

    private void InsertInjectionRows(int count) =>
        CopyRows(InjectionGrid, Injections, count, true, source => source.CopyConfiguration());

    private void InsertDilutionRows(int count)
    {
        if (count < 1 || _dilutionDispatched || DilutionGrid.IsReadOnly || !SequenceGridEditing.Commit(DilutionGrid))
            return;
        if (SequenceTableView.ViewedCell(DilutionGrid).Item is not DilutionRow source)
        {
            StatusLine.Text = "请先选择要复制的稀释任务。";
            return;
        }
        if (_dilutionRefreshQueued) RefreshDilution();
        Insert(DilutionGrid, Dilutions, count, false, _ =>
        {
            var copy = source.CopyForNewBottles();
            _dilutionAllocationRows.Add(copy);
            return copy;
        });
        RefreshDilution();
        StatusLine.Text = $"已复制 {count} 行，原行瓶位不变。请核对新行的瓶位和母液总用量。";
    }

    private void CopyRows<T>(DataGrid grid, ObservableCollection<T> rows, int count, bool injection,
        Func<T, T> copy) where T : SequenceRow
    {
        if (SequenceTableView.ViewedCell(grid).Item is not T source)
        {
            StatusLine.Text = "请先选择要复制的行，或点击「新增空白行」。";
            return;
        }
        Insert(grid, rows, count, injection, _ => copy(source));
    }

    private void Insert<T>(DataGrid grid, ObservableCollection<T> rows, int count, bool injection,
        Func<T?, T> create) where T : SequenceRow
    {
        if (count == 0 || grid.IsReadOnly || !SequenceGridEditing.Commit(grid))
            return;
        SaveUndo(injection);
        if (!SequenceGridEditing.Insert(grid, rows, count, create, row => Attach(row)))
        {
            StatusLine.Text = "当前编辑无法提交，请修正后再插入。";
            return;
        }
        MarkChanged(injection);
        StatusLine.Text = $"已插入 {count} 行。";
    }

    private void DeleteInjection(object sender, RoutedEventArgs e) => Delete(InjectionGrid, Injections, true);
    private void DeleteDilution(object sender, RoutedEventArgs e) => Delete(DilutionGrid, Dilutions, false);

    private void Delete<T>(DataGrid grid, IList<T> rows, bool injection) where T : SequenceRow
    {
        if (!CanEditSelection(grid)) return;
        var selection = grid.SelectedCells.Select(c => c.Item).OfType<T>().ToHashSet();
        var selected = selection.Count;
        if (selected == 0) { StatusLine.Text = "请先选择要删除的行。"; return; }
        if (!injection && !CanRemoveDilutions(selection.OfType<DilutionRow>().ToHashSet())) return;
        if (selected > 1 && !ConfirmChange("删除所选行", $"将删除选中的 {selected} 整行，包含所有列。", "删除")) return;
        SaveUndo(injection);
        var count = SequenceGridEditing.Delete(grid, rows, row => Detach(row));
        if (count > 0) MarkChanged(injection);
        StatusLine.Text = count == 0 ? "请先选择要删除的行中的单元格。" : $"已删除 {count} 行。";
    }

    private void FillInjection(object sender, RoutedEventArgs e) => Fill(InjectionGrid, Injections, false);
    private void SeriesInjection(object sender, RoutedEventArgs e) => Fill(InjectionGrid, Injections, true);
    private void FillDilution(object sender, RoutedEventArgs e) => Fill(DilutionGrid, Dilutions, false);
    private void SeriesDilution(object sender, RoutedEventArgs e) => Fill(DilutionGrid, Dilutions, true);

    private void Fill<T>(DataGrid grid, IList<T> rows, bool series) where T : SequenceRow
    {
        try
        {
            if (!CanEditSelection(grid)) return;
            SaveUndo(ReferenceEquals(grid, InjectionGrid));
            var count = SequenceGridEditing.Fill(grid, rows, Profile, series, ReferenceEquals(grid, DilutionGrid)
                ? ApplyDilutionFill : null, ReferenceEquals(grid, DilutionGrid) ? CheckDilutionFill : null);
            StatusLine.Text = count == 0 ? "请选择起始单元格和下方的目标单元格。" : $"已填充 {count} 个单元格。";
        }
        catch (Exception error) when (error is InvalidOperationException or OverflowException)
        {
            StatusLine.Text = error is OverflowException ? "序列值超出可填写范围。" : error.Message;
        }
    }

    private void SampleTraysVisibilityChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is true && sender is SampleTrayView sampleTrays)
            RefreshTrayMap(sampleTrays);
    }

    private void QueueTrayRefresh(SampleTrayView map)
    {
        if (!_pendingTrayRefresh.Add(map))
            return;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(() =>
        {
            _pendingTrayRefresh.Remove(map);
            UpdateSequenceSummary(map.Mode);
            if (map.IsVisible)
                RefreshTrayMap(map);
        }));
    }

    private void UpdateSequenceSummary(TrayViewMode mode)
    {
        UpdateEditingControls();
        if (mode == TrayViewMode.Dilution)
        {
            var checkedCount = Dilutions.Count(row => row.Enabled);
            DilutionGrid.Tag = CheckState(Dilutions.Count, checkedCount);
        }
        else
        {
            var editable = Injections.Count(row => !row.IsLocked);
            InjectionGrid.Tag = editable == 0 ? CheckState(Injections.Count, Injections.Count(row => row.Enabled))
                : CheckState(editable, Injections.Count(row => !row.IsLocked && row.Enabled));
        }
        UpdateWorkbenchStatus();

        static bool? CheckState(int count, int enabled) => enabled == 0 ? false : enabled == count ? true : null;
    }

    private void RefreshTrayMap(SampleTrayView map)
    {
        map.SetLayout(Profile, GetTrayReferences(map.Mode), map.SelectedPosition,
            map.Mode == TrayViewMode.Overview ? null : GetTrayReferences(map.Mode == TrayViewMode.Injection
                ? TrayViewMode.Dilution : TrayViewMode.Injection));
        if (map.Mode != TrayViewMode.Overview)
            FocusMappedRow(map.Mode == TrayViewMode.Injection ? InjectionGrid : DilutionGrid, map);
        if (map.Mode == TrayViewMode.Dilution)
            RefreshDilutionTraySelection();
    }

    private IEnumerable<TrayReference> GetTrayReferences(TrayViewMode mode = TrayViewMode.Overview) => mode switch
    {
        TrayViewMode.Injection => Injections.SelectMany(ReferencesFor),
        TrayViewMode.Dilution => Dilutions.SelectMany(ReferencesFor),
        _ => Injections.Cast<SequenceRow>().Concat(Dilutions).SelectMany(ReferencesFor)
    };

    private static IReadOnlyList<TrayReference> ReferencesFor(SequenceRow row) => row switch
    {
        InjectionRow injection => [new(injection.Position, TrayRole.Sample, injection)],
        DilutionRow dilution =>
        [
            new(dilution.Source, TrayRole.Source, dilution),
            new(dilution.Configuration.CanEditIntermediate ? dilution.Intermediate : "", TrayRole.Intermediate, dilution),
            new(dilution.Destination, TrayRole.Target, dilution)
        ],
        _ => []
    };

    private static string PositionColumn(TrayRole role) => role switch
    {
        TrayRole.Sample => nameof(InjectionRow.Position),
        TrayRole.Source => nameof(DilutionRow.Source),
        TrayRole.Intermediate => nameof(DilutionRow.Intermediate),
        TrayRole.Target => nameof(DilutionRow.Destination),
        _ => throw new ArgumentOutOfRangeException(nameof(role))
    };

    private void SequenceCurrentCellChanged(object? sender, EventArgs e)
    {
        if (sender is DataGrid grid)
        {
            if (!ReferenceEquals(_navigatingTrayGrid, grid) && grid.IsKeyboardFocusWithin && grid.CurrentCell.IsValid)
                RememberPositionTarget(grid, grid.CurrentCell);
            SequenceTableView.SetViewedRow(grid, SequenceTableView.ViewedCell(grid).Item as SequenceRow);
            var map = ReferenceEquals(grid, InjectionGrid) ? InjectionTrayMap : DilutionTrayMap;
            if (map is { IsVisible: true })
                FocusMappedRow(grid, map);
            if (ReferenceEquals(grid, DilutionGrid))
                UpdateDilutionDetails();
        }
    }

    private void FocusMappedRow(DataGrid grid, SampleTrayView map)
    {
        UpdatePositionEntryHint(grid);
        var cell = SequenceTableView.ViewedCell(grid);
        if ((!cell.IsValid || !grid.IsKeyboardFocusWithin) &&
            _positionTargets.TryGetValue(grid, out var target) && grid.Items.Contains(target.Item))
            cell = target;
        if (cell.Item is not SequenceRow row)
        {
            map.FocusRow(null, [], null);
            return;
        }
        var references = ReferencesFor(row);
        var positionInColumn = references.FirstOrDefault(reference => PositionColumn(reference.Role) == cell.Column?.SortMemberPath);
        map.FocusRow(row, references.Select(reference => Profile.ResolvePosition(reference.Position)).OfType<string>(),
            Profile.ResolvePosition(positionInColumn?.Position ?? ""));
    }

    private void NavigateTrayReference(object? sender, TrayReference reference)
    {
        var injection = reference.Row is InjectionRow;
        var grid = injection ? InjectionGrid : DilutionGrid;
        if (!grid.Items.Contains(reference.Row))
            return;

        _navigatingTrayGrid = grid;
        _positionTargets.Remove(grid);
        if (!injection)
            ExitDilutionPositionMode();
        try
        {
            MainTabs.SelectedItem = injection ? InjectionTab : DilutionTab;
            var column = grid.Columns.Single(candidate => candidate.SortMemberPath == PositionColumn(reference.Role));
            SequenceGridEditing.Commit(grid);
            grid.ScrollIntoView(reference.Row, column);
            grid.SelectedCells.Clear();
            grid.CurrentCell = new DataGridCellInfo(reference.Row, column);
            grid.SelectedCells.Add(grid.CurrentCell);
            grid.Focus();
        }
        finally
        {
            _navigatingTrayGrid = null;
            UpdatePositionEntryHint(grid);
        }
    }

    private sealed record PositionEntry(SequenceRow Row, string Field, string Position, Action<string> Apply);

    private static PositionEntry? PositionEntryFor(DataGridCellInfo cell) => cell switch
    {
        { Item: InjectionRow { IsLocked: false } row, Column.SortMemberPath: nameof(InjectionRow.Position) }
            => new(row, "样品位置", row.Position, value => row.Position = value),
        _ => null
    };

    private void RememberPositionTarget(DataGrid grid, DataGridCellInfo target)
    {
        if (ReferenceEquals(grid, DilutionGrid))
        {
            RememberDilutionPositionTarget(target);
            return;
        }
        if (!ReferenceEquals(grid, InjectionGrid))
            return;
        if (!grid.IsReadOnly && PositionEntryFor(target) is not null)
            _positionTargets[grid] = target;
        else
            _positionTargets.Remove(grid);

        UpdatePositionEntryHint(grid);
    }

    private PositionEntry? ActivePositionEntry(DataGrid grid) =>
        !grid.IsReadOnly && _positionTargets.TryGetValue(grid, out var target) && grid.Items.Contains(target.Item)
            ? PositionEntryFor(target) : null;

    private void UpdatePositionEntryHint(DataGrid grid)
    {
        if (!ReferenceEquals(grid, InjectionGrid))
            return;
        var entry = ActivePositionEntry(grid);
        InjectionTrayMap?.SetPositionEntryHint(entry is null ? null : $"第 {entry.Row.Number} 行 · {entry.Field}：再次点击可编辑，或点击盘面填入");
    }

    private void FillPositionFromTray(object? sender, TrayWellClickEventArgs e)
    {
        if (sender is not SampleTrayView map)
            return;
        if (ReferenceEquals(map, DilutionTrayMap))
        {
            FillDilutionPositionFromTray(e);
            return;
        }
        var grid = InjectionGrid;
        if (ActivePositionEntry(grid) is not { } entry)
            return;

        SequenceGridEditing.Commit(grid);
        ClearUndo(true);
        entry.Apply(e.Position);
        e.Handled = true;
        StatusLine.Text = $"第 {entry.Row.Number} 行的{entry.Field}已设为 {e.Position}。";
    }

    private void ToggleInjectionMap(object sender, RoutedEventArgs e)
    {
        var show = InjectionMapPanel.Visibility != Visibility.Visible;
        if (!show)
            _injectionMapWidth = InjectionMapColumn.Width;
        InjectionMapColumn.MinWidth = show ? _injectionMapMinWidth : 0;
        InjectionMapColumn.Width = show ? _injectionMapWidth : new GridLength(0);
        InjectionMapPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        InjectionSplitter.Visibility = InjectionMapPanel.Visibility;
        ToggleInjectionMapButton.Content = show ? "收起盘面" : "展开盘面";
    }

    private void OpenTrayOverview(object? sender, EventArgs e)
    {
        MainTabs.SelectedItem = TrayOverviewTab;
        if (sender is SampleTrayView { SelectedPosition: { } position })
            OverviewTray.SetLayout(Profile, GetTrayReferences(), position);
    }

    private void ToggleDilutionDetails(object sender, RoutedEventArgs e) =>
        ShowDilutionDetails(DilutionDetailsPanel.Visibility != Visibility.Visible);

    private void ShowDilutionDetails(bool show)
    {
        if (show == (DilutionDetailsPanel.Visibility == Visibility.Visible))
            return;
        if (!show)
            _dilutionDetailsWidth = DilutionDetailsColumn.Width;
        DilutionDetailsColumn.MinWidth = show ? _dilutionDetailsMinWidth : 0;
        DilutionDetailsColumn.Width = show ? _dilutionDetailsWidth : new GridLength(0);
        DilutionDetailsPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DilutionSplitter.Visibility = DilutionDetailsPanel.Visibility;
        ToggleDilutionDetailsButton.Content = show ? "收起详情" : "展开详情";
    }

    private void PickInjectionPosition(object sender, RoutedEventArgs e)
    {
        SequenceGridEditing.Commit(InjectionGrid);
        if (InjectionGrid.CurrentCell.Item is not InjectionRow row)
        {
            StatusLine.Text = "请先选择一条进样记录。";
            return;
        }
        if (row.IsLocked) { LockedHint(); return; }
        ChoosePosition(row, "样品位置", row.Position, position => row.Position = position);
    }

    private void ChoosePosition(SequenceRow row, string field, string currentPosition, Action<string> apply)
    {
        var picker = new SampleTrayPicker(Profile, GetTrayReferences(), currentPosition,
            $"第 {row.Number} 行 · 选择{field}") { Owner = this };
        if (picker.ShowDialog() == true && picker.SelectedPosition is { } position)
        {
            ClearUndo(true);
            apply(position);
            StatusLine.Text = $"第 {row.Number} 行的{field}已设为 {position}。";
        }
    }

    private void RunInjection(object sender, RoutedEventArgs e)
    {
        if (_running is not null || _exitInProgress || _serialSettingsOpen || _diagnosticsOpen || _recoveringAs160) return;
        if (!SequenceGridEditing.Commit(InjectionGrid))
        {
            var message = InjectionGrid.CurrentItem is InjectionRow row
                ? $"第 {row.Number} 行仍有内容无法提交，请检查正在编辑的单元格。"
                : "当前编辑无法提交，请检查进样序列中的输入。";
            ShowInjectionStartWarning([], message);
            return;
        }

        var issues = new List<SequenceValidationIssue>();
        var jobs = BuildJobs(issues);
        _showInjectionValidation = issues.Count > 0;
        if (_showInjectionValidation)
        {
            ShowInjectionStartWarning(issues);
            return;
        }
        if (jobs.Count == 0)
        {
            var message = Injections.Count == 0 ? "进样序列为空，请先添加进样行。"
                : InjectionCursor.NextIndex >= Injections.Count ? "已到序列末尾，请添加新的进样行。"
                : InjectionCursor.NextIndex > 0 ? "续跑位置之后没有勾选的进样任务。"
                : "请至少勾选一行进样任务。";
            ShowInjectionStartWarning([], message);
            return;
        }
        if (InjectionDevice is not { } device)
        {
            ShowInjectionStartWarning([], "请先连接 AS160。");
            return;
        }
        if (ReviewInjection(jobs, false) && CheckAs160Start(device))
            _sequenceRunTask = RunInjectionAsync(device, jobs);
    }

    private async Task RunInjectionAsync(IInjectionDevice device, IReadOnlyList<InjectionJob> jobs)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _running = cancellation;
        _runJobs = jobs;
        _followExecution = true;
        _lastInterruption = null;
        BeginRunLog(true);
        SetRunning(true);
        var cursor = InjectionCursor;
        var mode = UsesSimulation ? "模拟" : "实机";
        InjectionRow? attempted = null;
        StatusLine.Text = $"{mode}从第 {jobs[0].Row.Number} 行运行，共 {jobs.Count} 针。";
        try
        {
            await new InjectionSequenceRunner(device).RunAsync(jobs, cancellation.Token, row =>
            {
                attempted = _activeInjection = row;
                row.IsLocked = true;
                cursor.RecordAttempt(Injections.IndexOf(row));
            }, _shutdown.Token);
            var interrupted = Injections.Count(r => r.Status is "运行异常" or "已停止");
            StatusLine.Text = $"{mode}本次完成 {jobs.Count} 针。" +
                (interrupted == 0 ? "" : $"本批另有 {interrupted} 针中断，请核对运行记录。");
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (attempted is { Status: not "已完成" })
                InterruptInjection(attempted, "已停止");
            StatusLine.Text = "序列已停止。";
        }
        catch (Exception error)
        {
            if (attempted is { Status: not "已完成" })
                InterruptInjection(attempted, "运行异常", error.Message);
            StatusLine.Text = $"序列异常：{error.Message}";
            if (!_exitInProgress)
                MessageBox.Show(this, error.Message, "序列异常", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _running = null;
            _activeInjection = null;
            _runJobs = [];
            SetRunning(false);
        }
    }

    private IReadOnlyList<InjectionJob> BuildJobs(List<SequenceValidationIssue> issues)
    {
        var jobs = new List<InjectionJob>();
        var rowIssues = new List<SequenceValidationIssue>();
        foreach (var row in Injections.Skip(InjectionCursor.NextIndex))
        {
            row.Progress = 0;
            row.TimeProgress = "—";
            rowIssues.Clear();
            if (InjectionValidation.Check(row, Profile, rowIssues, requirePositiveVolume: !UsesSimulation) is { } job)
                jobs.Add(job);
            UpdateInjectionErrorMarks(row, rowIssues);
            issues.AddRange(rowIssues);
        }
        return jobs;
    }

    private void RefreshInjectionValidation(InjectionRow row)
    {
        if (row.IsLocked || Injections.IndexOf(row) < InjectionCursor.NextIndex)
            return;
        if (!_showInjectionValidation)
        {
            UpdateInjectionErrorMarks(row, []);
            return;
        }
        var issues = new List<SequenceValidationIssue>();
        InjectionValidation.Check(row, Profile, issues, requirePositiveVolume: !UsesSimulation);
        UpdateInjectionErrorMarks(row, issues);
    }

    private static void UpdateInjectionErrorMarks(InjectionRow row, IReadOnlyList<SequenceValidationIssue> issues)
    {
        row.ValidationMessages = issues.Count == 0
            ? ReadOnlyDictionary<string, string>.Empty
            : issues.ToDictionary(issue => issue.FieldKey, issue => issue.Detail);
        row.Status = !row.Enabled ? "未勾选" : issues.Count == 0 ? "待进样" : "参数有误";
    }

    private DataGridColumn? InjectionColumn(string field) =>
        InjectionGrid.Columns.FirstOrDefault(column => column.SortMemberPath == field);

    private void ShowInjectionStartWarning(IReadOnlyList<SequenceValidationIssue> issues, string? blockingMessage = null)
    {
        var sorted = issues.OrderBy(issue => issue.Row.Number)
            .ThenBy(issue => InjectionColumn(issue.FieldKey)?.DisplayIndex ?? int.MaxValue)
            .ToArray();
        StatusLine.Text = blockingMessage ?? $"发现 {issues.Select(issue => issue.Row).Distinct().Count()} 行配置错误。";
        var target = SequenceValidationDialog.Show(this, "进样序列校验失败", GetCurrentMonitorWorkArea(), sorted, blockingMessage);
        if (target is null || !Injections.Contains(target.Row) || InjectionColumn(target.FieldKey) is not { } column)
            return;

        MainTabs.SelectedItem = InjectionTab;
        SequenceGridEditing.SelectCell(InjectionGrid, target.Row, column);
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!ReferenceEquals(InjectionGrid.CurrentCell.Item, target.Row) || InjectionGrid.CurrentCell.Column != column)
                return;
            InjectionGrid.UpdateLayout();
            SequenceGridEditing.FindCell(InjectionGrid, column.GetCellContent(target.Row))?.Focus();
            RememberPositionTarget(InjectionGrid, InjectionGrid.CurrentCell);
        });
    }

    private void SetRunning(bool running)
    {
        UpdateDeviceControls();
        ProgressColumn.DisplayIndex = running && !_dilutionRunning ? 5 : 8;
        InjectionGrid.IsReadOnly = running;
        if (running)
            _positionTargets.Remove(InjectionGrid);
        UpdatePositionEntryHint(InjectionGrid);
        InjectionFileActions.IsEnabled = !running;
        MethodWorkspace.IsEnabled = !running;
        if (running)
        {
            ClearUndo(true);
            if (_dilutionRunning) { _followExecution = true; ClearUndo(false); }
        }
        else
        {
            EndRunLog();
            SyncInjectionLocks();
            UpdateSequenceSummary(TrayViewMode.Injection);
        }
        RefreshDilutionLock();
        UpdateEditingControls();
        UpdateWorkbenchStatus();
    }

    private async void StopSequence(object sender, RoutedEventArgs e)
    {
        if (_running is not null)
        {
            if (!_running.IsCancellationRequested && _as160Device is not null)
                StatusLine.Text = "正在停止实机序列并等待设备恢复空闲。";
            StopActiveSequence();
        }
        else
            await (_deviceRecoveryTask = RecoverAs160Async());
    }

    private void StopActiveSequence()
    {
        if (_running is not { IsCancellationRequested: false } active) return;
        LogRunEvent(_activeInjection as SequenceRow ?? _activeDilutionRow, "请求停止", "等待操作结束");
        active.Cancel();
        UpdateDeviceControls();
    }

    private void NewMethod(object sender, RoutedEventArgs e)
    {
        if (!LeaveMethod()) return;
        SelectMethod(null);
        ResetMethodEditor();
        MethodName.Focus();
    }

    private void ResetMethodEditor()
    {
        MethodName.Text = "";
        MethodWash.SelectedValue = WashMode.None;
        MethodWashVolume.Text = "0";
        MethodInjection.SelectedValue = InjectionMode.Lossless;
        MethodExcess.Text = "0";
        MethodExcess.IsEnabled = false;
        _savedMethodDraft = CaptureMethodDraft();
        UpdateMethodSummary();
    }

    private void OpenMethod(object sender, RoutedEventArgs e)
    {
        var path = ChooseOpen("进样器方法", MethodLibraryStore.FileExtension, MethodDirectory);
        if (path is null) return;
        HandleFile(() =>
        {
            var method = _methodLibrary.Read(path);
            if (!LeaveMethod()) return;
            SelectMethod(SaveToLibrary(method, path));
            StatusLine.Text = $"已导入方法 {method.Name}。";
        });
    }

    private void SaveMethod(object sender, RoutedEventArgs e) => TrySaveMethodEditor();

    private bool TrySaveMethodEditor() => HandleFile(() =>
    {
        var method = ReadMethodEditor();
        ValidateEditedMethod(method);
        var saved = SaveToLibrary(method);
        SelectSavedMethod(saved);
        StatusLine.Text = $"已保存「{saved.DisplayName}」到方法库。";
    });

    private void SelectSavedMethod(InjectorMethod saved)
    {
        var prior = _editingMethod;
        SelectMethod(saved);
        if (prior != saved) _priorMethodVersion = prior;
        UpdateMethodSummary();
    }

    private void ExportMethod(object sender, RoutedEventArgs e)
    {
        var method = ReadMethodEditor();
        if (!HandleFile(() => ValidateEditedMethod(method))) return;
        var path = ChooseSave("进样器方法", MethodLibraryStore.FileExtension, defaultName: method.Name);
        if (path is null) return;
        HandleFile(() =>
        {
            _methodLibrary.Write(path, method);
            if (_methodLibrary.ContainsFile(path))
                SelectSavedMethod(RegisterMethod(method, path));
            // An external copy does not replace the version currently selected in the library.
            StatusLine.Text = CaptureMethodDraft() != _savedMethodDraft
                ? $"已导出「{method.Name}」。要在进样表中选用这些修改，请保存到方法库。"
                : $"已导出「{method.Name}」。";
        });
    }

    private void OpenMethodDirectory(object sender, RoutedEventArgs e)
    {
        HandleFile(() =>
        {
            Directory.CreateDirectory(MethodDirectory);
            using var process = Process.Start(new ProcessStartInfo(MethodDirectory) { UseShellExecute = true });
        });
    }

    private static void ValidateEditedMethod(InjectorMethod method)
    {
        MethodLibraryStore.Validate(method);
        if (method.PreWashError() is { } error)
            throw new InvalidDataException(error);
    }

    private InjectorMethod ReadMethodEditor()
    {
        var name = MethodName.Text.Trim();
        var wash = (WashMode)MethodWash.SelectedValue;
        var mode = (InjectionMode)MethodInjection.SelectedValue;
        decimal? excess = null;
        if (mode == InjectionMode.FullLoop && SequenceInput.TryNumber(MethodExcess.Text, out var excessValue))
            excess = excessValue;
        var selected = _editingMethod;
        var method = new InjectorMethod(Guid.NewGuid(), name, wash, -1m, mode, excess);
        if (SequenceInput.TryNumber(MethodWashVolume.Text, out var washVolume))
            method = method with { WashVolume = washVolume };
        return selected is not null && SameParameters(method, selected) ? selected : method;
    }

    private static bool SameParameters(InjectorMethod first, InjectorMethod second) =>
        first.Name == second.Name && first.Wash == second.Wash && first.WashVolume == second.WashVolume &&
        first.Injection == second.Injection && first.ExcessVolume == second.ExcessVolume;

    private void LoadMethodLibrary()
    {
        IReadOnlyList<string> paths;
        try
        {
            paths = _methodLibrary.ListFiles();
        }
        catch (Exception error) when (IsFileError(error))
        {
            StatusLine.Text = $"方法目录读取失败：{error.Message}";
            return;
        }

        var failed = 0;
        foreach (var path in paths)
        {
            try
            {
                RegisterMethod(_methodLibrary.Read(path), path);
            }
            catch (Exception error) when (IsFileError(error))
            {
                failed++;
            }
        }
        if (paths.Count > 0)
            StatusLine.Text = failed == 0
                ? $"已自动加载 {_methodFiles.Count} 个进样器方法。"
                : $"已自动加载 {_methodFiles.Count} 个进样器方法，{failed} 个文件读取失败。";
    }

    private InjectorMethod SaveToLibrary(InjectorMethod method, string? sourcePath = null)
    {
        if (sourcePath is not null && _methodLibrary.ContainsFile(sourcePath))
            return RegisterMethod(method, sourcePath);

        if (FindMethod(method) is { } existing &&
            _methodFiles.TryGetValue(existing, out var files) && files.Any(File.Exists))
            return existing;
        return RegisterMethod(method, _methodLibrary.Add(method));
    }

    private InjectorMethod? FindMethod(InjectorMethod method) =>
        Methods.FirstOrDefault(item => item.Id == method.Id && SameParameters(item, method));

    private InjectorMethod RegisterMethod(InjectorMethod method, string? libraryPath = null)
    {
        var registered = FindMethod(method);
        if (registered is null)
        {
            var displayName = method.Name;
            for (var version = 2; Methods.Any(item => item.DisplayName == displayName); version++)
                displayName = $"{method.Name}（版本 {version}）";
            method.DisplayName = displayName;
            Methods.Add(method);
            registered = method;
        }
        if (libraryPath is not null)
        {
            foreach (var previousPaths in _methodFiles.Values)
                previousPaths.Remove(libraryPath);
            if (!_methodFiles.TryGetValue(registered, out var paths))
            {
                paths = new(StringComparer.OrdinalIgnoreCase);
                _methodFiles.Add(registered, paths);
            }
            paths.Add(libraryPath);
        }
        return registered;
    }

    private void LoadInjectionMethodOptions(object sender, RoutedEventArgs e)
    {
        if (sender is not ComboBox { DataContext: InjectionRow row } editor)
            return;

        BindingOperations.ClearBinding(editor, ComboBox.SelectedItemProperty);
        editor.ItemsSource = row.Method is { } current && !Methods.Contains(current)
            ? Methods.Prepend(current).ToArray()
            : Methods;
        editor.SetBinding(ComboBox.SelectedItemProperty, new Binding(nameof(InjectionRow.Method))
        {
            Mode = BindingMode.TwoWay
        });
        Dispatcher.BeginInvoke(DispatcherPriority.Input, (Action)(() =>
        {
            if (!editor.IsLoaded || !IsActiveMethodEditor(editor))
                return;
            if (editor.HasItems)
            {
                editor.Focus();
                editor.IsDropDownOpen = true;
            }
            else
            {
                StatusLine.Text = "请先保存或导入进样器方法。";
                SequenceGridEditing.Commit(InjectionGrid);
            }
        }));
    }

    private bool IsActiveMethodEditor(ComboBox editor) =>
        ReferenceEquals(InjectionGrid.CurrentCell.Item, editor.DataContext) &&
        InjectionGrid.CurrentCell.Column?.SortMemberPath == nameof(InjectionRow.Method) &&
        SequenceGridEditing.FindCell(InjectionGrid, editor) is { IsEditing: true };

    private void CommitInjectionMethodChoice(object sender, EventArgs e)
    {
        if (sender is ComboBox editor && IsActiveMethodEditor(editor))
            Dispatcher.BeginInvoke(DispatcherPriority.Input, (Action)(() =>
            {
                if (IsActiveMethodEditor(editor))
                    SequenceGridEditing.Commit(InjectionGrid);
            }));
    }

    private void DeleteMethod(object sender, RoutedEventArgs e)
    {
        if (MethodList.SelectedItem is not InjectorMethod method)
            return;

        if (!LeaveMethod() || !ConfirmChange("移除方法", $"移除「{method.DisplayName}」？已引用该版本的 {Injections.Count(r => r.Method == method)} 行保留原参数。", "移除")) return;
        if (_methodFiles.TryGetValue(method, out var paths))
        {
            if (!HandleFile(() => _methodLibrary.Archive(paths)))
                return;
            _methodFiles.Remove(method);
        }
        _removedMethod = method;
        RestoreMethodButton.Visibility = Visibility.Visible;
        SelectMethod(null);
        Methods.Remove(method);
        ResetMethodEditor();
        StatusLine.Text = $"已从可用方法列表删除 {method.DisplayName}。";
    }

    private void MethodSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_changingMethod) return;
        var next = MethodList.SelectedItem as InjectorMethod;
        if (!LeaveMethod()) { SelectMethod(_editingMethod, false); return; }
        SelectMethod(next);
    }

    private void LoadMethodFields(InjectorMethod method)
    {
        MethodName.Text = method.Name;
        MethodWash.SelectedValue = method.Wash;
        MethodWashVolume.Text = SequenceInput.Number(method.WashVolume);
        MethodInjection.SelectedValue = method.Injection;
        MethodExcess.Text = SequenceInput.Number(method.ExcessVolume ?? 0);
        _savedMethodDraft = CaptureMethodDraft();
    }

    private void InjectionModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MethodExcess is not null)
            MethodExcess.IsEnabled = MethodInjection.SelectedValue is InjectionMode.FullLoop;
    }

    private void MinimizeWindow(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);

    private void ToggleMaximizeWindow(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void CloseWindow(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

}
