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
using Autosampler.Infrastructure.Persistence;
using Autosampler.Presentation.Controls;
using Microsoft.Win32;

namespace Autosampler.Presentation.Views;

public partial class MainWindow : Window
{
    private readonly InstrumentProfile Profile;
    private const string InjectionKind = "injection-sequence";
    private const int InjectionFileSchema = 2;
    private const string DilutionKind = "dilution-sequence";
    private readonly DilutionPlanner _dilutionPlanner;
    private readonly InjectionSequenceRunner _sequenceRunner;
    private readonly MethodLibraryStore _methodLibrary;
    private readonly Dictionary<InjectorMethod, HashSet<string>> _methodFiles = new(ReferenceEqualityComparer.Instance);
    private readonly GridLength _injectionMapHeight;
    private readonly GridLength _dilutionDetailsHeight;
    private string? _injectionPath;
    private string? _dilutionPath;
    private bool _injectionDirty;
    private bool _dilutionDirty;
    private bool _hasDilutionPreview;
    private CancellationTokenSource? _running;
    private readonly HashSet<SampleTrayView> _pendingTrayRefresh = [];

    public ObservableCollection<InjectionRow> Injections { get; } = [];
    public ObservableCollection<DilutionRow> Dilutions { get; } = [];
    public ObservableCollection<InjectorMethod> Methods { get; } = [];
    public string MethodDirectory => _methodLibrary.DirectoryPath;
    public IReadOnlyList<string> Positions => Profile.Positions;
    public string InstrumentDescription => $"{Profile.Name}   |   {string.Join("  /  ", Profile.Trays.Select(tray => $"{tray.Label}-1–{tray.Label}-{tray.Positions}"))}";

    public MainWindow() : this(InstrumentProfile.Ic160, new SimulatedInjectionDevice()) { }

    public MainWindow(InstrumentProfile profile, IInjectionDevice device)
        : this(profile, device, MethodLibraryStore.ForProfile(profile.Id)) { }

    internal MainWindow(InstrumentProfile profile, IInjectionDevice device, MethodLibraryStore methodLibrary)
    {
        Profile = profile;
        _dilutionPlanner = new(profile);
        _sequenceRunner = new(device);
        _methodLibrary = methodLibrary;
        InitializeComponent();
        _injectionMapHeight = InjectionMapRow.Height;
        _dilutionDetailsHeight = DilutionDetailsRow.Height;
        DataContext = this;
        Injections.CollectionChanged += (_, _) => QueueTrayRefresh(InjectionTrayMap);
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
        LoadMethodLibrary();
    }

    private sealed record Choice<T>(string Label, T Value);

    private void UpdateFileNames()
    {
        InjectionFileName.Text = Label(_injectionPath, _injectionDirty);
        DilutionFileName.Text = Label(_dilutionPath, _dilutionDirty);
    }

    private static string Label(string? path, bool dirty) =>
        $"{(path is null ? "未命名" : Path.GetFileName(path))}{(dirty ? " *" : "")}";

    private void Attach(SequenceRow row) => row.PropertyChanged += RowChanged;
    private void Detach(SequenceRow row) => row.PropertyChanged -= RowChanged;

    private void RowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SequenceRow.Number) or nameof(SequenceRow.Status) or
            nameof(InjectionRow.Progress) or nameof(InjectionRow.TimeProgress))
            return;
        MarkChanged(sender is InjectionRow);
    }

    private void MarkChanged(bool injection)
    {
        if (injection)
            _injectionDirty = true;
        else
        {
            _dilutionDirty = true;
            if (_hasDilutionPreview)
                ResetDilutionPreview();
        }
        UpdateFileNames();
        QueueTrayRefresh(injection ? InjectionTrayMap : DilutionTrayMap);
    }

    private void ResetDilutionPreview()
    {
        _hasDilutionPreview = false;
        StepsGrid.ItemsSource = null;
        UsageGrid.ItemsSource = null;
        foreach (var row in Dilutions)
            row.Status = "待处理";
        DilutionNote.Foreground = (System.Windows.Media.Brush)FindResource("Muted");
        DilutionNote.Text = $"定容 {Profile.FillVolume:0} µL · 每瓶可用母液 {Profile.SourceCapacity:0} µL · 超过 {Profile.MaxStageFactor:0} 倍时指定中间瓶位。右键表格可编辑序列。";
    }

    private void NewInjection(object sender, RoutedEventArgs e)
    {
        if (!CanReplace(injection: true)) return;
        Replace(Injections, []);
        _injectionPath = null;
        _injectionDirty = false;
        UpdateFileNames();
        StatusLine.Text = "已新建进样序列。";
    }

    private void NewDilution(object sender, RoutedEventArgs e)
    {
        if (!CanReplace(injection: false)) return;
        Replace(Dilutions, []);
        _dilutionPath = null;
        _dilutionDirty = false;
        UpdateFileNames();
        ResetDilutionPreview();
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
            StatusLine.Text = $"已打开进样序列，共 {rows.Length} 行。";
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
            Replace(Dilutions, rows);
            _dilutionPath = path;
            _dilutionDirty = false;
            ResetDilutionPreview();
            UpdateFileNames();
            StatusLine.Text = $"已打开稀释序列，共 {rows.Length} 行。";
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
        SequenceGridEditing.Commit(injection ? InjectionGrid : DilutionGrid);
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
            SequenceGridEditing.SelectContextTarget(grid, e.OriginalSource as DependencyObject);
    }

    private void PrepareSequenceContextMenu(object sender, ContextMenuEventArgs e)
    {
        if (sender is not DataGrid { IsReadOnly: false, ContextMenu: { } menu } grid)
        {
            e.Handled = true;
            return;
        }

        var selected = grid.SelectedCells;
        var canFill = selected.Where(cell => !cell.Column.IsReadOnly)
            .GroupBy(cell => cell.Column).Any(cells => cells.Count() > 1);
        var canPick = grid.CurrentCell.Item is InjectionRow ||
            (grid.CurrentCell.Item is DilutionRow && grid.CurrentCell.Column?.SortMemberPath is
                nameof(DilutionRow.Source) or nameof(DilutionRow.Intermediate) or nameof(DilutionRow.Destination));
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            item.IsEnabled = item.Tag switch
            {
                "Fill" => canFill,
                "Position" => canPick,
                "Selection" => selected.Count > 0,
                _ => true
            };
        }
    }

    private void InsertInjection(object sender, RoutedEventArgs e) => Insert(InjectionGrid, Injections, 1, true);
    private void InsertDilution(object sender, RoutedEventArgs e) => Insert(DilutionGrid, Dilutions, 1, false);
    private void InsertMultipleInjection(object sender, RoutedEventArgs e) => Insert(InjectionGrid, Injections, SequenceGridEditing.PromptCount(this), true);
    private void InsertMultipleDilution(object sender, RoutedEventArgs e) => Insert(DilutionGrid, Dilutions, SequenceGridEditing.PromptCount(this), false);

    private void Insert<T>(DataGrid grid, ObservableCollection<T> rows, int count, bool injection)
        where T : SequenceRow, new()
    {
        if (count == 0) return;
        SequenceGridEditing.Insert(grid, rows, count, row => Attach(row));
        MarkChanged(injection);
        StatusLine.Text = $"已插入 {count} 行。";
    }

    private void DeleteInjection(object sender, RoutedEventArgs e) => Delete(InjectionGrid, Injections, true);
    private void DeleteDilution(object sender, RoutedEventArgs e) => Delete(DilutionGrid, Dilutions, false);

    private void Delete<T>(DataGrid grid, IList<T> rows, bool injection) where T : SequenceRow
    {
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
            var count = SequenceGridEditing.Fill(grid, rows, Profile, series);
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
        if (!map.IsVisible || !_pendingTrayRefresh.Add(map))
            return;

        Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)(() =>
        {
            _pendingTrayRefresh.Remove(map);
            if (map.IsVisible)
                RefreshTrayMap(map);
        }));
    }

    private void RefreshTrayMap(SampleTrayView map)
    {
        map.SetLayout(Profile, GetTrayReferences(map.Mode), map.SelectedPosition);
        if (map.Mode != TrayViewMode.Overview)
            FocusMappedRow(map.Mode == TrayViewMode.Injection ? InjectionGrid : DilutionGrid, map);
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
            new(dilution.Intermediate, TrayRole.Intermediate, dilution),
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
            var map = ReferenceEquals(grid, InjectionGrid) ? InjectionTrayMap : DilutionTrayMap;
            if (map is { IsVisible: true })
                FocusMappedRow(grid, map);
        }
    }

    private void FocusMappedRow(DataGrid grid, SampleTrayView map)
    {
        var cell = grid.CurrentCell;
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

        MainTabs.SelectedItem = injection ? InjectionTab : DilutionTab;
        var column = grid.Columns.Single(candidate => candidate.SortMemberPath == PositionColumn(reference.Role));
        SequenceGridEditing.Commit(grid);
        grid.ScrollIntoView(reference.Row, column);
        grid.SelectedCells.Clear();
        grid.CurrentCell = new DataGridCellInfo(reference.Row, column);
        grid.SelectedCells.Add(grid.CurrentCell);
        grid.Focus();
    }

    private void ToggleInjectionMap(object sender, RoutedEventArgs e)
    {
        var show = InjectionMapPanel.Visibility != Visibility.Visible;
        InjectionMapPanel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        InjectionMapRow.Height = show ? _injectionMapHeight : new GridLength(0);
        ToggleInjectionMapButton.Content = show ? "收起盘面" : "展开盘面";
    }

    private void ToggleDilutionDetails(object sender, RoutedEventArgs e) =>
        ShowDilutionDetails(DilutionDetails.Visibility != Visibility.Visible);

    private void ShowDilutionDetails(bool show)
    {
        DilutionDetails.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DilutionDetailsRow.Height = show ? _dilutionDetailsHeight : new GridLength(0);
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
        ChoosePosition(row, "样品位置", row.Position, position => row.Position = position);
    }

    private void PickDilutionPosition(object sender, RoutedEventArgs e)
    {
        SequenceGridEditing.Commit(DilutionGrid);
        var cell = DilutionGrid.CurrentCell;
        if (cell.Item is not DilutionRow row)
        {
            StatusLine.Text = "请先选择一条稀释记录的瓶位单元格。";
            return;
        }
        switch (cell.Column?.SortMemberPath)
        {
            case nameof(DilutionRow.Source):
                ChoosePosition(row, "母液位置", row.Source, position => row.Source = position);
                break;
            case nameof(DilutionRow.Intermediate):
                ChoosePosition(row, "中间瓶位", row.Intermediate, position => row.Intermediate = position);
                break;
            case nameof(DilutionRow.Destination):
                ChoosePosition(row, "目标位置", row.Destination, position => row.Destination = position);
                break;
            default:
                StatusLine.Text = "请先选中母液位置、中间瓶位或目标位置的单元格。";
                break;
        }
    }

    private void ChoosePosition(SequenceRow row, string field, string currentPosition, Action<string> apply)
    {
        var picker = new SampleTrayPicker(Profile, GetTrayReferences(), currentPosition,
            $"第 {row.Number} 行 · 选择{field}") { Owner = this };
        if (picker.ShowDialog() == true && picker.SelectedPosition is { } position)
        {
            apply(position);
            StatusLine.Text = $"第 {row.Number} 行的{field}已设为 {position}。";
        }
    }

    private void CalculateDilution(object sender, RoutedEventArgs e)
    {
        SequenceGridEditing.Commit(DilutionGrid);
        var plan = _dilutionPlanner.Create(Dilutions);
        foreach (var (row, status) in plan.Statuses)
            row.Status = status;
        StepsGrid.ItemsSource = plan.Steps;
        UsageGrid.ItemsSource = plan.Usage;
        _hasDilutionPreview = true;
        var warnings = plan.Usage.Where(item => item.Volume > item.Capacity).ToArray();
        var invalid = plan.Statuses.Values.Count(status => status != "已计算" && status != "未勾选" &&
            !status.EndsWith("用量超限", StringComparison.Ordinal));
        var summary = $"已生成 {plan.Steps.Count} 个步骤";
        if (invalid > 0) summary += $"，{invalid} 行待修正";
        if (warnings.Length > 0) summary += $"，{warnings.Length} 个母液瓶位超出 {Profile.SourceCapacity:0} µL";
        DilutionNote.Foreground = (System.Windows.Media.Brush)FindResource(
            invalid > 0 || warnings.Length > 0 ? "Warning" : "Muted");
        DilutionNote.Text = summary + "。";
        StatusLine.Text = DilutionNote.Text;
        ShowDilutionDetails(true);
        DilutionDetails.SelectedItem = DilutionResultTab;
    }

    private async void RunInjection(object sender, RoutedEventArgs e)
    {
        if (_running is not null) return;
        SequenceGridEditing.Commit(InjectionGrid);
        var jobs = BuildJobs();
        if (jobs is null) return;

        using var cancellation = new CancellationTokenSource();
        _running = cancellation;
        SetRunning(true);
        StatusLine.Text = $"模拟运行 {jobs.Count} 针，收到切阀通知后开始采集倒计时。";
        try
        {
            await _sequenceRunner.RunAsync(jobs, cancellation.Token);
            StatusLine.Text = $"模拟序列已完成，共 {jobs.Count} 针。";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            foreach (var job in jobs.Where(job => job.Row.Status != "已完成"))
                job.Row.Status = "已停止";
            StatusLine.Text = "序列已停止。";
        }
        finally
        {
            _running = null;
            SetRunning(false);
        }
    }

    private IReadOnlyList<InjectionJob>? BuildJobs()
    {
        var jobs = new List<InjectionJob>();
        var invalid = 0;
        foreach (var row in Injections)
        {
            row.Progress = 0;
            row.TimeProgress = "—";
            if (!row.Enabled)
            {
                row.Status = "未勾选";
                continue;
            }
            var position = Profile.ResolvePosition(row.Position);
            var validVolume = SequenceInput.TryNumber(row.Volume, out var volume) && volume >= 0;
            var validTime = SequenceInput.TryAcquisitionSeconds(row.AcquisitionTime, out var seconds);
            var problem = position is null ? "瓶位无效" :
                row.Method is null ? "请选择方法" :
                !validVolume ? "进样量无效" : !validTime ? "采集时间无效" : null;
            if (problem is not null)
            {
                row.Status = problem;
                invalid++;
                continue;
            }
            row.Status = "待进样";
            jobs.Add(new(row, new(position!, volume, row.Method!), seconds));
        }
        if (invalid > 0 || jobs.Count == 0)
        {
            StatusLine.Text = invalid > 0 ? $"请修正 {invalid} 行后开始模拟。" : "请勾选至少一条进样。";
            return null;
        }
        return jobs;
    }

    private void SetRunning(bool running)
    {
        RunButton.IsEnabled = !running;
        StopButton.IsEnabled = running;
        InjectionGrid.IsReadOnly = running;
        InjectionFileActions.IsEnabled = !running;
    }

    private void StopInjection(object sender, RoutedEventArgs e) => _running?.Cancel();

    private void NewMethod(object sender, RoutedEventArgs e)
    {
        MethodList.SelectedItem = null;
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
    }

    private void OpenMethod(object sender, RoutedEventArgs e)
    {
        var path = ChooseOpen("进样器方法", MethodLibraryStore.FileExtension, MethodDirectory);
        if (path is null) return;
        HandleFile(() =>
        {
            var method = _methodLibrary.Read(path);
            MethodList.SelectedItem = SaveToLibrary(method, path);
            StatusLine.Text = $"已导入方法 {method.Name}。";
        });
    }

    private void SaveMethod(object sender, RoutedEventArgs e)
    {
        HandleFile(() =>
        {
            var method = ReadMethodEditor();
            MethodList.SelectedItem = SaveToLibrary(method);
            StatusLine.Text = $"已保存方法 {method.Name} 到默认目录。";
        });
    }

    private void ExportMethod(object sender, RoutedEventArgs e)
    {
        var method = ReadMethodEditor();
        if (!HandleFile(() => MethodLibraryStore.Validate(method))) return;
        var path = ChooseSave("进样器方法", MethodLibraryStore.FileExtension, defaultName: method.Name);
        if (path is null) return;
        HandleFile(() =>
        {
            _methodLibrary.Write(path, method);
            if (_methodLibrary.ContainsFile(path))
                RegisterMethod(method, path);
            StatusLine.Text = $"已导出方法 {method.Name}。";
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

    private InjectorMethod ReadMethodEditor()
    {
        var name = MethodName.Text.Trim();
        var wash = (WashMode)MethodWash.SelectedValue;
        var mode = (InjectionMode)MethodInjection.SelectedValue;
        decimal? excess = null;
        if (mode == InjectionMode.FullLoop && SequenceInput.TryNumber(MethodExcess.Text, out var excessValue))
            excess = excessValue;
        var selected = MethodList.SelectedItem as InjectorMethod;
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
    }

    private void DeleteMethod(object sender, RoutedEventArgs e)
    {
        if (MethodList.SelectedItem is not InjectorMethod method)
            return;

        if (_methodFiles.TryGetValue(method, out var paths))
        {
            if (!HandleFile(() => _methodLibrary.Archive(paths)))
                return;
            _methodFiles.Remove(method);
        }
        MethodList.SelectedItem = null;
        Methods.Remove(method);
        ResetMethodEditor();
        StatusLine.Text = $"已从可用方法列表删除 {method.DisplayName}。";
    }

    private void MethodSelected(object sender, SelectionChangedEventArgs e)
    {
        DeleteMethodButton.IsEnabled = MethodList.SelectedItem is InjectorMethod;
        if (MethodList.SelectedItem is not InjectorMethod method) return;
        MethodName.Text = method.Name;
        MethodWash.SelectedValue = method.Wash;
        MethodWashVolume.Text = SequenceInput.Number(method.WashVolume);
        MethodInjection.SelectedValue = method.Injection;
        MethodExcess.Text = SequenceInput.Number(method.ExcessVolume ?? 0);
    }

    private void InjectionModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MethodExcess is not null)
            MethodExcess.IsEnabled = MethodInjection.SelectedValue is InjectionMode.FullLoop;
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_running is not null)
        {
            _running.Cancel();
            e.Cancel = true;
            return;
        }
        e.Cancel = !CanReplace(injection: true) || !CanReplace(injection: false);
    }
}
