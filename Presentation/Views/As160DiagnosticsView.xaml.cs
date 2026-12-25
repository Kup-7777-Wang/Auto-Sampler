using System.Globalization;
using System.IO;
using System.Numerics;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Autosampler.Infrastructure.Devices.As160;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class As160DiagnosticsView : UserControl
{
    private readonly As160Device? _device;
    private readonly WorkbenchDialog _dialog;
    private readonly Button _stop;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _commandCancellation;
    private Task? _operation;
    private bool _busy;
    private bool _runningMotion;
    private bool _stopRequested;

    private As160Device? ConnectedDevice => _device is { ConnectionError: null } device ? device : null;
    private As160Parameter? SelectedParameter => (ParameterTree.SelectedItem as TreeViewItem)?.Tag as As160Parameter;
    private TextBlock CommandStatus => _dialog.FooterMessage;

    private As160DiagnosticsView(Window owner, As160Device? device, Size workArea)
    {
        _device = device;
        InitializeComponent();
        Height = Math.Clamp(workArea.Height - 140, 90, 482);
        _dialog = new WorkbenchDialog(owner, "AS160 设备调试", "IconSliders",
            Math.Clamp(workArea.Width - 40, 360, 650), this);
        _dialog.DialogSurface.SetResourceReference(Border.BackgroundProperty, "Page");
        _dialog.Resources["DisabledFill"] = FindResource("HeaderFill");
        _dialog.Resources["DisabledText"] = new SolidColorBrush(Color.FromRgb(93, 112, 131));
        _stop = _dialog.AddAction("停止并恢复", WorkbenchDialogTone.Danger);
        _stop.Click += RequestStop;
        CommandStatus.Visibility = Visibility.Visible;
        if (ConnectedDevice is null)
            CommandStatus.Text = "连接设备后可读取、写入参数或执行手动命令。";
        BuildParameterTree();
        ToolsTabs.Loaded += (_, _) => UpdateControls();
    }

    internal static async Task ShowAsync(Window owner, As160Device? device, Size workArea)
    {
        var view = new As160DiagnosticsView(owner, device, workArea);
        var close = view._dialog.AddAction("关闭", cancel: true);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        timer.Tick += (_, _) => view.UpdateControls();
        timer.Start();
        try
        {
            view._dialog.ShowWithShade(close);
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
    }

    private void BuildParameterTree()
    {
        var categories = As160Parameter.All
            .Where(parameter => parameter.Kind != As160ParameterKind.Version &&
                parameter.Selector is not (0x000F or 0x0010 or 0x0011 or 0x0012))
            .GroupBy(parameter => parameter.Selector switch
            {
                0x0003 or 0x0004 or 0x000A => "基础参数",
                0x0005 or 0x0006 => "单通道参数",
                0x0007 or 0x0008 or 0x0009 => "位置校准",
                _ => "其他参数"
            });

        TreeViewItem? first = null;
        foreach (var category in categories)
        {
            var group = new TreeViewItem { Header = category.Key, IsExpanded = true };
            ParameterTree.Items.Add(group);
            foreach (var parameter in category)
            {
                var item = new TreeViewItem { Header = parameter.Label, Tag = parameter };
                group.Items.Add(item);
                first ??= item;
            }
        }

        UpdateParameterEditor();
        if (first is not null)
            first.IsSelected = true;
    }

    private void ParameterSelectionChanged(object sender, RoutedPropertyChangedEventArgs<object> e) =>
        UpdateParameterEditor();

    private void UpdateParameterEditor()
    {
        var parameter = SelectedParameter;
        ParameterName.Text = parameter?.Label ?? "选择参数";
        ParameterFields.Visibility = parameter is null ? Visibility.Collapsed : Visibility.Visible;
        ReadValue.Text = "—";
        FirstValue.Clear();
        SecondValue.Clear();
        var firstLabel = parameter is { IsCalibration: true } ? "校准参数 1" : "写入值";
        FirstValue.ToolTip = parameter is { IsCalibration: true } ? firstLabel : parameter?.Label;
        AutomationProperties.SetName(FirstValue, firstLabel);
        WriteValueLabel.Text = parameter?.Kind == As160ParameterKind.PositiveVolume ? "写入值 (µL)" : "写入值";
        WriteInputs.Visibility = parameter is { Writable: true } ? Visibility.Visible : Visibility.Collapsed;
        SecondValue.Visibility = parameter is { IsCalibration: true } ? Visibility.Visible : Visibility.Collapsed;
        UpdateControls();
    }

    private async void ReadVersion(object sender, RoutedEventArgs e)
    {
        if (ConnectedDevice is not { } device || _busy || _stopRequested)
            return;

        var instrument = ReferenceEquals(sender, ReadInstrumentVersionButton);
        var label = instrument ? "进样器版本" : "触发板版本";
        await (_operation = ExecuteAsync($"读取{label}", async token =>
        {
            if (instrument)
                await device.ReadInstrumentVersionAsync(token);
            else
                await device.ReadTriggerBoardVersionAsync(token);
            return $"{label}已更新。";
        }));
    }

    private async void ReadParameter(object sender, RoutedEventArgs e)
    {
        if (ConnectedDevice is not { } device || SelectedParameter is not { } parameter || _busy || _stopRequested)
            return;

        await (_operation = ExecuteAsync("读取参数", async token =>
        {
            var value = await device.ReadParameterAsync(parameter, token);
            ShowParameterValue(parameter, value);
            return "读取完成。";
        }));
    }

    private async void WriteParameter(object sender, RoutedEventArgs e)
    {
        if (ConnectedDevice is not { } device || SelectedParameter is not { Writable: true } parameter || _busy || _stopRequested)
            return;

        var first = FirstValue.Text;
        var second = SecondValue.Text;
        string expected;
        try
        {
            expected = parameter.Format(parameter.Encode(first, second));
        }
        catch (ArgumentException error)
        {
            CommandStatus.Text = error.Message;
            return;
        }

        var movement = parameter.IsCalibration ? "，仪器将执行校准移动" : "";
        if (!Confirm("写入参数", $"将「{parameter.Label}」写为 {expected}{movement}。确定继续？"))
            return;

        ReadValue.Text = "—";
        await (_operation = ExecuteAsync("写入并核对", async token =>
        {
            var actual = await device.WriteParameterAsync(parameter, first, second, token);
            ShowParameterValue(parameter, actual);
            return "参数已保存，读回值一致。";
        }, parameter.IsCalibration));
    }

    private void ShowParameterValue(As160Parameter parameter, string value) =>
        ReadValue.Text = parameter.Kind == As160ParameterKind.PositiveVolume ? $"{value} µL" : value;

    private void WashCountKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Up or Key.Down))
            return;
        ChangeWashCount(e.Key == Key.Up ? 1 : -1);
        e.Handled = true;
    }

    private void ChangeWashCountClick(object sender, RoutedEventArgs e)
    {
        ChangeWashCount(ReferenceEquals(sender, WashCountIncrease) ? 1 : -1);
        WashCount.Focus();
    }

    private void ChangeWashCount(int step)
    {
        var next = TryReadWashCount(WashCount.Text, out var count) ? count + step : BigInteger.One;
        if (next > 0 && float.IsFinite((float)next))
            WashCount.Text = next.ToString(CultureInfo.InvariantCulture);
    }

    private static bool TryReadWashCount(string text, out BigInteger count) =>
        BigInteger.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out count) &&
        count > 0 && float.IsFinite((float)count);

    private async void MotionClick(object sender, RoutedEventArgs e)
    {
        if (ConnectedDevice is not { } device || sender is not Button { Tag: string command, Content: string label } ||
            _busy || _stopRequested)
            return;

        if (command == "Clean" && !TryReadWashCount(WashCount.Text, out _))
        {
            CommandStatus.Text = "清洗次数须为大于 0 的整数。";
            WashCount.Focus();
            return;
        }

        if (command == "Trigger" && TriggerMode.SelectedIndex < 0)
        {
            CommandStatus.Text = "请选择触发模式。";
            return;
        }

        Func<CancellationToken, Task> send = command switch
        {
            "Load" => token => device.MoveTrayAsync(false, token),
            "Eject" => token => device.MoveTrayAsync(true, token),
            "SelfTest" => device.SelfTestAsync,
            "Clean" => token => device.CleanAsync(WashCount.Text, WashVolume.Text, channelB: false, token),
            "Draw" => token => device.DrawAsync(DrawVolume.Text, token),
            "Trigger" => token => device.SetTriggerModeAsync(TriggerMode.SelectedIndex == 1, token),
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };

        var target = command == "Trigger" && TriggerMode.SelectedItem is ComboBoxItem selected
            ? $"将触发模式设为「{selected.Content}」" : $"执行「{label}」";
        if (!Confirm("设备操作", $"确定{target}？"))
            return;

        await (_operation = ExecuteAsync(label, async token =>
        {
            await send(token);
            return command == "Trigger" ? "设备已应答触发模式设置。" : $"{label}完成，设备已空闲。";
        }, command != "Trigger"));
    }

    private bool Confirm(string title, string message) =>
        ConfirmationDialog.Show(_dialog, title, message, "IconSliders", "IconWarning",
            new(ConfirmationResult.Cancel, "取消", WorkbenchDialogTone.Normal),
            new(ConfirmationResult.Confirm, "确认", WorkbenchDialogTone.Primary)) == ConfirmationResult.Confirm;

    private async void RequestStop(object sender, RoutedEventArgs e)
    {
        if (ConnectedDevice is not { NeedsRecovery: true } device || _stopRequested || _busy && !_runningMotion)
            return;
        _stopRequested = true;
        var previous = _operation;
        _commandCancellation?.Cancel();
        await (_operation = StopAfterAsync(device, previous));
    }

    private async Task StopAfterAsync(As160Device device, Task? previous)
    {
        try
        {
            if (previous is not null)
                await previous;
            if (!_lifetime.IsCancellationRequested)
            {
                await ExecuteAsync("停止并恢复", async token =>
                {
                    await device.StopAsync(token);
                    return "设备已恢复空闲。";
                });
            }
        }
        finally
        {
            _stopRequested = false;
            UpdateControls();
        }
    }

    private async Task ExecuteAsync(string operation, Func<CancellationToken, Task<string>> action, bool motion = false)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _commandCancellation = cancellation;
        _busy = true;
        _runningMotion = motion;
        CommandStatus.Text = $"正在{operation}…";
        UpdateControls();
        try
        {
            CommandStatus.Text = await action(cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            CommandStatus.Text = "已停止等待设备结果。";
        }
        catch (Exception error) when (error is IOException or InvalidDataException or TimeoutException
            or ArgumentException or InvalidOperationException)
        {
            CommandStatus.Text = error.Message;
        }
        finally
        {
            _commandCancellation = null;
            _busy = _runningMotion = false;
            UpdateControls();
        }
    }

    private void UpdateControls()
    {
        var device = ConnectedDevice;
        var ready = device is not null && device.StartProblem() is null;
        var available = !_busy && !_stopRequested;
        var savePending = device is { ParameterSavePending: true };
        var recoveryNeeded = device is { NeedsRecovery: true };
        var state = device is null ? "连接中断" : _busy ? "命令执行中" :
            recoveryNeeded ? "设备待恢复" : ready ? "设备空闲" : "等待设备空闲";
        var status = _device is null ? "设备未连接" :
            $"{_device.Port}  ·  {state}" + (savePending ? "  ·  等待参数保存结果" : "");
        if (ToolsTabs.IsLoaded && ToolsTabs.Template.FindName("DeviceState", ToolsTabs) is TextBlock deviceState &&
            deviceState.Text != status)
        {
            deviceState.Text = status;
            var dotBrush = _device is null ? "DisabledText" : device is null ? "Danger" :
                _busy ? "StateRunningText" : recoveryNeeded || !ready ? "StateStoppedText" : "Teal";
            if (ToolsTabs.Template.FindName("DeviceDot", ToolsTabs) is Shape dot)
                dot.SetResourceReference(Shape.FillProperty, dotBrush);
        }

        ValveState.Text = device?.FreshStatus?.Sks switch
        {
            0 => "Load",
            1 => "Inject",
            _ => "—"
        };
        InstrumentVersionValue.Text = device?.InstrumentVersion ?? "—";
        TriggerVersionValue.Text = device?.TriggerBoardVersion ?? "—";
        ParameterTree.IsEnabled = available;
        var canRead = available && device is not null;
        ReadInstrumentVersionButton.IsEnabled = ReadTriggerVersionButton.IsEnabled = canRead;
        ReadButton.IsEnabled = canRead && SelectedParameter is not null;
        WriteInputs.IsEnabled = available && ready && !savePending;
        MotionPanel.IsEnabled = available && ready;
        _stop.IsEnabled = !_stopRequested && recoveryNeeded && (!_busy || _runningMotion);

        if (WireLog.IsVisible)
        {
            var text = string.Join(Environment.NewLine, _device?.RecentLog() ?? []);
            if (WireLog.Text != text)
            {
                WireLog.Text = text;
                WireLog.ScrollToEnd();
            }
        }
    }
}
