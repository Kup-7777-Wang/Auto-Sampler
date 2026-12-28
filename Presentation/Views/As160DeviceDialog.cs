using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Autosampler.Infrastructure.Devices.As160;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

internal sealed class As160DeviceDialog
{
    private readonly ComboBox _ports = new() { Width = 150, Margin = new Thickness(0, 0, 8, 0) };
    private readonly Button _refresh = new() { Content = "刷新", MinWidth = 68 };
    private readonly Button _disconnect = new() { Content = "断开连接", Margin = new Thickness(8, 0, 0, 0) };
    private readonly TextBlock _state = new() { FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _notice = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) };
    private readonly CancellationTokenSource _lifetime = new();
    private readonly WorkbenchDialog _dialog;
    private readonly Button _close;
    private readonly Button _connect;
    private readonly Button _autoButton;
    private readonly bool _allowAutomatic;
    private readonly As160Discovery _serial;
    private bool _automatic;
    private As160Device? _device;
    private Task? _operation;
    private bool _busy;
    private bool _connecting;
    private string? _connectionFailure;

    private As160DeviceDialog(Window owner, As160Device? device, string? lastPort, As160Discovery? discovery, bool automatic)
    {
        _allowAutomatic = discovery is not null;
        _serial = discovery ?? As160Discovery.ForSerialPorts();
        _automatic = automatic;
        _device = device;
        _ports.Style = (Style)owner.FindResource("FormCombo");
        System.Windows.Automation.AutomationProperties.SetName(_ports, "AS160 串口");

        var choices = new StackPanel { Orientation = Orientation.Horizontal };
        choices.Children.Add(_ports);
        choices.Children.Add(_refresh);
        choices.Children.Add(_disconnect);

        var status = new StackPanel();
        status.Children.Add(_state);
        _notice.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        status.Children.Add(_notice);
        var card = new Border { Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 14, 0, 0), Child = status };
        card.Style = (Style)owner.FindResource("Card");
        card.SetResourceReference(Border.BackgroundProperty, "Alternate");

        var form = new StackPanel { Margin = new Thickness(0, 14, 0, 14) };
        form.Children.Add(new TextBlock { Text = "串口", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        form.Children.Add(choices);
        form.Children.Add(card);

        if (_allowAutomatic)
        {
            var hint = new TextBlock
            {
                Text = "自动连接会逐个识别串口，找到 AS160 后停止搜索。首次通信可能触发仪器自检。手动断开后会暂停自动连接。",
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0)
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            form.Children.Add(hint);
        }
        _dialog = new WorkbenchDialog(owner, "连接 AS160", "IconList", 460, form);
        _close = _dialog.AddAction("返回", cancel: true);
        _autoButton = _dialog.AddAction("自动连接");
        _autoButton.Click += (_, _) =>
        {
            if (_busy || _device is not null || !_allowAutomatic) return;
            _automatic = !_automatic;
            if (_automatic)
                _dialog.Accept();
            else
                RefreshPorts(_ports.SelectedItem as string);
        };
        _connect = _dialog.AddAction("手动连接", WorkbenchDialogTone.Primary);
        _connect.MinWidth = 94;
        _connect.Click += (_, _) => _operation = OperateAsync(ConnectAsync, connecting: true);
        _disconnect.Click += (_, _) => _operation = OperateAsync(_ => DisconnectAsync(), connecting: false);
        _refresh.Click += (_, _) => RefreshPorts(_ports.SelectedItem as string ?? lastPort);
        _ports.SelectionChanged += (_, _) => UpdateStatus();
        RefreshPorts(lastPort);
    }

    public static async Task<(As160Device? Device, bool Automatic)> ShowAsync(Window owner, As160Device? device,
        string? lastPort, As160Discovery? discovery, bool automatic)
    {
        var view = new As160DeviceDialog(owner, device, lastPort, discovery, automatic);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        timer.Tick += (_, _) => view.UpdateStatus();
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
        return (view._device, view._automatic);
    }

    private void RefreshPorts(string? preferred)
    {
        try
        {
            var ports = _serial.PortNames();
            preferred = _device?.Port ?? preferred;
            if (_device is { } device && !ports.Contains(device.Port, StringComparer.OrdinalIgnoreCase))
                ports = [device.Port, .. ports];

            _ports.ItemsSource = ports;
            _ports.SelectedItem = ports.FirstOrDefault(port => string.Equals(port, preferred, StringComparison.OrdinalIgnoreCase))
                ?? (ports.Length == 1 ? ports[0] : null);
            _notice.Text = ports.Length switch
            {
                _ when _device is null && _automatic => "返回后继续自动搜索。也可选择串口，点击「手动连接」。",
                0 => "未找到串口。接好通信线后点击「刷新」。",
                _ when _device is null => "选择串口后点击「手动连接」。首次通信时仪器可能自检。",
                _ => ""
            };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _notice.Text = "无法读取串口列表。";
        }
        UpdateStatus();
    }

    private async Task OperateAsync(Func<CancellationToken, Task> action, bool connecting)
    {
        if (_busy)
            return;

        _busy = true;
        _automatic = false;
        _connecting = connecting;
        _connectionFailure = null;
        _notice.Text = connecting ? "正在连接。若仪器正在自检，请等待完成。" : "";
        UpdateStatus();
        try
        {
            await action(_lifetime.Token);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
        }
        catch (UnauthorizedAccessException)
        {
            _connectionFailure = "无法打开串口。请检查其他软件是否正在使用该端口，然后重试。";
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or TimeoutException)
        {
            _connectionFailure = error.Message;
        }
        finally
        {
            _busy = _connecting = false;
            UpdateStatus();
        }
    }

    private async Task ConnectAsync(CancellationToken token)
    {
        if (_ports.SelectedItem is not string port)
            return;

        var previous = _device;
        var needsRecovery = previous is { NeedsRecovery: true };
        if (previous is not null)
        {
            await previous.DisposeAsync();
            if (!needsRecovery && previous.PendingParameterReview is null)
                _device = null;
        }

        var transport = await _serial.OpenAsync(port, token);
        var candidate = new As160Device(port, transport, As160Timeouts.Default, needsRecovery);
        try
        {
            token.ThrowIfCancellationRequested();
            if (previous is not null)
                candidate.CarryOverReview(previous);
            if (!needsRecovery)
            {
                await candidate.InitializeAsync(token);
                await candidate.TryReadTriggerBoardVersionAsync(token);
            }

            token.ThrowIfCancellationRequested();
            _device = candidate;
        }
        catch
        {
            await candidate.DisposeAsync();
            throw;
        }
    }

    private async Task DisconnectAsync()
    {
        if (_device is not { NeedsRecovery: false, PendingParameterReview: null } device)
            return;
        await device.DisposeAsync();
        _device = null;
        RefreshPorts(device.Port);
    }

    private void UpdateStatus()
    {
        var device = _device;
        var canReconnect = device is not null && (device.ConnectionError is not null || device.FreshStatus is null || device.ParameterSavePending ||
            !device.NeedsRecovery && device.QueryVersion is null);
        if (_busy)
            _state.Text = _connecting ? "连接中" : "正在断开";
        else if (device is null)
        {
            _state.Text = "未连接";
            if (_connectionFailure is not null)
                _notice.Text = _connectionFailure;
        }
        else
        {
            var (state, notice) = device switch
            {
                { ConnectionError: not null } => ("连接中断", "请检查仪器供电和通信线，然后重新连接。"),
                { NeedsRecovery: true } => ("待恢复", "请返回序列页，点击「停止并恢复」并等待设备空闲。"),
                { ParameterSavePending: true } => ("保存未确认", "请等待保存应答。长时间无应答时，重新连接后需在设备调试中核对参数。"),
                { QueryVersion: null } => ("连接未完成", "请重新连接以完成仪器版本查询。"),
                { FreshStatus: null } => ("状态已过期", "未收到最新状态，请检查通信线或重新连接。"),
                { FreshStatus.IsFault: true } => ("仪器异常", "请在仪器端排除异常，等待设备恢复空闲。"),
                { FreshStatus.State: As160State.SelfTest } => ("自检中", "请等待仪器自检完成。"),
                { PendingParameterReview: { } review } => ("参数待复核", $"请在设备调试中读取并核对「{review.Parameter.Label}」。"),
                { FreshStatus.State: As160State.Idle } => ("已就绪", "仪器已空闲，可以开始运行。"),
                _ => ("仪器忙", "请等待设备恢复空闲。")
            };
            _state.Text = $"{device.Port} · {state}";
            _notice.Text = _connectionFailure ?? notice;
        }

        _ports.IsEnabled = !_busy && device is null;
        _refresh.IsEnabled = !_busy && device is null;
        _connect.IsEnabled = !_busy && _ports.SelectedItem is string && (device is null || canReconnect);
        _connect.Content = device is null ? "手动连接" : "重新连接";
        _autoButton.Content = _automatic ? "暂停自动连接" : "自动连接";
        _autoButton.IsEnabled = !_busy;
        _autoButton.Visibility = _allowAutomatic && device is null ? Visibility.Visible : Visibility.Collapsed;
        _connect.Visibility = device is null || canReconnect ? Visibility.Visible : Visibility.Collapsed;
        _disconnect.Visibility = device is { NeedsRecovery: false, PendingParameterReview: null } ? Visibility.Visible : Visibility.Collapsed;
        _disconnect.IsEnabled = !_busy;
        _close.Content = _connecting ? "取消" : "返回";
    }
}
