using System.Windows;
using System.Windows.Controls;
using Autosampler.Domain.Sequences;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private sealed record BottleLockTarget(DilutionRow Row, DilutionPosition Field, string Position, BottleAssignment Assignment);

    private static BottleLockTarget BottleAt(DilutionRow row, DilutionPosition field) =>
        field == DilutionPosition.Intermediate
            ? new(row, field, row.Intermediate, row.IntermediateAssignment)
            : new(row, field, row.Destination, row.DestinationAssignment);

    private BottleLockTarget? EditableBottle()
    {
        if (DilutionGrid.IsReadOnly || _running is not null || _exitInProgress ||
            GetDilutionPositionTarget(DilutionGrid.CurrentCell) is not { } current ||
            current.Field == DilutionPosition.Source || current.Row.IsLocked || !Dilutions.Contains(current.Row))
            return null;

        var target = BottleAt(current.Row, current.Field);
        return Profile.ResolvePosition(target.Position) is null ? null : target;
    }

    private string BottleProtection(BottleLockTarget target)
    {
        var cascade = target.Field == DilutionPosition.Destination && IsReferencedTarget(target.Row);
        var injection = IsInjectionPosition(target.Position);
        if (cascade || injection)
        {
            var where = cascade && injection ? "稀释母液和进样表" : cascade ? "稀释母液" : "进样表";
            return $"此瓶位已被{where}引用，重新分配时仍会保留。";
        }
        return target.Row.Enabled ? "" : "未勾选的行保留原瓶位。";
    }

    private void ShowBottleHint(object sender, ToolTipEventArgs e)
    {
        if (sender is not DataGridCell { DataContext: DilutionRow row } cell ||
            DilutionField(cell.Column) is not { } field) return;

        var target = BottleAt(row, field);
        var middle = field == DilutionPosition.Intermediate;
        var issue = middle ? row.Configuration.IntermediateIssue : row.Configuration.DestinationIssue;
        if (issue is not null)
            cell.ToolTip = issue;
        else if (middle && !row.Configuration.CanEditIntermediate)
            cell.ToolTip = target.Position.Length == 0 ? "二级稀释可使用中间瓶。" : "已保留原中间瓶位，请先修正稀释倍数。";
        else if (target.Position.Length == 0)
            cell.ToolTip = "可手动指定瓶位，或使用「自动分配」补齐。";
        else
        {
            var locked = target.Assignment == BottleAssignment.Manual;
            var action = locked ? "手动锁定，重新分配时保留。" : "自动分配。";
            if (!DilutionGrid.IsReadOnly && !row.IsLocked)
                action += locked ? "右键可解除锁定。" : "右键可锁定瓶位。";
            cell.ToolTip = $"{target.Position} · {action}{BottleProtection(target)}";
        }
    }

    private void PrepareBottleLockMenu()
    {
        var target = EditableBottle();
        BottleLockMenu.CommandParameter = target;
        BottleLockMenu.Visibility = target is null ? Visibility.Collapsed : Visibility.Visible;
        if (target is null) return;
        var locked = target.Assignment == BottleAssignment.Manual;
        BottleLockMenu.Header = (locked ? "解除锁定" : "锁定瓶位") + $"  {target.Position}";
        BottleLockMenu.ToolTip = (locked ? "改为自动分配，当前瓶位不变。" : "改为手动锁定，重新分配时保留。")
            + BottleProtection(target);
    }

    private void ToggleBottleLock(object sender, RoutedEventArgs e)
    {
        if (BottleLockMenu.CommandParameter is not BottleLockTarget target || DilutionGrid.IsReadOnly ||
            _dilutionDispatched || !SequenceGridEditing.Commit(DilutionGrid)) return;
        if (_dilutionRefreshQueued) RefreshDilution();
        if (EditableBottle() != target) return;

        SaveUndo(false);
        var unlock = target.Assignment == BottleAssignment.Manual;
        // Change only the assignment flag. No position edit or allocation should be triggered.
        var assignment = unlock ? BottleAssignment.Automatic : BottleAssignment.Manual;
        if (target.Field == DilutionPosition.Intermediate)
            target.Row.IntermediateAssignment = assignment;
        else
            target.Row.DestinationAssignment = assignment;
        ExitDilutionPositionMode();
        StatusLine.Text = $"第 {target.Row.Number} 行 {target.Position} " +
            (unlock ? "已解除锁定，当前瓶位不变。" + BottleProtection(target) : "已锁定，重新分配时保留。");
    }
}
