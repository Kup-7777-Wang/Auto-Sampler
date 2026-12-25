using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Autosampler.Infrastructure.Devices.As160;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

internal sealed class As160DeviceDialog
{
    private readonly ComboBox _ports = new() { MinWidth = 120, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _state = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 5) };
    private readonly TextBlock _notice = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 10) };
    private readonly TextBox _log = new()
    {
        FontFamily = new("Consolas"), FontSize = 12, Height = 128, IsReadOnly = true,
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly Button _refresh = new() { Content = "刷新" };
    private readonly Button _open = new() { Content = "打开串口" };
    private readonly Button _query = new() { Content = "查询版本" };
    private readonly Button _disconnect = new() { Content = "断开串口" };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly WorkbenchDialog _dialog;
    private readonly Button _close;
    private readonly Button _activate;
    private Task? _operation;
    private bool _busy;

    private As160DeviceDialog(Window owner, As160Device? device, bool useSerial)
    {
        Device = device;
        UseSerial = useSerial;
        var actions = new WrapPanel();
        actions.Children.Add(_ports);
        foreach (var button in new[] { _refresh, _open, _query, _disconnect })
        {
            button.Margin = new Thickness(0, 0, 8, 0);
            actions.Children.Add(button);
        }

        var form = new StackPanel { Margin = new Thickness(0, 14, 0, 14) };
        form.Children.Add(actions);
        form.Children.Add(_state);
        form.Children.Add(new TextBlock
        {
            Text = "打开串口仅监听。首条合法查询会锁定 RS232 控制端并启动仪器自检。",
            TextWrapping = TextWrapping.Wrap
        });
        form.Children.Add(new TextBlock
        {
            Text = "实机使用固件默认后洗。方法里的洗针模式和清洗体积用于模拟或其他设备配置。",
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap
        });
        form.Children.Add(_notice);
        form.Children.Add(_log);
        _dialog = new WorkbenchDialog(owner, "AS160 串口连接", "IconList", 620, form);
        _close = _dialog.AddAction("返回", cancel: true);
        _activate = _dialog.AddAction("使用实机", WorkbenchDialogTone.Primary);
        _activate.Click += (_, _) =>
        {
            if (Device?.StartProblem() is not null || Device is null)
                return;
            UseSerial = true;
            _dialog.Accept();
        };
        _refresh.Click += (_, _) => RefreshPorts();
        _ports.SelectionChanged += (_, _) => RefreshStatus();
        _open.Click += (_, _) => _operation = OperateAsync(OpenAsync);
        _query.Click += (_, _) => _operation = OperateAsync(QueryAsync);
        _disconnect.Click += (_, _) => _operation = OperateAsync(DisconnectAsync);
        RefreshPorts();
    }

    public As160Device? Device { get; private set; }
    public bool UseSerial { get; private set; }

    public static async Task<(As160Device? Device, bool UseSerial)> ShowAsync(
        Window owner, As160Device? device, bool useSerial)
    {
        var view = new As160DeviceDialog(owner, device, useSerial);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) => view.RefreshStatus();
        timer.Start();
        try
        {
            view._dialog.ShowWithShade(view._close);
        }
        finally
        {
            timer.Stop();
            view._lifetime.Cancel();
            try
            {
                if (view._operation is not null)
                    await view._operation;
            }
            finally
            {
                view._lifetime.Dispose();
            }
        }
        return (view.Device, view.UseSerial);
    }

    private void RefreshPorts()
    {
        try
        {
            var oldPort = Device?.Port ?? _ports.SelectedItem as string;
            var ports = As160SerialPort.PortNames();
            if (oldPort is not null && !ports.Contains(oldPort, StringComparer.OrdinalIgnoreCase))
                ports = [oldPort, .. ports];
            _ports.ItemsSource = ports;
            _ports.SelectedItem = ports.FirstOrDefault(port => string.Equals(oldPort, port, StringComparison.OrdinalIgnoreCase))
                ?? ports.FirstOrDefault();
            _notice.Text = ports.Length == 0 ? "未发现可用串口。连接 USB 转串口后，点击「刷新」。" : "";
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _notice.Text = $"无法枚举串口。{error.Message}";
        }
        RefreshStatus();
    }

    private async Task OperateAsync(Func<CancellationToken, Task> action)
    {
        _busy = true;
        _notice.Text = "";
        RefreshStatus();
        try
        {
            await action(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or TimeoutException)
        {
            _notice.Text = error.Message;
        }
        finally
        {
            _busy = false;
            RefreshStatus();
        }
    }

    private async Task OpenAsync(CancellationToken token)
    {
        if (_ports.SelectedItem is not string port)
            return;

        // Preserve the recovery requirement if the same link must be reopened after a communication failure.
        var needsRecovery = Device is { NeedsRecovery: true };
        if (Device is { } previous)
        {
            if (!string.Equals(port, previous.Port, StringComparison.OrdinalIgnoreCase))
                return;
            await previous.DisposeAsync();
        }

        var transport = await Task.Run(() => new As160SerialPort(port), token);
        if (token.IsCancellationRequested)
        {
            await Task.Run(transport.Dispose);
            token.ThrowIfCancellationRequested();
        }
        Device = new As160Device(port, transport, As160Timeouts.Default, needsRecovery);
        _notice.Text = needsRecovery
            ? "串口已重新打开。返回进样页执行「停止并恢复」。"
            : "串口已打开，正在监听。发送版本查询后，等待设备空闲即可启用实机。";
    }

    private async Task QueryAsync(CancellationToken token)
    {
        if (Device is not { } device)
            return;
        var version = await device.QueryVersionAsync(token);
        _notice.Text = $"收到版本 {version}。当前固件可能返回固定版本值。";
    }

    private async Task DisconnectAsync(CancellationToken token)
    {
        if (Device is not { NeedsRecovery: false } device)
            return;
        await device.DisposeAsync();
        Device = null;
        UseSerial = false;
        _notice.Text = "串口已断开，工作台将使用模拟设备。";
    }

    private void RefreshStatus()
    {
        var device = Device;
        var fault = device?.ConnectionError;
        var status = device?.FreshStatus;
        _state.Text = device is null ? "串口未打开" :
            $"{device.Port} · 115200 8N1 · " +
            (fault ?? (status is null ? "等待状态上报" : Describe(status.State))) +
            (status?.Sks is { } sks ? $" · SKS {(sks == 0 ? "Load" : sks == 1 ? "Inject" : sks.ToString())}" : "") +
            (device.QueryVersion is { } version ? $" · 版本 {version}" : "");
        var wire = device is null ? "" : string.Join(Environment.NewLine, device.RecentLog());
        if (_log.Text != wire)
        {
            _log.Text = wire;
            _log.ScrollToEnd();
        }

        _ports.IsEnabled = !_busy && device is null;
        _refresh.IsEnabled = !_busy && device is null;
        _open.IsEnabled = !_busy && _ports.SelectedItem is string &&
            (device is null || fault is not null || device.NeedsRecovery);
        _open.Content = device is null ? "打开串口" : "重新打开串口";
        _query.IsEnabled = !_busy && device is not null && fault is null && !device.NeedsRecovery;
        _disconnect.IsEnabled = !_busy && device is { NeedsRecovery: false };
        _activate.IsEnabled = !_busy && device is not null && device.StartProblem() is null;
    }

    private static string Describe(As160State state) => state switch
    {
        As160State.Idle => "空闲",
        As160State.SelfTest => "自检中",
        As160State.Washing => "清洗中",
        As160State.Injecting => "进样中",
        As160State.TrayError => "进样盘异常",
        As160State.EmptyVial => "空瓶异常",
        As160State.Error => "设备异常",
        As160State.Diluting => "稀释中",
        _ => $"设备状态 {(byte)state}"
    };
}
