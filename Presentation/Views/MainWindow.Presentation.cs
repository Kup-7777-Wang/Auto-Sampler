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
        if (!SequenceGridEditing.Commit(grid)) return;
        rows = rows.Where(r => !r.IsLocked);
        if (!rows.Any()) { UpdateSequenceSummary(TrayViewMode.Injection); return; }
        SaveUndo(injection);
        var enabled = rows.Any(row => !row.Enabled);
        foreach (var row in rows)
            row.Enabled = enabled;
        UpdateSequenceSummary(injection ? TrayViewMode.Injection : TrayViewMode.Dilution);
    }

    private void SequenceViewSelectionChanged(object sender, SelectedCellsChangedEventArgs e)
    {
        if (sender is DataGrid grid)
        {
            if (grid.IsKeyboardFocusWithin && !_followingSelection) _followExecution = false;
            SequenceTableView.SetViewedRow(grid, SequenceTableView.ViewedCell(grid).Item as SequenceRow);
        }
    }

    private void WorkbenchTabChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, MainTabs))
            UpdateWorkbenchStatus();
    }

    private void UpdateWorkbenchStatus()
    {
        if (StatusSequence is null || MainTabs is null || RunPanel is null) return;
        bool running = _running is not null, stopping = _running?.IsCancellationRequested == true;
        var recovery = _as160Device is { NeedsRecovery: true };
        var onDilution = MainTabs.SelectedItem == DilutionTab;
        var last = _lastInterruption;
        var next = Injections.Skip(InjectionCursor.NextIndex).FirstOrDefault(r => r.Enabled);
        var review = _as160Device?.PendingParameterReview;
        var interrupted = !running && !onDilution && last != null;
        var showDetail = running || recovery || _recoveringAs160 || interrupted || review != null ||
                         _as160Device?.ParameterSavePending == true || _logProblem != null || (onDilution && _dilutionDispatched);
        RunPanel.Visibility = showDetail ? Visibility.Visible : Visibility.Collapsed;
        GlobalStop.Content = recovery && !running ? "停止并恢复" : _dilutionRunning ? "停止稀释" : "停止序列";
        GlobalStop.IsEnabled = !stopping && !_recoveringAs160;
        GlobalStop.Visibility = (running || recovery) && MainTabs.SelectedItem != InjectionTab && !onDilution
            ? Visibility.Visible : Visibility.Collapsed;
        LocateTask.Visibility = running && !stopping ? Visibility.Visible : Visibility.Collapsed;
        LocateTask.Content = _dilutionRunning ? "定位当前任务" : "回到当前针";
        RunDetail.Text = stopping || _recoveringAs160 ? "正在停止，等待设备确认空闲…" :
            _dilutionRunning ? _activeDilutionRow == null ? "正在准备稀释" : $"{_activeDilutionStep}  ·  {_activeDilutionRow.Name}" :
            _activeInjection is { } row ? $"第 {row.Number} 行  ·  {row.Position}  ·  {row.Name}  ·  {row.Status}" +
                (row.Status == "采集中" ? $"  ·  本针剩余 {row.TimeProgress.Split(' ')[0]}" : "") :
            recovery ? "设备动作尚未确认结束，请执行「停止并恢复」。" :
            _as160Device?.ParameterSavePending == true ? "参数保存未确认，请检查设备并等待保存结果。" :
            review is not null ? $"请到设备调试重新读取「{review.Parameter.Label}」并核对。" :
            interrupted ? $"{last}   ·   {(next == null ? "无后续勾选任务" : $"下一针为第 {next.Number} 行 · {next.Name} · {next.Position}")}" :
            onDilution && _dilutionDispatched ? "本批已有下发记录，已锁定。请核对各级执行记录及实际瓶位。" : "";
        if (_logProblem != null) RunDetail.Text += "  " + _logProblem;
        RunIndicator.Text = stopping ? "停止中" : _dilutionRunning ? "稀释运行中" : running ? "进样运行中" :
            _recoveringAs160 ? "恢复中" : recovery ? "待恢复" : interrupted ? "进样中断" :
            InjectionDevice == null ? "离线编辑" : !DeviceCanRun ? "暂不可运行" : UsesSimulation ? "模拟待机" : "设备就绪";
        RunIndicator.SetResourceReference(TextBlock.ForegroundProperty,
            stopping || recovery || interrupted || _recoveringAs160 ? "Warning" :
            running ? "StateRunningText" : !DeviceCanRun ? "Muted" : "TealHover");
        if (_dilutionRunning || (!running && onDilution))
        {
            var count = Dilutions.Count(r => r.Enabled);
            StatusSequence.Text = _dilutionRunning ? $"已完成 {Dilutions.Count(r => r.Status == "已完成")} / {count} 项" :
                $"共 {Dilutions.Count} 行 · 已勾选 {count} 行";
            StatusEstimate.Text = $"定容 {Profile.FillVolume:0} µL";
        }
        else if (_activeInjection is { } active)
        {
            var index = _runJobs.TakeWhile(job => job.Row != active).Count();
            var remaining = _runJobs.Skip(index + 1).Sum(job => (long)job.Seconds);
            if (index < _runJobs.Count)
                remaining += (long)Math.Round(_runJobs[index].Seconds * (1 - active.Progress / 100));
            StatusSequence.Text = $"本次第 {index + 1} / {_runJobs.Count} 针";
            StatusEstimate.Text = $"剩余采集 {remaining / 60m:0.##} min · 约 {FinishTime(remaining)}";
        }
        else
        {
            var pending = Injections.Skip(InjectionCursor.NextIndex).Where(r => r.Enabled).ToArray();
            StatusSequence.Text = $"共 {Injections.Count} 行 · 待执行 {pending.Length} 针";
            var seconds = pending.Sum(r => SequenceInput.TryAcquisitionSeconds(r.AcquisitionTime, out var s) ? (long)s : 0);
            StatusEstimate.Text = $"预计采集 {seconds / 60m:0.##} min";
        }
        StatusEstimate.ToolTip = "仅统计已配置的采集计时，不含进样、清洗和等待设备的时间。";
        if (!running)
        {
            var exhausted = InjectionCursor.NextIndex > 0 && next == null;
            RunButton.IsEnabled = !exhausted && !_serialSettingsOpen && !_diagnosticsOpen && !_recoveringAs160 && DeviceCanRun;
            RunButton.Content = exhausted ? "无待执行针" : InjectionCursor.NextIndex > 0 && next != null
                ? $"从第 {next.Number} 行{(UsesSimulation ? "模拟" : "继续")}" : UsesSimulation ? "开始模拟" : "开始序列";
            RunButton.ToolTip = exhausted ? "请勾选后续任务，或复制原行到表末补测。" :
                InjectionDevice == null ? "请先连接 AS160。离线时可使用「检查序列」。" : _as160Device?.StartProblem();
        }
    }

    private static string FinishTime(long seconds)
    {
        if (seconds > 31536000) return "超过一年";
        var now = DateTime.Now;
        var end = now.AddSeconds(seconds);
        return end.ToString(end.Date == now.Date ? "HH:mm" : "MM-dd HH:mm");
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
