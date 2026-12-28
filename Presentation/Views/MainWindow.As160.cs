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
                return _defaultInjectionDevice is SimulatedInjectionDevice ? "模拟设备" :
                    _automatic && !_serialSettingsOpen && !_diagnosticsOpen ? _searchStatus : "设备未连接";
            var state = device.ConnectionError is not null ? "连接中断" :
                _recoveringAs160 || _running?.IsCancellationRequested == true ? "停止确认中" :
                _running is not null ? "运行中" :
                device.NeedsRecovery ? "待恢复" :
                device.ParameterSavePending ? "保存未确认" :
                device.PendingParameterReview is not null ? "参数待复核" :
                device.FreshStatus is { IsFault: true } ? "仪器异常" :
                device.FreshStatus is { State: As160State.SelfTest } ? "自检中" :
                device.StartProblem() is null ? "已就绪" : "等待就绪";
            return $"{device.Port} · {state}";
        }
    }

    public bool DeviceReady => DeviceCanRun;

    private As160Discovery? _discovery;
    private bool _automatic;
    private CancellationTokenSource? _searchCancellation;
    private Task _searchTask = Task.CompletedTask;
    private string _searchStatus = "自动搜索中";

    internal void EnableAs160Discovery(As160Discovery discovery)
    {
        if (_defaultInjectionDevice is not null || _discovery is not null) return;
        _discovery = discovery;
        _automatic = true;
        Loaded += (_, _) => MonitorConnection();
    }

    private void MonitorConnection()
    {
        if (_deviceMonitor is null)
        {
            _deviceMonitor = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _deviceMonitor.Tick += (_, _) => CheckConnection();
        }
        if (_automatic || _as160Device is not null)
        {
            _deviceMonitor.Start();
            CheckConnection();
        }
        else
            _deviceMonitor.Stop();
    }

    private void CheckConnection()
    {
        if (_serialSettingsOpen || _diagnosticsOpen || _exitInProgress) return;
        if (_automatic && _discovery is not null && _searchTask.IsCompleted && _running is null &&
            !_recoveringAs160 && CanSearch(_as160Device))
            _searchTask = SearchForDeviceAsync(_discovery);

        if (_displayedDeviceStatus == DeviceModeText) return;
        var recovered = _displayedDeviceStatus?.EndsWith("待恢复", StringComparison.Ordinal) == true &&
            _running is null && !_recoveringAs160 && DeviceCanRun;
        UpdateDeviceControls();
        if (recovered)
            StatusLine.Text = "设备已恢复空闲。";
    }

    private static bool CanSearch(As160Device? device)
    {
        if (device is null) return true;
        // An interrupted operation or parameter write must be reconciled on its original
        // port. Do not discard that state or silently transfer it to another instrument.
        if (device.NeedsRecovery || device.ParameterSavePending || device.PendingParameterReview is not null)
            return false;
        return device.ConnectionError is not null ||
            device.Status is { } status && System.Diagnostics.Stopwatch.GetElapsedTime(status.Timestamp) > TimeSpan.FromSeconds(12);
    }

    private async Task SearchForDeviceAsync(As160Discovery discovery)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
        _searchCancellation = cancellation;
        _searchStatus = "自动搜索中";
        try
        {
            if (_as160Device is { } lost)
            {
                _as160Device = null;
                UpdateDeviceControls();
                try { await lost.DisposeAsync(); }
                catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    // Unplugged USB adapters can fail on close even though the port is already gone.
                    System.Diagnostics.Trace.TraceWarning("清理已断开的串口时出错：{0}", error.Message);
                }
            }

            var progress = new Progress<string>(status =>
            {
                if (_searchCancellation != cancellation || cancellation.IsCancellationRequested || _searchStatus == status)
                    return;
                _searchStatus = status;
                UpdateDeviceControls();
            });
            var device = await discovery.FindAsync(_lastSerialPort, cancellation.Token, progress);
            if (cancellation.IsCancellationRequested || _exitInProgress || _serialSettingsOpen || _diagnosticsOpen ||
                _running is not null || !_automatic || _as160Device is not null)
            {
                await device.DisposeAsync();
                return;
            }
            _as160Device = device;
            _lastSerialPort = device.Port;
            RefreshConnectionValidation();
            UpdateDeviceControls();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        catch (Exception error)
        {
            _automatic = false;
            _deviceMonitor?.Stop();
            StatusLine.Text = $"自动连接已暂停。{error.Message} 请在「连接设备」中重试。";
            UpdateDeviceControls();
        }
        finally
        {
            _searchCancellation = null;
        }
    }

    private async Task PauseSearchAsync()
    {
        _searchCancellation?.Cancel();
        await _searchTask;
    }

    private void RefreshConnectionValidation()
    {
        if (_showInjectionValidation)
            foreach (var row in Injections)
                RefreshInjectionValidation(row);
    }

    private async void OpenAs160DeviceSettings(object sender, RoutedEventArgs e)
    {
        if (_running is not null || _exitInProgress || _serialSettingsOpen || _diagnosticsOpen || _recoveringAs160)
            return;

        _serialSettingsOpen = true;
        UpdateDeviceControls();
        try
        {
            await PauseSearchAsync();
            var simulated = UsesSimulation;
            (_as160Device, _automatic) = await As160DeviceDialog.ShowAsync(this, _as160Device, _lastSerialPort,
                _discovery, _automatic);
            if (simulated != UsesSimulation) SwitchExecutionMode(simulated);
            if (_as160Device is { } device)
                _lastSerialPort = device.Port;
            RefreshConnectionValidation();
            if (_as160Device is { NeedsRecovery: true })
                StatusLine.Text = "请先执行「停止并恢复」。";
            else if (_as160Device is null)
                StatusLine.Text = _automatic ? "正在自动识别 AS160，首次通信可能触发仪器自检。" :
                    _discovery is null ? "" : "已暂停自动连接。可在「连接设备」中手动连接或恢复自动搜索。";
            else
                StatusLine.Text = _as160Device.StartProblem() ?? "设备已就绪。";
        }
        finally
        {
            _serialSettingsOpen = false;
            MonitorConnection();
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
            await PauseSearchAsync();
            await As160DiagnosticsView.ShowAsync(this, _as160Device, GetCurrentMonitorWorkArea());
        }
        finally
        {
            _diagnosticsOpen = false;
            MonitorConnection();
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
        await PauseSearchAsync();
        if (_as160Device is not { } device)
            return;
        await device.DisposeAsync();
        _as160Device = null;
    }
}
