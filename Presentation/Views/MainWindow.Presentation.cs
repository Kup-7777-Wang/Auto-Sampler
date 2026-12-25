using System.Windows;
using System.Windows.Controls;
using Autosampler.Application.Common;
using Autosampler.Domain.Sequences;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private void ToggleSequenceChecks(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { CommandParameter: DataGrid { IsReadOnly: false } grid })
            return;
        var injection = ReferenceEquals(grid, InjectionGrid);
        IEnumerable<SequenceRow> rows = injection ? Injections : Dilutions;
        var enabled = rows.Any(row => !row.Enabled);
        foreach (var row in rows)
            row.Enabled = enabled;
        UpdateSequenceSummary(injection ? TrayViewMode.Injection : TrayViewMode.Dilution);
    }

    private void SequenceViewSelectionChanged(object sender, SelectedCellsChangedEventArgs e)
    {
        if (sender is DataGrid grid)
            SequenceTableView.SetViewedRow(grid, SequenceTableView.ViewedCell(grid).Item as SequenceRow);
    }

    private void WorkbenchTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, MainTabs))
            UpdateWorkbenchStatus();
    }

    private void UpdateWorkbenchStatus()
    {
        if (StatusSequence is null || MainTabs is null)
            return;

        if (_dilutionRunning)
        {
            RunStatusRegion.Tag = StatusTone.Running;
            RunIndicator.Text = "稀释运行中";
            StatusSequence.Text = _activeDilutionRow is { } activeDilution ? $"当前第 {activeDilution.Number} 行" : "正在准备稀释";
            StatusEstimate.Text = $"定容 {Profile.FillVolume:0} µL";
            return;
        }

        var checkedInjections = Injections.Where(row => row.Enabled).ToArray();
        var activeIndex = _running is null ? -1 :
            Array.FindIndex(checkedInjections, row => row.Status is "等待切阀" or "采集中" or "等待设备完成");
        var active = activeIndex >= 0 ? checkedInjections[activeIndex] : null;
        var stopped = _running is null && checkedInjections.Any(row => row.Status == "已停止");
        var recoveryNeeded = _as160Device is { NeedsRecovery: true };
        RunStatusRegion.Tag = (_running is not null, _recoveringAs160, recoveryNeeded, stopped) switch
        {
            (true, _, _, _) or (_, true, _, _) => StatusTone.Running,
            (_, _, true, _) => StatusTone.Error,
            (_, _, _, true) => StatusTone.Stopped,
            _ => StatusTone.Idle
        };
        RunIndicator.Text = active is not null ? $"{active.Status} · {Profile.ResolvePosition(active.Position) ?? active.Position}" :
            _running is not null ? "序列运行中" : _recoveringAs160 ? "设备恢复中" : recoveryNeeded ? "设备待恢复" :
            stopped ? "序列已停止" : "就绪";

        if (active is not null)
            StatusSequence.Text = $"当前第 {activeIndex + 1} / {checkedInjections.Length} 行";
        else if (ReferenceEquals(MainTabs.SelectedItem, DilutionTab))
            StatusSequence.Text = $"共 {Dilutions.Count} 行 · 已勾选 {Dilutions.Count(row => row.Enabled)} 行";
        else
            StatusSequence.Text = $"共 {Injections.Count} 行 · 已勾选 {checkedInjections.Length} 行";

        var totalSeconds = checkedInjections.Sum(row =>
            SequenceInput.TryAcquisitionSeconds(row.AcquisitionTime, out var seconds) ? (long)seconds : 0);
        StatusEstimate.Text = ReferenceEquals(MainTabs.SelectedItem, DilutionTab) && _running is null
            ? $"定容 {Profile.FillVolume:0} µL"
            : $"预计采集 {totalSeconds / 60m:0.##} min";
    }

    private void UpdateInjectionExecution(InjectionRow row)
    {
        if (Profile.ResolvePosition(row.Position) is { } position)
        {
            InjectionTrayMap.UpdateExecutionAt(position);
            OverviewTray.UpdateExecutionAt(position);
        }
        UpdateWorkbenchStatus();
    }
}
