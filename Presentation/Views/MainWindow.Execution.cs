using System.Windows;
using System.Windows.Controls;
using Autosampler.Application.Common;
using Autosampler.Application.Injection;
using Autosampler.Domain.Methods;
using Autosampler.Domain.Sequences;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private IReadOnlyList<InjectionJob> _runJobs = [];
    private InjectionRow? _activeInjection;
    private string? _lastInterruption;
    private string? _otherInterruption;
    // A simulated session may replay a real batch but must never edit its historical rows.
    private int FirstEditableIndex => Math.Max(InjectionCursor.NextIndex, _deviceCursor.NextIndex);
    private readonly Dictionary<InjectionRow, (string Status, double Progress, string Time)> _otherResults = [];

    private void CheckSequence(object sender, RoutedEventArgs e)
    {
        if (_running is not null || !SequenceGridEditing.Commit(InjectionGrid)) return;
        var issues = new List<SequenceValidationIssue>();
        var jobs = BuildJobs(issues);
        _showInjectionValidation = issues.Count > 0;
        if (_showInjectionValidation || jobs.Count == 0)
        {
            ShowInjectionStartWarning(issues, issues.Count > 0 ? null : "没有待执行的勾选行，请添加或勾选进样任务。");
            return;
        }
        StatusLine.Text = $"已检查 {jobs.Count} 针，未向设备发送指令。";
        ReviewInjection(jobs, true);
    }

    private static string DescribeMethod(InjectorMethod method)
    {
        var mode = method.Injection switch
        {
            InjectionMode.FullLoop => $"满环，过量 {method.ExcessVolume} µL",
            InjectionMode.Partial => "部分",
            _ => "无损"
        };
        var wash = method.RequiresPreWash ? $"前洗 1 次 {method.WashVolume} µL" : "无前洗";
        return $"{method.DisplayName} · {mode} · {wash}";
    }

    private bool ReviewInjection(IReadOnlyList<InjectionJob> jobs, bool checkOnly)
    {
        var first = jobs[0].Row.Number;
        var total = jobs.Sum(j => (long)j.Seconds);
        var panel = new StackPanel();
        void Line(string value, string color = "TextMain", bool heading = false) =>
            panel.Children.Add(ReviewText(value, color, heading));
        Line($"{(checkOnly ? "仅检查，不下发" : UsesSimulation ? "模拟运行" : DeviceModeText)}    ·    第 {first} 行开始    ·    共 {jobs.Count} 针", "Navy", true);
        Line($"采集计时合计 {total / 60m:0.##} min，不含进样、洗针及等待设备的时间。", "Muted");
        var before = jobs.Where(job => job.Request.Method.RequiresPreWash).ToArray();
        if (before.Length > 0)
            Line($"其中 {before.Length} 针需前洗，每针进样前清洗 1 次。请核对清洗液余量及废液容器。", "Warning");
        Line("当前实机固件固定执行后洗，方法中的清洗体积仅用于前洗。", "Muted");
        if (_injectionPath != null && InjectionCursor.NextIndex == 0)
            Line("当前文件作为新批次执行，不继承上次运行进度。", "Warning", true);
        if (_lastInterruption != null)
        {
            Line(_lastInterruption, "Warning", true);
            Line("中断针不会自动重试。需要补测时，请取消并复制该行到末尾。", "Warning");
        }
        var warnings = new List<string>();
        var dilutionPositions = Dilutions.Where(d => d.Enabled).SelectMany(ReferencesFor)
            .Select(r => Profile.ResolvePosition(r.Position)).OfType<string>().ToHashSet();
        var shared = jobs.Select(j => j.Request.Position).Where(dilutionPositions.Contains).Distinct().ToArray();
        if (shared.Length != 0)
            warnings.Add($"稀释表也使用了 {string.Join("、", shared)}，请核实瓶内液体和执行顺序。");
        foreach (var group in jobs.GroupBy(j => j.Request.Position))
            if (group.Select(j => j.Row.Name.Trim()).Distinct().Skip(1).Any())
                warnings.Add($"{group.Key} 对应不同样品名称，请核实第 {string.Join("、", group.Select(j => j.Row.Number))} 行。");
        foreach (var job in jobs)
        {
            if (string.IsNullOrWhiteSpace(job.Row.Name)) warnings.Add($"第 {job.Row.Number} 行未填样品名。");
            if (job.Seconds == 0) warnings.Add($"第 {job.Row.Number} 行采集时间为零。");
            if (job.Request.Volume == 0) warnings.Add($"第 {job.Row.Number} 行进样量为零，只能用于模拟。");
        }
        if (!checkOnly && UsesSimulation && first == 1 && warnings.Count == 0) return true;
        if (warnings.Count > 0)
        {
            Line("需人工核对", "Warning", true);
            foreach (var warning in warnings) Line(warning, "Warning");
        }
        Line("请核对样品、瓶位、方法和可用液量", "Navy", true);
        foreach (var job in jobs)
        {
            Line($"第 {job.Row.Number} 行    {job.Request.Position}    {job.Row.Name}", "TealHover", true);
            Line($"{job.Request.Volume} µL    {DescribeMethod(job.Request.Method)}    采集 {job.Row.AcquisitionTime} min（计时 {job.Seconds} s）");
        }
        var dialog = ReviewDialog("进样核对", panel, "IconList");
        var close = dialog.AddAction(checkOnly ? "关闭" : "取消", cancel: true);
        if (!checkOnly)
        {
            var start = dialog.AddAction($"从第 {first} 行{(UsesSimulation ? "模拟" : "开始进样")}", WorkbenchDialogTone.Primary);
            if (shared.Length > 0) RequireSharedBottleCheck(panel, start);
            start.Click += (_, _) => dialog.Accept();
        }
        return dialog.ShowWithShade(close) == true;
    }

    private void InterruptInjection(InjectionRow row, string status, string? message = null)
    {
        var phase = row.Status switch
        {
            "进样前清洗" => "前洗阶段中断，未下发进样",
            "等待切阀" => "切阀未确认",
            _ => "已收到切阀通知"
        };
        _lastInterruption = $"第 {row.Number} 行 · {row.Position} · {row.Name} · {status}（{phase}）";
        row.Status = status;
        LogRunEvent(row, "中断核对", $"{phase}  {message}");
    }

    private void SyncInjectionLocks()
    {
        for (var i = 0; i < Injections.Count; i++)
        {
            var row = Injections[i];
            row.IsLocked = i < FirstEditableIndex;
            if (row.IsLocked && !row.Enabled) row.Status = "已跳过";
        }
    }

    private void SwitchExecutionMode(bool wasSimulation)
    {
        if (wasSimulation == UsesSimulation) return;
        ClearUndo(true);
        (_lastInterruption, _otherInterruption) = (_otherInterruption, _lastInterruption);
        var previous = new Dictionary<InjectionRow, (string Status, double Progress, string Time)>(_otherResults);
        _otherResults.Clear();
        foreach (var row in Injections)
        {
            if (row.IsLocked) _otherResults[row] = (row.Status, row.Progress, row.TimeProgress);
            row.ValidationMessages = new Dictionary<string, string>();
            (row.Status, row.Progress, row.TimeProgress) = previous.TryGetValue(row, out var state)
                ? state : (row.Enabled ? "待进样" : "未勾选", 0d, "—");
        }
        SyncInjectionLocks();
        UpdateSequenceSummary(TrayViewMode.Injection);
    }

    private void RecordExecution(SequenceRow row)
    {
        if (_running is null || (row != _activeInjection && row != _activeDilutionRow)) return;
        LogRunEvent(row, row.Status, row is InjectionRow { TimeProgress: not "—" } injection ? injection.TimeProgress : "");
        if (_followExecution && row.Status is "进样前清洗" or "等待切阀" or "运行中") FollowTask(row);
        UpdateWorkbenchStatus();
    }

    private void LocateActiveTask(object sender, RoutedEventArgs e)
    {
        if ((_activeInjection as SequenceRow ?? _activeDilutionRow) is not { } row) return;
        MainTabs.SelectedItem = row is InjectionRow ? InjectionTab : DilutionTab;
        _followExecution = true;
        FollowTask(row);
    }

    private void FollowTask(SequenceRow row)
    {
        var grid = row is InjectionRow ? InjectionGrid : DilutionGrid;
        if (MainTabs.SelectedItem != (row is InjectionRow ? InjectionTab : DilutionTab)) return;
        _followingSelection = true;
        try
        {
            var cell = new DataGridCellInfo(row, grid.Columns[2]);
            grid.ScrollIntoView(row, cell.Column);
            grid.SelectedCells.Clear();
            grid.CurrentCell = cell;
            grid.SelectedCells.Add(cell);
        }
        finally { _followingSelection = false; }
    }
}
