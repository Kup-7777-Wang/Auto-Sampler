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

    private sealed record DilutionNotice(DilutionRow Row, string Message, string? Field = null)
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
        _dilutionDispatched = false;
        _dilutionAllocationRows.Clear();
        _dilutionPositionTarget = default;
        RefreshDilution();
    }

    private void RefreshDilution()
    {
        var onlyRows = _dilutionAllocationRows.Where(Dilutions.Contains).ToHashSet();
        _dilutionAllocationRows.Clear();
        _dilutionRefreshQueued = false;
        _refreshingDilution = true;
        try
        {
            _dilutionBottles.ClearUnusedIntermediates(Dilutions);
            var settings = CurrentAllocationSettings();
            var allocation = onlyRows.Count > 0
                ? _dilutionBottles.Allocate(Dilutions, settings, onlyRows: onlyRows) : null;
            _dilutionPlan = _dilutionPlanner.Create(Dilutions, _dilutionSettings.Protected, _dilutionCalculated);
            foreach (var (row, config) in _dilutionPlan.Rows)
                row.Configuration = config;

            var availability = _dilutionBottles.GetAvailability(Dilutions, settings);
            var shared = SharedBottleNotices();
            var notices = AllocationNotices(_dilutionPlan, availability).Concat(shared).ToArray();
            UpdateAllocationCapacity(availability, shared.Length);
            DilutionIssues.ItemsSource = notices;
            _noticeIndex = 0;
            DilutionIssueLink.Visibility = notices.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            DilutionIssueLink.Content = $"{notices.Length} 处需核对";
            DilutionIssueLink.ToolTip = string.Join(Environment.NewLine, notices.Take(8).Select(n => n.Label));
            var allocationText = AllocationShortage(allocation);

            var enabled = _dilutionPlan.Rows.Count(entry => entry.Key.Enabled);
            var complete = _dilutionPlan.Previews.Keys.Count(row => row.Enabled);
            var caption = _dilutionCalculated
                ? _dilutionPlan.IsComplete ? $"已计算 {complete} 项" : enabled == 0 ? "没有已勾选的稀释任务" : "请检查稀释配置"
                : $"定容 {Profile.FillVolume:0} µL · 母液可用 {Profile.SourceCapacity:0} µL/瓶";
            DilutionNote.Text = allocationText ?? caption;
            DilutionNote.SetResourceReference(TextBlock.ForegroundProperty,
                notices.Length > 0 || allocationText is not null ? "Warning" : "Muted");

            UpdateDilutionDetails();
            ShowBatchUsage(DilutionSummaryPanel, _dilutionPlan);
            QueueTrayRefresh(DilutionTrayMap);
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
            issues.Add(DilutionBatchBuilder.Shortage("中间瓶", result.Intermediate, result.MissingIntermediateRows));
        if (result.Target.Missing > 0)
            issues.Add(DilutionBatchBuilder.Shortage("目标瓶", result.Target, result.MissingTargetRows));
        return issues.Count == 0 ? null : string.Join("；", issues);
    }

    private void CalculateDilution(object sender, RoutedEventArgs e)
    {
        if (!SequenceGridEditing.Commit(DilutionGrid)) return;
        PrepareDilutionCalculation();
        StatusLine.Text = DilutionNote.Text;
    }

    private void PrepareDilutionCalculation()
    {
        if (_dilutionAllocationRows.Count != 0)
            RefreshDilution();
        _dilutionCalculated = true;
        RefreshDilution();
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
            DilutionSample.Text = "请选择一行稀释任务";
            DilutionDetailsMessage.Text = "";
            DilutionStepCards.ItemsSource = null;
            return;
        }

        var name = string.IsNullOrWhiteSpace(row.Name) ? "" : $" · {row.Name.Trim()}";
        var factor = string.IsNullOrWhiteSpace(row.Factor) ? "" : $" · {row.Factor} 倍";
        DilutionSample.Text = $"第 {row.Number} 行{name}{factor}";
        var volume = plan.Previews.GetValueOrDefault(row);
        DilutionStepCards.ItemsSource = volume?.Steps;
        DilutionDetailsMessage.Text = result.Message ?? (volume is null
            ? "请填写瓶位和稀释倍数。"
            : $"理论 {volume.ActualFactor:0.######} 倍 · 体积取整相对偏差 {volume.RelativeErrorPercent:0.####}%");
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
        if (!SequenceGridEditing.Commit(DilutionGrid)) return;
        var row = notice.Row;
        var config = row.Configuration;
        var field = notice.Field ?? (config.SourceIssue is not null ? nameof(DilutionRow.Source)
            : config.FactorIssue is not null ? nameof(DilutionRow.Factor)
            : config.IntermediateIssue is not null ? nameof(DilutionRow.Intermediate)
            : config.DestinationIssue is not null ? nameof(DilutionRow.Destination)
            : string.IsNullOrWhiteSpace(row.Source) ? nameof(DilutionRow.Source)
            : string.IsNullOrWhiteSpace(row.Factor) ? nameof(DilutionRow.Factor)
            : config.CanEditIntermediate && string.IsNullOrWhiteSpace(row.Intermediate) ? nameof(DilutionRow.Intermediate)
            : nameof(DilutionRow.Destination));
        var column = DilutionGrid.Columns.Single(c => c.SortMemberPath == field);
        SequenceGridEditing.SelectCell(DilutionGrid, row, column);
        DilutionGrid.UpdateLayout();
        SequenceGridEditing.FindCell(DilutionGrid, column.GetCellContent(row))?.Focus();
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
        if (_dilutionDispatched || DilutionGrid.IsReadOnly || cell.Item is not DilutionRow row || !Dilutions.Contains(row) ||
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
        if (_dilutionDispatched || e.Row.Item is DilutionRow row && DilutionField(e.Column) == DilutionPosition.Intermediate &&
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
                if (!TryAssignBottle(row, positionField, Profile.ResolvePosition(typed) ?? typed))
                    input.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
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
        ClearUndo(false);
        if (!TryAssignBottle(row, field, e.Position))
        {
            e.SelectWell = false;
            return;
        }
        StatusLine.Text = $"第 {row.Number} 行{DilutionOccupancy.FieldName(field)}已设为 {e.Position}。";
    }

    private bool ApplyDilutionFill(SequenceRow item, PropertyDescriptor field, object? value)
    {
        if (_dilutionDispatched || item is not DilutionRow row)
            return false;
        if (field.Name == nameof(DilutionRow.Intermediate))
        {
            if (_dilutionBottles.GetLevel(row.Factor, out _) != DilutionLevel.Double)
                return false;
            AssignIfDifferent(row, DilutionPosition.Intermediate, (string?)value ?? "");
        }
        else if (field.Name == nameof(DilutionRow.Destination))
            AssignIfDifferent(row, DilutionPosition.Destination, (string?)value ?? "");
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
        if (_dilutionDispatched || DilutionGrid.IsReadOnly || !SequenceGridEditing.Commit(DilutionGrid)) return;
        if (DilutionDialog.Settings(this, Profile, _dilutionSettings) is not { } settings)
            return;
        ClearUndo(false);
        _dilutionSettings = settings;
        _dilutionCalculated = false;
        RefreshDilution();
        StatusLine.Text = settings.Confirmed ? "已确认空瓶区域。" : "可在瓶位设置中确认空瓶区域后启用自动分配。";
    }

    private void AllocateDilutionBottles(object sender, RoutedEventArgs e) => AllocateDilutionBottles(reassign: false);
    private void ReassignDilutionBottles(object sender, RoutedEventArgs e) => AllocateDilutionBottles(reassign: true);

    private void AllocateDilutionBottles(bool reassign)
    {
        if (_dilutionDispatched || DilutionGrid.IsReadOnly || !SequenceGridEditing.Commit(DilutionGrid)) return;
        if (!_dilutionSettings.Confirmed || !(_dilutionSettings.AllocateIntermediate || _dilutionSettings.AllocateTarget))
        {
            StatusLine.Text = "请先在瓶位设置中启用自动分配，并确认可用空瓶区域。";
            return;
        }
        if (_dilutionRefreshQueued) RefreshDilution();
        var drafts = Dilutions.Select(row => row.CopyForPreview()).ToArray();
        var result = _dilutionBottles.Allocate(drafts, CurrentAllocationSettings(), reassign);
        var changed = Dilutions.Zip(drafts).Where(pair => pair.First.Intermediate != pair.Second.Intermediate ||
            pair.First.Destination != pair.Second.Destination).ToArray();
        if (changed.Length == 0)
        {
            var shortage = AllocationShortage(result);
            StatusLine.Text = shortage ?? (reassign
                ? "没有可重排的变更。手动、未勾选或被引用的瓶位已保留。"
                : "已勾选任务没有可补齐的空位，已有瓶位保持不变。");
            if (shortage is not null || DilutionIssueLink.IsVisible)
            {
                ShowDilutionDetails(true);
                DilutionDetails.SelectedItem = DilutionResultTab;
            }
            return;
        }
        if (!ConfirmDilutionAllocation(changed, result, reassign)) return;
        SaveUndo(false);
        foreach (var (row, draft) in changed)
            ApplyBottleAssignments(row, draft);
        _dilutionAllocationRows.Clear();
        RefreshDilution();
        StatusLine.Text = $"已更新 {changed.Length} 行瓶位。" + AllocationShortage(result);
    }

    private static void ApplyBottleAssignments(DilutionRow row, DilutionRow draft)
    {
        row.Assign(DilutionPosition.Intermediate, draft.Intermediate, draft.IntermediateAssignment);
        row.Assign(DilutionPosition.Destination, draft.Destination, draft.DestinationAssignment);
    }

    private void BatchAddDilutions(object sender, RoutedEventArgs e)
    {
        if (_dilutionDispatched || DilutionGrid.IsReadOnly || !SequenceGridEditing.Commit(DilutionGrid)) return;
        RefreshDilution();
        var placeholder = Dilutions.Count == 1 && Dilutions[0] is
            { Enabled: true, Name.Length: 0, Factor.Length: 0, Source.Length: 0, Intermediate.Length: 0, Destination.Length: 0 };
        var settings = CurrentAllocationSettings();
        if (DilutionDialog.Batch(this, Profile, settings, request =>
                _dilutionBatchBuilder.Preview(request, placeholder ? [] : Dilutions, settings)) is not { CanApply: true } result)
            return;

        SaveUndo(false);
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
        e.CanExecute = !_dilutionDispatched && !DilutionGrid.IsReadOnly && DilutionGrid.CurrentCell.IsValid;
        e.Handled = true;
    }

    private void PasteIntoDilutionGrid(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox)
            return;
        e.Handled = true;
        if (_dilutionDispatched || DilutionGrid.IsReadOnly || !SequenceGridEditing.Commit(DilutionGrid) ||
            DilutionGrid.CurrentItem is not DilutionRow first || DilutionGrid.CurrentCell.Column is not { } column)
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
            if (_dilutionRefreshQueued) RefreshDilution();
            if (ConfirmDilutionPaste(start, lines, columns) is not { } plan)
                return;

            SaveUndo(false);
            for (var offset = 0; offset < plan.Drafts.Count; offset++)
            {
                var draft = plan.Drafts[offset];
                if (start + offset == Dilutions.Count)
                {
                    Dilutions.Add(draft);
                    Attach(draft);
                    continue;
                }
                var row = Dilutions[start + offset];
                row.Enabled = draft.Enabled;
                row.Name = draft.Name;
                row.Source = draft.Source;
                row.Factor = draft.Factor;
                ApplyBottleAssignments(row, draft);
            }
            // Allocation has already run against the preview. Do not move reviewed bottles again.
            _dilutionAllocationRows.Clear();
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
