using System.Windows;
using Autosampler.Application.Dilution;
using Autosampler.Domain.Sequences;
using Autosampler.Infrastructure.Devices.As160;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private bool _dilutionRunning;
    private bool _dilutionDispatched;
    private DilutionRow? _activeDilutionRow;
    private string _activeDilutionStep = "";

    private async void StartDilution(object sender, RoutedEventArgs e)
    {
        if (_running is not null || _exitInProgress || _serialSettingsOpen || _diagnosticsOpen || _recoveringAs160)
            return;
        if (!SequenceGridEditing.Commit(DilutionGrid))
        {
            ShowDilutionStartWarning("当前编辑无法提交，请检查正在编辑的单元格。");
            return;
        }
        if (_dilutionDispatched)
        {
            ShowDilutionStartWarning("当前稀释序列已有下发记录。请核对盘面上的实际用量及瓶位，准备新的待执行稀释序列。");
            return;
        }
        if (!Dilutions.Any(row => row.Enabled))
        {
            ShowDilutionStartWarning("请至少勾选一条稀释任务。");
            return;
        }

        PrepareDilutionCalculation();
        if (_dilutionPlan is not { IsComplete: true } plan)
        {
            ShowDilutionStartWarning("稀释序列的瓶位、倍数或用量校验未通过。请查看表格下方的异常行提示。");
            return;
        }
        if (InjectionDevice is not As160Device device)
        {
            ShowDilutionStartWarning("请先连接 AS160，再开始稀释。");
            return;
        }
        if (device.StartProblem() is { } problem)
        {
            ShowDilutionStartWarning(problem);
            return;
        }

        if (!ConfirmDilutionStart(plan))
            return;
        // The instrument may change state while the operator reviews the batch.
        if (device.StartProblem() is { } changed)
        {
            ShowDilutionStartWarning(changed);
            return;
        }
        var jobs = DilutionSequenceRunner.CreateJobs(Dilutions, plan);
        await (_sequenceRunTask = RunDilutionAsync(device, jobs));
    }

    private async Task RunDilutionAsync(As160Device device, IReadOnlyList<DilutionJob> jobs)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _running = cancellation;
        _dilutionRunning = true;
        try
        {
            BeginRunLog(false);
            SetRunning(true);
            await new DilutionSequenceRunner(device).RunAsync(jobs, cancellation.Token, (job, step) =>
            {
                _activeDilutionRow = job.Row;
                _dilutionDispatched = true;
                _activeDilutionStep = $"第 {job.Row.Number} 行 · 第 {step.Stage}/{job.Volumes.Steps.Count} 级 · {step.Source} → {step.Destination}";
                StatusLine.Text = _activeDilutionStep;
                LogRunEvent(job.Row, "开始稀释", $"{_activeDilutionStep} · 计划取 {step.MotherVolume:0.0} µL，加 {step.DiluentVolume:0.0} µL");
                UpdateWorkbenchStatus();
            }, _shutdown.Token, (job, step) =>
                LogRunEvent(job.Row, "稀释级已确认",
                    $"第 {step.Stage}/{job.Volumes.Steps.Count} 级 · {step.Source} → {step.Destination} · 取 {step.MotherVolume:0.0} µL，加 {step.DiluentVolume:0.0} µL"));
            StatusLine.Text = $"实机稀释已完成，共 {jobs.Count} 行、{jobs.Sum(job => job.Volumes.Steps.Count)} 组。";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            if (_activeDilutionRow is { Status: not "已完成" } stopped)
                stopped.Status = "已停止";
            StatusLine.Text = "稀释已停止。请核对已下发组的瓶位和剩余容量。";
        }
        catch (Exception error)
        {
            if (_activeDilutionRow is { Status: not "已完成" } failed)
                failed.Status = "稀释异常";
            StatusLine.Text = $"稀释异常：{error.Message}";
            if (!_exitInProgress)
                ShowDilutionStartWarning(error.Message, "稀释异常");
        }
        finally
        {
            _activeDilutionRow = null;
            _dilutionRunning = false;
            _running = null;
            SetRunning(false);
        }
    }

    private void ShowDilutionStartWarning(string message, string title = "无法启动稀释")
    {
        StatusLine.Text = message;
        ConfirmationDialog.Show(this, title, message, "IconFlask", "IconWarning",
            new ConfirmationAction(ConfirmationResult.Cancel, "关闭", WorkbenchDialogTone.Primary));
    }
}
