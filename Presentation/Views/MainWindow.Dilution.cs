using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Autosampler.Application.Dilution;
using Autosampler.Domain.Sequences;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private readonly DilutionBottleAllocator _dilutionBottles;
    private readonly DilutionBatchBuilder _dilutionBatchBuilder;
    private DilutionAllocationSettings _dilutionSettings;
    private DilutionPlan? _dilutionPlan;
    private DataGridCellInfo _dilutionPositionTarget;
    private bool _dilutionCalculated;
    private bool _dilutionRefreshQueued;
    private readonly HashSet<DilutionRow> _dilutionAllocationRows = [];
    private bool _refreshingDilution;
    private int _noticeIndex;

    private sealed record DilutionNotice(DilutionRow Row, string Message)
    {
        public string Label => $"第 {Row.Number} 行 · {Message}";
    }

    private void QueueDilutionUpdate(DilutionRow? allocateFor)
    {
        if (_refreshingDilution)
            return;
        if (allocateFor is not null)
            _dilutionAllocationRows.Add(allocateFor);
        if (_dilutionRefreshQueued)
            return;
        _dilutionRefreshQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, (Action)(() =>
        {
            if (_dilutionRefreshQueued)
                RefreshDilution();
        }));
    }

    private void ResetDilutionPreview()
    {
        _dilutionSettings = _dilutionSettings with { Confirmed = false };
        _dilutionCalculated = false;
        _dilutionAllocationRows.Clear();
        _dilutionPositionTarget = default;
        RefreshDilution();
    }

    private DilutionAllocationResult? RefreshDilution(bool allocate = false, bool reassign = false)
    {
        var onlyRows = allocate ? null : _dilutionAllocationRows.Where(Dilutions.Contains).ToHashSet();
        _dilutionAllocationRows.Clear();
        _dilutionRefreshQueued = false;
        _refreshingDilution = true;
        try
        {
            _dilutionBottles.ClearUnusedIntermediates(Dilutions);
            var allocation = allocate || onlyRows is { Count: > 0 }
                ? _dilutionBottles.Allocate(Dilutions, _dilutionSettings, reassign, onlyRows) : null;
            _dilutionPlan = _dilutionPlanner.Create(Dilutions, _dilutionSettings.Protected, _dilutionCalculated);
            foreach (var (row, config) in _dilutionPlan.Rows)
                row.Configuration = config;

            var notices = _dilutionPlan.Rows.Where(entry => entry.Value.HasIssue ||
                    (entry.Key.Enabled && entry.Value.Status is "待分配" or "精度待确认"))
                .Select(entry => new DilutionNotice(entry.Key, entry.Value.Message ?? entry.Value.Status)).ToArray();
            DilutionIssues.ItemsSource = notices;
            _noticeIndex = 0;
            DilutionIssueLink.Visibility = notices.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            DilutionIssueLink.Content = $"{notices.Length} 行需处理";
            var allocationText = AllocationShortage(allocation);

            var enabled = _dilutionPlan.Rows.Count(entry => entry.Key.Enabled);
            var complete = _dilutionPlan.Previews.Keys.Count(row => row.Enabled);
            var caption = _dilutionCalculated
                ? _dilutionPlan.IsComplete ? $"已计算 {complete} 项 · 量化预览" : enabled == 0 ? "没有已勾选的稀释任务" : "配置或用量校验未通过 · 请检查异常行"
                : $"定容 {Profile.FillVolume:0} µL · 母液可用 {Profile.SourceCapacity:0} µL/瓶";
            DilutionNote.Text = allocationText ?? caption;
            DilutionNote.SetResourceReference(TextBlock.ForegroundProperty,
                notices.Length > 0 || allocationText is not null ? "Warning" : "Muted");
            UsageGrid.ItemsSource = _dilutionPlan.Usage;
            UpdateDilutionDetails();
            QueueTrayRefresh(DilutionTrayMap);
            return allocation;
        }
        finally
        {
            _refreshingDilution = false;
        }
    }

    private static string? AllocationShortage(DilutionAllocationResult? result)
    {
        if (result is null)
            return null;
        var issues = new List<string>();
        if (result.Intermediate.Missing > 0)
            issues.Add(DilutionBatchBuilder.Shortage("中间瓶", result.Intermediate));
        if (result.Target.Missing > 0)
            issues.Add(DilutionBatchBuilder.Shortage("目标瓶", result.Target));
        return issues.Count == 0 ? null : string.Join("；", issues);
    }

    private void CalculateDilution(object sender, RoutedEventArgs e)
    {
        SequenceGridEditing.Commit(DilutionGrid);
        if (_dilutionAllocationRows.Count != 0)
            RefreshDilution();
        _dilutionCalculated = true;
        RefreshDilution();
        StatusLine.Text = DilutionNote.Text;
        ShowDilutionDetails(true);
        DilutionDetails.SelectedItem = DilutionResultTab;
    }

    private void UpdateDilutionDetails()
    {
        if (DilutionStepCards is null || _dilutionPlan is not { } plan)
            return;
        var row = SequenceTableView.ViewedCell(DilutionGrid).Item as DilutionRow ?? Dilutions.FirstOrDefault();
        if (row is null || !plan.Rows.TryGetValue(row, out var result))
        {
            DilutionSample.Text = "请选择序列行";
            DilutionRoute.Text = "";
            DilutionVolumesText.Text = "";
            DilutionStepCards.ItemsSource = null;
            return;
        }

        DilutionSample.Text = $"第 {row.Number} 行 · {(string.IsNullOrWhiteSpace(row.Name) ? "未命名样品" : row.Name)}" +
            $" · {(string.IsNullOrWhiteSpace(row.Factor) ? "倍数未填写" : row.Factor + " 倍")} · {result.LevelText}";
        if (plan.Previews.TryGetValue(row, out var volume))
        {
            DilutionRoute.Text = string.Join("  →  ", volume.Steps.Select(step => step.Source).Append(volume.Steps[^1].Destination));
            DilutionStepCards.ItemsSource = volume.Steps;
            DilutionVolumesText.Text = $"目标 {volume.TargetFactor:0.######} 倍 · 量化后 {volume.ActualFactor:0.######} 倍" +
                $" · 相对误差 {volume.RelativeErrorPercent:0.######}%\n" +
                $"原始母液 {volume.SourceVolume:0.0} µL · 稀释液 {volume.DiluentVolume:0.0} µL" +
                $" · 中间瓶 {volume.Steps.Count - 1} · 目标瓶 1" +
                (result.Message is { } message ? $"\n{message}" : "");
        }
        else
        {
            DilutionRoute.Text = "";
            DilutionStepCards.ItemsSource = null;
            DilutionVolumesText.Text = result.Message ?? "选中并填写瓶位后显示稀释步骤";
        }
    }

    private void LocateNextDilutionIssue(object sender, RoutedEventArgs e)
    {
        if (DilutionIssues.ItemsSource is not DilutionNotice[] { Length: > 0 } list)
            return;
        LocateDilutionIssue(list[_noticeIndex++ % list.Length]);
    }

    private void LocateDilutionIssue(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: DilutionNotice notice })
            LocateDilutionIssue(notice);
    }

    private void LocateDilutionIssue(DilutionNotice notice)
    {
        SequenceGridEditing.Commit(DilutionGrid);
        var row = notice.Row;
        SequenceGridEditing.FocusSampleName(DilutionGrid, row);
        UpdateDilutionDetails();
        StatusLine.Text = notice.Label;
    }

    private static DilutionPosition? DilutionField(DataGridColumn? column) => column?.SortMemberPath switch
    {
        nameof(DilutionRow.Source) => DilutionPosition.Source,
        nameof(DilutionRow.Intermediate) => DilutionPosition.Intermediate,
        nameof(DilutionRow.Destination) => DilutionPosition.Destination,
        _ => null
    };

    private (DilutionRow Row, DilutionPosition Field)? GetDilutionPositionTarget(DataGridCellInfo cell)
    {
        if (DilutionGrid.IsReadOnly || cell.Item is not DilutionRow row || !Dilutions.Contains(row) ||
            DilutionField(cell.Column) is not { } field ||
            (field == DilutionPosition.Intermediate && _dilutionBottles.GetLevel(row.Factor, out _) != DilutionLevel.Double))
            return null;
        return (row, field);
    }

    private void RememberDilutionPositionTarget(DataGridCellInfo cell)
    {
        _dilutionPositionTarget = GetDilutionPositionTarget(cell) is not null ? cell : default;
        RefreshDilutionTraySelection();
    }

    private void BeginDilutionCellEdit(object sender, DataGridBeginningEditEventArgs e)
    {
        if (e.Row.Item is DilutionRow row && DilutionField(e.Column) == DilutionPosition.Intermediate &&
            _dilutionBottles.GetLevel(row.Factor, out _) != DilutionLevel.Double)
            e.Cancel = true;
    }

    private void PrepareDilutionCellEdit(object sender, DataGridPreparingCellForEditEventArgs e)
    {
        if (DilutionField(e.Column) is not null)
        {
            ShowDilutionDetails(true);
            DilutionDetails.SelectedIndex = 0;
            RememberDilutionPositionTarget(new(e.Row.Item, e.Column));
        }
    }

    private void EndDilutionCellEdit(object sender, DataGridCellEditEndingEventArgs e)
    {
        var field = DilutionField(e.Column);
        if (e.EditAction == DataGridEditAction.Commit && e.EditingElement is TextBox input &&
            e.Row.Item is DilutionRow row)
        {
            if (field is { } positionField)
            {
                var typed = input.Text.Trim();
                row.Assign(positionField, Profile.ResolvePosition(typed) ?? typed);
            }
            else if (e.Column.SortMemberPath == nameof(DilutionRow.Factor))
                input.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        }
        if (ReferenceEquals(_dilutionPositionTarget.Item, e.Row.Item) &&
            ReferenceEquals(_dilutionPositionTarget.Column, e.Column))
            ExitDilutionPositionMode();
    }

    private void DilutionFocusLeft(object sender, KeyboardFocusChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, (Action)(() =>
        {
            if (DilutionGrid.IsKeyboardFocusWithin)
                return;

            SequenceGridEditing.Commit(DilutionGrid);
            if (!DilutionTrayMap.IsKeyboardFocusWithin)
                ExitDilutionPositionMode();
        }));
    }

    private void ExitDilutionPositionMode()
    {
        if (!_dilutionPositionTarget.IsValid)
            return;
        _dilutionPositionTarget = default;
        RefreshDilutionTraySelection();
    }

    private void CancelDilutionPositionMode(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !_dilutionPositionTarget.IsValid)
            return;
        DilutionGrid.CancelEdit(DataGridEditingUnit.Cell);
        ExitDilutionPositionMode();
        e.Handled = true;
    }

    private void RefreshDilutionTraySelection()
    {
        if (DilutionTrayMap is null)
            return;

        if (GetDilutionPositionTarget(_dilutionPositionTarget) is not { } target)
        {
            DilutionTrayMap.SetPositionEntryHint(null);
            DilutionTrayMap.SetWellStates(_dilutionPlan?.ConflictPositions, null);
            return;
        }

        var occupancy = _dilutionBottles.Scan(Dilutions, _dilutionSettings.Protected);
        var reasons = Profile.Positions.ToDictionary(position => position,
            position => occupancy.ChoiceIssue(target.Row, target.Field, position));
        var label = target.Field == DilutionPosition.Source ? "母液位置" : DilutionOccupancy.FieldName(target.Field);
        DilutionTrayMap.SetPositionEntryHint($"第 {target.Row.Number} 行 · 点击盘面填入{label} · Esc 退出");
        DilutionTrayMap.SetWellStates(_dilutionPlan?.ConflictPositions, reasons);
    }

    private void FillDilutionPositionFromTray(TrayWellClickEventArgs e)
    {
        var current = DilutionGrid.CurrentCell;
        if (!ReferenceEquals(current.Item, _dilutionPositionTarget.Item) ||
            !ReferenceEquals(current.Column, _dilutionPositionTarget.Column) ||
            GetDilutionPositionTarget(_dilutionPositionTarget) is not { } target)
            return;
        var (row, field) = target;
        e.Handled = true;
        var issue = _dilutionBottles.Scan(Dilutions, _dilutionSettings.Protected).ChoiceIssue(row, field, e.Position);
        if (issue is not null)
        {
            e.SelectWell = false;
            StatusLine.Text = issue;
            return;
        }

        DilutionGrid.CancelEdit(DataGridEditingUnit.Cell);
        ExitDilutionPositionMode();
        row.Assign(field, e.Position);
        StatusLine.Text = $"第 {row.Number} 行{DilutionOccupancy.FieldName(field)}已设为 {e.Position}。";
    }

    private bool ApplyDilutionFill(SequenceRow item, PropertyDescriptor field, object? value)
    {
        if (item is not DilutionRow row)
            return false;
        if (field.Name == nameof(DilutionRow.Intermediate))
        {
            if (_dilutionBottles.GetLevel(row.Factor, out _) != DilutionLevel.Double)
                return false;
            row.Assign(DilutionPosition.Intermediate, (string?)value ?? "");
        }
        else if (field.Name == nameof(DilutionRow.Destination))
            row.Assign(DilutionPosition.Destination, (string?)value ?? "");
        else
            field.SetValue(row, value);
        return true;
    }

    private void PickDilutionPosition(object sender, RoutedEventArgs e)
    {
        var cell = DilutionGrid.CurrentCell;
        if (GetDilutionPositionTarget(cell) is null)
            return;
        ShowDilutionDetails(true);
        DilutionDetails.SelectedIndex = 0;
        DilutionGrid.Focus();
        RememberDilutionPositionTarget(cell);
    }

    private void EditDilutionBottleSettings(object sender, RoutedEventArgs e)
    {
        SequenceGridEditing.Commit(DilutionGrid);
        if (DilutionDialog.Settings(this, Profile, _dilutionSettings) is not { } settings)
            return;
        _dilutionSettings = settings;
        _dilutionCalculated = false;
        RefreshDilution();
        StatusLine.Text = settings.Confirmed ? "已确认空瓶区域。" : "可在瓶位设置中确认空瓶区域后启用自动分配。";
    }

    private void AllocateDilutionBottles(object sender, RoutedEventArgs e) => AllocateDilutionBottles(reassign: false);
    private void ReassignDilutionBottles(object sender, RoutedEventArgs e) => AllocateDilutionBottles(reassign: true);

    private void AllocateDilutionBottles(bool reassign)
    {
        SequenceGridEditing.Commit(DilutionGrid);
        if (!_dilutionSettings.Confirmed || !(_dilutionSettings.AllocateIntermediate || _dilutionSettings.AllocateTarget))
        {
            StatusLine.Text = "请先在瓶位设置中启用自动分配，并确认可用空瓶区域。";
            return;
        }
        var result = RefreshDilution(allocate: true, reassign: reassign)!;
        var assigned = result.Intermediate.Assigned + result.Target.Assigned;
        StatusLine.Text = AllocationShortage(result) ?? (assigned == 0 ? "没有需要自动分配的空缺瓶位。"
            : $"已自动分配 {assigned} 个瓶位。");
    }

    private void BatchAddDilutions(object sender, RoutedEventArgs e)
    {
        SequenceGridEditing.Commit(DilutionGrid);
        RefreshDilution();
        var placeholder = Dilutions.Count == 1 && Dilutions[0] is
            { Enabled: true, Name.Length: 0, Factor.Length: 0, Source.Length: 0, Intermediate.Length: 0, Destination.Length: 0 };
        if (DilutionDialog.Batch(this, Profile, _dilutionSettings, request =>
                _dilutionBatchBuilder.Preview(request, placeholder ? [] : Dilutions, _dilutionSettings)) is not { CanApply: true } result)
            return;

        if (placeholder)
        {
            Detach(Dilutions[0]);
            Dilutions.Clear();
        }
        foreach (var row in result.Rows)
        {
            Dilutions.Add(row);
            Attach(row);
        }
        SequenceGridEditing.Renumber(Dilutions);
        MarkChanged(false);
        RefreshDilution();
        SequenceGridEditing.FocusSampleName(DilutionGrid, result.Rows[0]);
        StatusLine.Text = $"已添加 {result.Rows.Count} 条稀释任务。";
    }

    private void CanPasteIntoDilutionGrid(object sender, CanExecuteRoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox)
        {
            e.ContinueRouting = true;
            return;
        }
        e.CanExecute = !DilutionGrid.IsReadOnly && DilutionGrid.CurrentCell.IsValid;
        e.Handled = true;
    }

    private void PasteIntoDilutionGrid(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox)
            return;
        e.Handled = true;
        if (DilutionGrid.CurrentItem is not DilutionRow first || DilutionGrid.CurrentCell.Column is not { } column)
            return;
        try
        {
            if (!Clipboard.ContainsText())
                return;
            var text = Clipboard.GetText();
            if (text.Length == 0)
                return;
            var lines = DilutionPaste.Parse(text);
            var start = Dilutions.IndexOf(first);
            if (start < 0)
                return;
            var columns = DilutionGrid.Columns.OrderBy(item => item.DisplayIndex)
                .Skip(column.DisplayIndex).Select(item => item.SortMemberPath).ToArray();
            var width = lines.Max(line => line.Length);
            var editable = columns.Where(DilutionPaste.IsEditable).ToArray();
            if (DilutionPaste.IsEditable(column.SortMemberPath) && width <= editable.Length &&
                !lines.Any(line => line.Select((value, index) => (value, index)).Any(cell =>
                    columns[cell.index] == "Level" && cell.value.Trim() is "一级" or "二级" or "异常" or "—")))
                columns = editable;
            if (!columns.Take(width).Any(DilutionPaste.IsEditable))
            {
                StatusLine.Text = "请选择可编辑的列进行粘贴。";
                return;
            }
            if (DilutionPaste.Validate(lines, columns) is { } issue)
            {
                StatusLine.Text = issue;
                return;
            }
            SequenceGridEditing.Commit(DilutionGrid);
            for (var offset = 0; offset < lines.Count; offset++)
            {
                if (start + offset == Dilutions.Count)
                {
                    var added = new DilutionRow();
                    Dilutions.Add(added);
                    Attach(added);
                }
                DilutionPaste.Apply(Dilutions[start + offset], columns, lines[offset], _dilutionBottles);
            }
            SequenceGridEditing.Renumber(Dilutions);
            MarkChanged(false);
            RefreshDilution();
            StatusLine.Text = $"已粘贴 {lines.Count} 行。";
        }
        catch (ExternalException)
        {
            StatusLine.Text = "暂时无法读取剪贴板，请重试。";
        }
    }
}
