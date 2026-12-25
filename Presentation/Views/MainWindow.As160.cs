using System.Windows;
using System.Windows.Threading;
using Autosampler.Application.Devices;
using Autosampler.Infrastructure.Devices;
using Autosampler.Infrastructure.Devices.As160;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private readonly IInjectionDevice? _defaultInjectionDevice;
    private As160Device? _as160Device;
    private string? _lastSerialPort;
    private DispatcherTimer? _deviceMonitor;
    private string? _displayedDeviceStatus;
    private bool _serialSettingsOpen;
    private bool _diagnosticsOpen;
    private bool _recoveringAs160;

    private IInjectionDevice? InjectionDevice => (IInjectionDevice?)_as160Device ?? _defaultInjectionDevice;
    private bool UsesSimulation => InjectionDevice is SimulatedInjectionDevice;
    private bool DeviceCanRun => InjectionDevice is { } device &&
        (device is not As160Device actual || actual.StartProblem() is null);

    public string DeviceModeText
    {
        get
        {
            if (_as160Device is not { } device)
                return _defaultInjectionDevice is SimulatedInjectionDevice ? "模拟设备" : "设备未连接";
            var state = device.ConnectionError is not null ? "连接中断" :
                _recoveringAs160 || _running?.IsCancellationRequested == true ? "停止确认中" :
                _running is not null ? "运行中" :
                device.NeedsRecovery ? "待恢复" :
                device.ParameterSavePending ? "保存未确认" :
                device.PendingParameterReview is not null ? "参数待复核" :
                device.StartProblem() is null ? "已就绪" : "等待就绪";
            return $"{device.Port} · {state}";
        }
    }

    public bool DeviceReady => DeviceCanRun;

    private async void OpenAs160DeviceSettings(object sender, RoutedEventArgs e)
    {
        if (_running is not null || _exitInProgress || _serialSettingsOpen || _diagnosticsOpen || _recoveringAs160)
            return;

        _serialSettingsOpen = true;
        UpdateDeviceControls();
        try
        {
            var simulated = UsesSimulation;
            _as160Device = await As160DeviceDialog.ShowAsync(this, _as160Device, _lastSerialPort);
            if (simulated != UsesSimulation) SwitchExecutionMode(simulated);
            if (_as160Device is { } device)
            {
                _lastSerialPort = device.Port;
                if (_deviceMonitor is null)
                {
                    _deviceMonitor = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                    _deviceMonitor.Tick += (_, _) =>
                    {
                        if (_displayedDeviceStatus == DeviceModeText)
                            return;
                        var recovered = _displayedDeviceStatus?.EndsWith("待恢复", StringComparison.Ordinal) == true &&
                            _running is null && !_recoveringAs160 && DeviceCanRun;
                        UpdateDeviceControls();
                        if (recovered)
                            StatusLine.Text = "设备已恢复空闲。";
                    };
                }
                _deviceMonitor.Start();
            }
            else
            {
                _deviceMonitor?.Stop();
            }
            if (_showInjectionValidation)
            {
                foreach (var row in Injections)
                    RefreshInjectionValidation(row);
            }
            if (_as160Device is { NeedsRecovery: true })
                StatusLine.Text = "请先执行「停止并恢复」。";
            else
                StatusLine.Text = _as160Device is null ? "" : _as160Device.StartProblem() ?? "实机进样使用固件默认后洗。";
        }
        finally
        {
            _serialSettingsOpen = false;
            UpdateDeviceControls();
        }
    }

    private async void OpenAs160Diagnostics(object sender, RoutedEventArgs e)
    {
        if (_running is not null || _exitInProgress || _serialSettingsOpen || _diagnosticsOpen || _recoveringAs160)
            return;

        _diagnosticsOpen = true;
        UpdateDeviceControls();
        try
        {
            await As160DiagnosticsView.ShowAsync(this, _as160Device, GetCurrentMonitorWorkArea());
        }
        finally
        {
            _diagnosticsOpen = false;
            UpdateDeviceControls();
        }
    }

    private bool CheckAs160Start(IInjectionDevice device)
    {
        if (device is not As160Device actual || actual.StartProblem() is not { } problem)
            return true;

        ShowInjectionStartWarning([], problem);
        return false;
    }

    private void UpdateDeviceControls()
    {
        var running = _running is not null;
        var recoveryNeeded = _as160Device is { NeedsRecovery: true };
        var canOperate = !running && !_serialSettingsOpen && !_diagnosticsOpen && !_recoveringAs160;
        DeviceSettingsButton.IsEnabled = canOperate;
        DiagnosticsButton.IsEnabled = canOperate;
        if (running) RunButton.IsEnabled = false;
        DilutionRunButton.IsEnabled = !_dilutionDispatched && canOperate && _as160Device is not null && DeviceCanRun;
        RunButton.Content = UsesSimulation ? "开始模拟" : "开始序列";
        _displayedDeviceStatus = DeviceModeText;
        PropertyChanged?.Invoke(this, new(nameof(DeviceModeText)));
        PropertyChanged?.Invoke(this, new(nameof(DeviceReady)));
        PropertyChanged?.Invoke(this, new(nameof(TrayStatusText)));
        StopButton.IsEnabled = DilutionStopButton.IsEnabled =
            !_serialSettingsOpen && !_diagnosticsOpen && !_recoveringAs160 && (running || recoveryNeeded) && _running?.IsCancellationRequested != true;
        StopButton.Content = !running && recoveryNeeded ? "停止并恢复" : _dilutionRunning ? "停止稀释" : "停止序列";
        DilutionStopButton.Content = !running && recoveryNeeded ? "停止并恢复" :
            running && !_dilutionRunning ? "停止序列" : "停止稀释";
        UpdateWorkbenchStatus();
    }

    private async Task RecoverAs160Async()
    {
        if (_as160Device is not { NeedsRecovery: true } device || _serialSettingsOpen || _diagnosticsOpen ||
            _recoveringAs160 || _exitInProgress)
            return;

        _recoveringAs160 = true;
        UpdateDeviceControls();
        StatusLine.Text = "正在等待仪器停止并恢复空闲。";
        try
        {
            await device.StopAsync(_shutdown.Token);
            if (device.QueryVersion is null)
            {
                await device.InitializeAsync(_shutdown.Token);
                await device.TryReadTriggerBoardVersionAsync(_shutdown.Token);
            }
            StatusLine.Text = "设备已停止并恢复空闲。";
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            StatusLine.Text = error.Message;
            if (!_exitInProgress)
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
        _deviceMonitor?.Stop();
        if (_as160Device is not { } device)
            return;
        await device.DisposeAsync();
        _as160Device = null;
    }
}
