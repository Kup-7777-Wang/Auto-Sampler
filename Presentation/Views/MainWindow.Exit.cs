using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Autosampler.Domain.Methods;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{

    private Task<bool>? _injectionRunTask;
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
            if (_serialSettingsOpen)
                return;

            if (_recoveringAs160 || _as160Device is { NeedsRecovery: true } && _running is null)
            {
                ShowExitFailure("设备尚未确认恢复空闲，请先完成停止并恢复。");
                return;
            }

            var confirmed = false;
            if (_running is not null)
            {
                var run = _injectionRunTask;
                if (!UsesSimulation)
                {
                    ConfirmationDialog.Show(this, "退出确认", "当前设备正在执行序列，请先停止运行后再退出。",
                        "IconExit", "IconWarning",
                        new ConfirmationAction(ConfirmationResult.Cancel, "我知道了", WorkbenchDialogTone.Primary));
                    return;
                }

                if (ConfirmationDialog.Show(this, "退出确认",
                        "当前正在执行模拟序列，退出将终止模拟运行。\n确定要退出软件吗？", "IconExit", "IconWarning",
                        new(ConfirmationResult.Cancel, "取消", WorkbenchDialogTone.Normal),
                        new(ConfirmationResult.Confirm, "停止并退出", WorkbenchDialogTone.Danger)) != ConfirmationResult.Confirm)
                    return;

                confirmed = true;
                if (_running is not null)
                    StopInjectionRun();
                if (run is null || !await run || _running is not null)
                {
                    ShowExitFailure(StatusLine.Text.StartsWith("序列异常", StringComparison.Ordinal)
                        ? StatusLine.Text : "模拟序列未能正常停止，请查看运行状态后重试。");
                    return;
                }
            }

            if (!TryCommitExitEdits())
                return;

            var methodDirty = CaptureMethodDraft() != _savedMethodDraft;
            var changes = new List<string>();
            if (_injectionDirty) changes.Add("进样序列");
            if (_dilutionDirty) changes.Add("稀释序列");
            if (methodDirty) changes.Add("进样器方法");

            if (changes.Count != 0)
            {
                var choice = ConfirmationDialog.Show(this, "退出确认",
                    "当前存在未保存的修改，是否保存后退出？\n\n" +
                    string.Join("\n", changes.Select(item => $"· {item}")), "IconExit", "IconWarning",
                    new(ConfirmationResult.Cancel, "取消", WorkbenchDialogTone.Normal),
                    new(ConfirmationResult.Discard, "不保存退出", WorkbenchDialogTone.Normal),
                    new(ConfirmationResult.Save, "保存并退出", WorkbenchDialogTone.Primary));
                if (choice == ConfirmationResult.Cancel)
                    return;
                if (choice == ConfirmationResult.Save &&
                    ((_injectionDirty && !SaveSequence(true, false)) ||
                     (_dilutionDirty && !SaveSequence(false, false)) ||
                     (methodDirty && !TrySaveMethodEditor())))
                    return;
            }
            else if (!confirmed && ConfirmationDialog.Show(this, "退出确认",
                         "确定要退出离子色谱进样工作台吗？", "IconExit", "IconQuestion",
                         new(ConfirmationResult.Cancel, "取消", WorkbenchDialogTone.Normal),
                         new(ConfirmationResult.Confirm, "确认退出", WorkbenchDialogTone.Primary)) != ConfirmationResult.Confirm)
            {
                return;
            }

            await DisposeAs160Async();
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

    private bool TryCommitExitEdits()
    {
        if (TryCommit(InjectionGrid) && TryCommit(DilutionGrid))
            return true;

        ShowExitFailure("当前单元格的修改未能提交，请检查输入后重试。");
        return false;

        static bool TryCommit(DataGrid grid) =>
            grid.CommitEdit(DataGridEditingUnit.Cell, true) && grid.CommitEdit(DataGridEditingUnit.Row, true);
    }

    private void ShowExitFailure(string message) =>
        MessageBox.Show(this, message, "无法退出", MessageBoxButton.OK, MessageBoxImage.Warning);
}
