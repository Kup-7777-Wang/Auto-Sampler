using System.Windows;
using Autosampler.Application.Common;
using Autosampler.Application.Devices;
using Autosampler.Application.Injection;
using Autosampler.Domain.Sequences;
using Autosampler.Infrastructure.Devices;
using Autosampler.Infrastructure.Devices.As160;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private readonly IInjectionDevice _defaultInjectionDevice;
    private As160Device? _as160Device;
    private bool _useAs160;
    private bool _serialSettingsOpen;
    private bool _recoveringAs160;

    private IInjectionDevice InjectionDevice => _useAs160 && _as160Device is { } device ? device : _defaultInjectionDevice;
    private bool UsesSimulation => InjectionDevice is SimulatedInjectionDevice;

    private async void OpenAs160DeviceSettings(object sender, RoutedEventArgs e)
    {
        if (_running is not null || _exitInProgress || _serialSettingsOpen || _recoveringAs160)
            return;

        _serialSettingsOpen = true;
        UpdateDeviceControls();
        try
        {
            (_as160Device, _useAs160) = await As160DeviceDialog.ShowAsync(this, _as160Device, _useAs160);
            PropertyChanged?.Invoke(this, new(nameof(DeviceModeText)));
            PropertyChanged?.Invoke(this, new(nameof(TrayStatusText)));
            if (_useAs160)
                StatusLine.Text = "实机使用固件默认后洗。";
        }
        finally
        {
            _serialSettingsOpen = false;
            UpdateDeviceControls();
        }
    }

    private bool CheckAs160Start(IReadOnlyList<InjectionJob> jobs, List<SequenceValidationIssue> issues)
    {
        if (InjectionDevice is not As160Device device)
            return true;
        if (device.StartProblem() is { } problem)
        {
            ShowInjectionStartWarning([], problem);
            return false;
        }
        foreach (var job in jobs.Where(job => job.Request.Volume <= 0))
        {
            var issue = new SequenceValidationIssue(job.Row, nameof(InjectionRow.Volume), "进样量",
                SequenceValidationCode.OutOfRange, "实机进样量须大于 0", "单通道实机进样量须大于 0 µL。");
            UpdateInjectionErrorMarks(job.Row, [issue]);
            issues.Add(issue);
        }
        if (issues.Count == 0)
            return true;

        _showInjectionValidation = true;
        ShowInjectionStartWarning(issues);
        return false;
    }

    private void UpdateDeviceControls()
    {
        var running = _running is not null;
        var recoveryNeeded = _as160Device is { NeedsRecovery: true };
        DeviceSettingsButton.IsEnabled = !running && !_serialSettingsOpen && !_recoveringAs160;
        RunButton.IsEnabled = !running && !_serialSettingsOpen && !_recoveringAs160;
        RunButton.Content = _useAs160 ? "开始实机序列" : "开始模拟";
        StopButton.IsEnabled = !_serialSettingsOpen && !_recoveringAs160 && (running || recoveryNeeded);
        StopButton.Content = !running && recoveryNeeded ? "停止并恢复" : "停止序列";
    }

    private async Task RecoverAs160Async()
    {
        if (_as160Device is not { NeedsRecovery: true } device || _serialSettingsOpen || _recoveringAs160 || _exitInProgress)
            return;

        _recoveringAs160 = true;
        UpdateDeviceControls();
        StatusLine.Text = "正在等待仪器停止并恢复空闲。";
        try
        {
            await device.StopAsync(CancellationToken.None);
            StatusLine.Text = "设备已停止并恢复空闲。";
        }
        catch (Exception error)
        {
            StatusLine.Text = error.Message;
            MessageBox.Show(this, error.Message, "设备停止未确认", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _recoveringAs160 = false;
            UpdateDeviceControls();
        }
    }

    private async Task DisposeAs160Async()
    {
        if (_as160Device is not { } device)
            return;
        await device.DisposeAsync();
        _as160Device = null;
        _useAs160 = false;
    }
}
