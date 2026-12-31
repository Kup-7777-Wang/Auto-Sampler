using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Autosampler.Application.Dilution;
using Autosampler.Domain.Sequences;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private InjectionRow[]? _injectionUndo;
    private DilutionRow[]? _dilutionUndo;
    private bool? _compact;
    private bool _followExecution;
    private bool _followingSelection;

    private void InitializeWorkflow()
    {
        MethodName.TextChanged += (_, _) => UpdateMethodSummary();
        MethodWash.SelectionChanged += (_, e) =>
        {
            // Ctrl-clicking an already selected ListBox item must not clear a required mode.
            if (MethodWash.SelectedIndex < 0 && e.RemovedItems.Count > 0)
                MethodWash.SelectedItem = e.RemovedItems[0];
            UpdateMethodSummary();
        };
        MethodWashVolume.TextChanged += (_, _) => UpdateMethodSummary();
        MethodExcess.TextChanged += (_, _) => UpdateMethodSummary();
        MethodInjection.SelectionChanged += (_, _) => UpdateMethodSummary();
        InjectionColumn(nameof(InjectionRow.Position))!.DisplayIndex = 3;
        InjectionStateColumn.DisplayIndex = 4;
        foreach (var grid in new[] { InjectionGrid, DilutionGrid })
        {
            CommandManager.AddPreviewExecutedHandler(grid, PreviewEditorPaste);
            grid.SizeChanged += (_, _) =>
            {
                if (grid.ActualWidth < 1) return;
                grid.FrozenColumnCount = ReferenceEquals(grid, InjectionGrid)
                    ? grid.ActualWidth >= 540 ? 4 : 2
                    : grid.ActualWidth >= 500 ? 3 : 2;
            };
            grid.PreviewKeyDown += (_, e) =>
            {
                if (e.Key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.End or Key.Home)
                    _followExecution = false;
                if (e.OriginalSource is TextBox || grid.IsReadOnly) return;
                if (e.Key == Key.Z && Keyboard.Modifiers == ModifierKeys.Control)
                {
                    UndoBatch(ReferenceEquals(grid, InjectionGrid) ? UndoInjectionButton : UndoDilutionButton, e);
                    e.Handled = true;
                }
            };
            grid.PreviewMouseWheel += (_, _) => _followExecution = false;
            grid.BeginningEdit += (_, e) => { if (!e.Cancel) ClearUndo(ReferenceEquals(grid, InjectionGrid)); };
            grid.AddHandler(CheckBox.ClickEvent, new RoutedEventHandler((_, e) =>
            {
                if (e.OriginalSource is CheckBox { DataContext: SequenceRow })
                    ClearUndo(ReferenceEquals(grid, InjectionGrid));
            }));
        }
        Loaded += (_, _) => AdaptLayout();
        SizeChanged += (_, _) => { if (IsLoaded) AdaptLayout(); };
        UpdateEditingControls();
    }

    private void AdaptLayout()
    {
        DockPanel.SetDock(DilutionRunActions, ActualWidth < 1010 ? Dock.Top : Dock.Right);
        var compact = ActualWidth < 1190;
        if (compact == _compact) return;
        _compact = compact;
        if ((InjectionMapPanel.Visibility == Visibility.Visible) == compact)
            ToggleInjectionMap(this, new RoutedEventArgs());
        ShowDilutionDetails(!compact);
    }

    private void BeginInjectionEdit(object sender, DataGridBeginningEditEventArgs e)
    {
        if (e.Row.Item is not InjectionRow { IsLocked: true }) return;
        e.Cancel = true;
        LockedHint();
    }

    private void LockedHint() =>
        StatusLine.Text = "该行已在续跑起点之前，不能修改。可通过「复制行」追加补测任务。";

    private bool CanEditSelection(DataGrid grid)
    {
        if (grid.IsReadOnly || !SequenceGridEditing.Commit(grid)) return false;
        if (!grid.SelectedCells.Any(c => c.Item is SequenceRow { IsLocked: true })) return true;
        LockedHint();
        return false;
    }

    private bool ConfirmChange(string title, string message, string confirm) =>
        ConfirmationDialog.Show(this, title, message, "IconList", "IconWarning",
            new(ConfirmationResult.Cancel, "取消", WorkbenchDialogTone.Normal),
            new(ConfirmationResult.Confirm, confirm, WorkbenchDialogTone.Primary)) == ConfirmationResult.Confirm;

    private void AddBlankRow(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: "Injection" })
            Insert(InjectionGrid, Injections, 1, true, _ => new InjectionRow());
        else
            Insert(DilutionGrid, Dilutions, 1, false, _ => new DilutionRow());
    }

    private void SaveUndo(bool injection)
    {
        if (injection)
        {
            _injectionUndo = Injections.Skip(FirstEditableIndex).Select(r => r.CopyConfiguration()).ToArray();
            UndoInjectionButton.IsEnabled = true;
        }
        else
        {
            _dilutionUndo = Dilutions.Select(r =>
            {
                var copy = r.CopyConfiguration();
                copy.IntermediateAssignment = r.IntermediateAssignment;
                copy.DestinationAssignment = r.DestinationAssignment;
                return copy;
            }).ToArray();
            UndoDilutionButton.IsEnabled = true;
        }
    }

    private void ClearUndo(bool injection)
    {
        if (injection) { _injectionUndo = null; UndoInjectionButton.IsEnabled = false; }
        else { _dilutionUndo = null; UndoDilutionButton.IsEnabled = false; }
    }

    private void UndoBatch(object sender, RoutedEventArgs e)
    {
        var injection = ReferenceEquals(sender, UndoInjectionButton);
        if (injection && !InjectionGrid.IsReadOnly && _injectionUndo is { } rows)
        {
            var start = FirstEditableIndex;
            _positionTargets.Remove(InjectionGrid);
            while (Injections.Count > start)
            {
                Detach(Injections[^1]);
                Injections.RemoveAt(Injections.Count - 1);
            }
            foreach (var row in rows) { Injections.Add(row); Attach(row); }
            SequenceGridEditing.Renumber(Injections);
        }
        else if (!injection && !DilutionGrid.IsReadOnly && _dilutionUndo is { } drafts)
        {
            ExitDilutionPositionMode();
            _dilutionAllocationRows.Clear();
            Replace(Dilutions, drafts);
        }
        else return;
        ClearUndo(injection);
        MarkChanged(injection);
        StatusLine.Text = "已撤销最近一次批量操作。";
    }

    private void RefreshDilutionLock()
    {
        var locked = _dilutionDispatched || _running != null;
        DilutionGrid.IsReadOnly = locked;
        DilutionFileActions.IsEnabled = _running == null;
        CalculateDilutionButton.IsEnabled = !locked;
        NewDilutionRowButton.IsEnabled = DeleteDilutionButton.IsEnabled = CopyDilutionButton.IsEnabled =
            BatchDilutionButton.IsEnabled = BottleSettingsButton.IsEnabled = AllocateButton.IsEnabled = !locked;
        CopyRemaining.Visibility = _dilutionDispatched && !_dilutionRunning ? Visibility.Visible : Visibility.Collapsed;
        CopyRemaining.IsEnabled = Dilutions.Any(r => r.Enabled && r.Status == "待处理");
        if (locked) ExitDilutionPositionMode();
        UpdateDeviceControls();
    }

    private void CopyPendingDilutions(object sender, RoutedEventArgs e)
    {
        if (!_dilutionDispatched || _running is not null) return;
        var pending = Dilutions.Where(r => r.Enabled && r.Status == "待处理").Select(r => r.CopyConfiguration()).ToArray();
        if (pending.Length == 0 || !ConfirmChange("另建稀释序列",
            $"仅复制 {pending.Length} 条未执行任务。已完成、中断和异常任务不会复制。请重新核对母液余量及中间瓶、目标瓶是否可用。", "另建序列") ||
            !CanReplace(false)) return;
        Replace(Dilutions, pending);
        _dilutionPath = null;
        ResetDilutionPreview();
        RefreshDilutionLock();
        MarkChanged(false);
        StatusLine.Text = "已另建序列。请核对实际瓶位和液量后重新计算。";
    }

    private void UpdateEditingControls()
    {
        EmptyInjection.Visibility = Injections.Count == 0 && _running is null ? Visibility.Visible : Visibility.Collapsed;
        CheckSequenceButton.IsEnabled = _running is null;
        CopyInjectionButton.IsEnabled = Injections.Count > 0;
        DeleteInjectionButton.IsEnabled = Injections.Count > FirstEditableIndex;
        UpdateMethodSummary();
    }
}
