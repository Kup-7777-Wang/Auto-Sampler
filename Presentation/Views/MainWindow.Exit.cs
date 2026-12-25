using System.ComponentModel;
using System.Diagnostics;
using System.Windows;

using System.Windows.Threading;
using Autosampler.Domain.Methods;
using Autosampler.Infrastructure.Devices.As160;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{

    private readonly CancellationTokenSource _shutdown = new();
    private Task? _sequenceRunTask;
    private Task? _deviceRecoveryTask;
    private bool _exitInProgress;
    private bool _exitApproved;
    private MethodDraft _savedMethodDraft;

    private readonly record struct MethodDraft(string Name, WashMode? Wash, string WashVolume,
        InjectionMode? Mode, string ExcessVolume);

    private MethodDraft CaptureMethodDraft() => new(
        MethodName.Text.Trim(), MethodWash.SelectedValue as WashMode?, MethodWashVolume.Text.Trim(),
        MethodInjection.SelectedValue as InjectionMode?,
        MethodInjection.SelectedValue is InjectionMode.FullLoop ? MethodExcess.Text.Trim() : "");

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exitApproved)
            return;

        e.Cancel = true;
        if (_exitInProgress)
            return;

        _exitInProgress = true;
        // Reissue Close only after the original Closing event has returned.
        Dispatcher.BeginInvoke(DispatcherPriority.Normal, (Action)CompleteExitRequest);
    }

    private async void CompleteExitRequest()
    {
        try
        {
            if (_serialSettingsOpen || _diagnosticsOpen)
                return;

            var editsCommitted = TryCommitSequenceEdits();
            var methodDirty = CaptureMethodDraft() != _savedMethodDraft;
            var changes = new List<string>();
            if (_injectionDirty) changes.Add("进样序列");
            if (_dilutionDirty) changes.Add("稀释序列");
            if (methodDirty) changes.Add("进样器方法");

            var notices = ExitNotices();
            if (!editsCommitted)
                notices.Add("当前单元格的编辑尚未提交。");
            if (changes.Count > 0)
                notices.Add($"未保存的修改：{string.Join("、", changes)}。");
            notices.Add("确定要退出离子色谱进样工作台吗？");

            var actions = new List<ConfirmationAction>
            {
                new(ConfirmationResult.Cancel, "取消", WorkbenchDialogTone.Normal)
            };
            if (changes.Count == 0)
            {
                actions.Add(new(ConfirmationResult.Confirm, "确认退出", WorkbenchDialogTone.Primary));
            }
            else
            {
                actions.Add(new(ConfirmationResult.Discard, "不保存退出", WorkbenchDialogTone.Normal));
                actions.Add(new(ConfirmationResult.Save, "保存并退出", WorkbenchDialogTone.Primary));
            }

            var choice = ConfirmationDialog.Show(this, "退出确认", string.Join("\n\n", notices), "IconExit",
                notices.Count > 1 ? "IconWarning" : "IconQuestion", actions.ToArray());
            if (choice == ConfirmationResult.Cancel)
                return;
            if (choice == ConfirmationResult.Save &&
                (!TryCommitExitEdits() ||
                 (_injectionDirty && !SaveSequence(true, false)) ||
                 (_dilutionDirty && !SaveSequence(false, false)) ||
                 (methodDirty && !TrySaveMethodEditor())))
                return;

            await CloseLocalResourcesAsync();
            _exitApproved = true;
            Close();
        }
        catch (Exception error)
        {
            ShowExitFailure(error.Message);
        }
        finally
        {
            _exitApproved = false;
            _exitInProgress = false;
        }
    }

    private List<string> ExitNotices()
    {
        var notices = new List<string>();
        if (_as160Device is { } device && (_running is not null || _recoveringAs160 ||
                device.NeedsRecovery || device.ConnectionError is not null ||
                device.FreshStatus is not { State: As160State.Idle }))
        {
            notices.Add("仪器可能仍在执行动作。退出会断开串口，请在仪器端查看实际状态。");
        }
        else if (_running is not null)
        {
            notices.Add(UsesSimulation ? "当前模拟运行将在退出时结束。" : "退出会停止上位机的序列调度。");
        }

        var injections = Injections.Count(row => row.Enabled && row.Status != "已完成");
        var dilutions = Dilutions.Count(row => row.Enabled && row.Status != "已完成");
        var unfinished = new List<string>();
        if (injections > 0) unfinished.Add($"进样 {injections} 条");
        if (dilutions > 0) unfinished.Add($"稀释 {dilutions} 条");
        if (unfinished.Count > 0)
            notices.Add($"未完成的任务：{string.Join("、", unfinished)}。");
        return notices;
    }

    private async Task CloseLocalResourcesAsync()
    {
        _shutdown.Cancel();
        await Task.WhenAll(_sequenceRunTask ?? Task.CompletedTask, _deviceRecoveryTask ?? Task.CompletedTask)
            .ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        try
        {
            await DisposeAs160Async();
        }
        catch (Exception error) when (error is System.IO.IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("释放串口时出错：{0}", error.Message);
        }
        _shutdown.Dispose();
    }

    private bool TryCommitSequenceEdits() =>
        SequenceGridEditing.Commit(InjectionGrid) && SequenceGridEditing.Commit(DilutionGrid);

    private bool TryCommitExitEdits()
    {
        if (TryCommitSequenceEdits())
            return true;

        ShowExitFailure("当前单元格的修改未能提交，请检查输入后重试。");
        return false;

    }

    private void ShowExitFailure(string message) =>
        MessageBox.Show(this, message, "无法退出", MessageBoxButton.OK, MessageBoxImage.Warning);
}
