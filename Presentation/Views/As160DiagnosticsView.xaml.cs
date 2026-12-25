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
        _dialog.Closing += DialogClosing;
        CommandStatus.Visibility = Visibility.Visible;
        if (ConnectedDevice is null)
            CommandStatus.Text = "连接设备后可读取、写入参数或执行手动命令。";
        BuildParameterTree();
        ToolsTabs.Loaded += (_, _) => UpdateControls();
    }

    private void DialogClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_stopRequested || _busy)
        {
            e.Cancel = true;
            if (_stopRequested || !_runningMotion || ConnectedDevice is not { NeedsRecovery: true })
            {
                CommandStatus.Text = _stopRequested ? "正在等待设备停止并恢复空闲，请稍候。" : "命令尚未结束，请等待设备应答。";
                return;
            }

            var choice = ConfirmationDialog.Show(_dialog, "设备动作尚未结束",
                "关闭窗口无法停止设备。可继续监视，或请求停止并在此等待仪器空闲。",
                "IconSliders", "IconWarning",
                new(ConfirmationResult.Cancel, "继续监视", WorkbenchDialogTone.Normal),
                new(ConfirmationResult.Confirm, "停止并等待空闲", WorkbenchDialogTone.Danger));
            if (choice == ConfirmationResult.Confirm)
                RequestStop(_stop, new RoutedEventArgs());
            return;
        }

        if (_device is { NeedsRecovery: true })
            e.Cancel = ConfirmationDialog.Show(_dialog, "尚未确认设备空闲",
                "设备可能仍在动作。返回主窗口不会停止设备，请核对仪器状态并执行「停止并恢复」。",
                "IconSliders", "IconWarning",
                new(ConfirmationResult.Cancel, "继续监视", WorkbenchDialogTone.Normal),
                new(ConfirmationResult.Confirm, "返回主窗口", WorkbenchDialogTone.Danger)) != ConfirmationResult.Confirm;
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
                if (first is null || parameter == _device?.PendingParameterReview?.Parameter)
                    first = item;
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
        CalibrationNote.Visibility = SecondValue.Visibility;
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
            if (device.PendingParameterReview is { } review && parameter == review.Parameter)
            {
                if (device.NeedsRecovery || device.FreshStatus is not { State: As160State.Idle })
                    return "请在设备恢复空闲后再读取并核对。";
                var comparison = review.Expected == value ? "与拟写入值一致。" : "与拟写入值不同，请核对是否可按当前值使用。";
                if (ConfirmationDialog.Show(_dialog, "复核设备当前值",
                    $"「{parameter.Label}」\n拟写入值  {WithUnit(parameter, review.Expected)}\n当前读回  {WithUnit(parameter, value)}\n\n{comparison}\n本次核对不改写设备，也不确认断电后保存结果。",
                    "IconSliders", "IconWarning",
                    new(ConfirmationResult.Cancel, "暂不确认", WorkbenchDialogTone.Normal),
                    new(ConfirmationResult.Confirm, "确认使用读回值", WorkbenchDialogTone.Primary)) == ConfirmationResult.Confirm &&
                    device.AcceptReviewedValue(review))
                    return "已核对设备当前值。";
                return "参数尚未确认，请核对设备后重新读取。";
            }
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

        await (_operation = ExecuteAsync("读取写入前的参数", async token =>
        {
            var original = await device.ReadParameterAsync(parameter, token);
            ShowParameterValue(parameter, original);
            var movement = parameter.IsCalibration ? "\n\n仪器将执行校准移动，请确认盘面和进样针周围安全。" : "";
            if (!Confirm("写入参数", $"「{parameter.Label}」\n当前值  {WithUnit(parameter, original)}\n写入值  {WithUnit(parameter, expected)}{movement}\n\n确定写入并核对读回值？"))
                return "已取消写入。";

            CommandStatus.Text = "正在写入并核对读回值…";
            ReadValue.Text = "—";
            _runningMotion = parameter.IsCalibration;
            var actual = await device.WriteParameterAsync(parameter, first, second, token);
            ShowParameterValue(parameter, actual);
            return $"已保存，读回值 {WithUnit(parameter, actual)} 与写入值一致。";
        }));
    }

    private static string WithUnit(As160Parameter parameter, string value) =>
        parameter.Kind == As160ParameterKind.PositiveVolume ? $"{value} µL" : value;

    private void ShowParameterValue(As160Parameter parameter, string value) =>
        ReadValue.Text = WithUnit(parameter, value);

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

        var washCount = WashCount.Text;
        var washVolume = WashVolume.Text;
        var drawVolume = DrawVolume.Text;
        var externalTrigger = TriggerMode.SelectedIndex == 1;
        var target = $"执行「{label}」";
        if (command == "Clean")
        {
            if (!TryReadWashCount(washCount, out var count) || new BigInteger((float)count) != count)
            {
                CommandStatus.Text = "清洗次数须为设备可准确表示的正整数。";
                WashCount.Focus();
                return;
            }
            if (!TryVolume(WashVolume, "单次体积", out var volume))
                return;
            var single = volume.ToString("R", CultureInfo.InvariantCulture);
            var total = ((double)count * double.Parse(single, CultureInfo.InvariantCulture)).ToString("G15", CultureInfo.InvariantCulture);
            target = $"清洗 {count} 次 × {single} µL，合计 {total} µL";
        }
        else if (command == "Draw")
        {
            if (!TryVolume(DrawVolume, "吸液量", out var volume))
                return;
            target = $"吸液 {volume.ToString("R", CultureInfo.InvariantCulture)} µL";
        }
        else if (command == "Trigger")
        {
            if (TriggerMode.SelectedItem is not ComboBoxItem selected)
            {
                CommandStatus.Text = "请选择触发模式。";
                return;
            }
            target = $"将触发模式设为「{selected.Content}」";
        }

        Func<CancellationToken, Task> send = command switch
        {
            "Load" => token => device.MoveTrayAsync(false, token),
            "Eject" => token => device.MoveTrayAsync(true, token),
            "SelfTest" => device.SelfTestAsync,
            "Clean" => token => device.CleanAsync(washCount, washVolume, channelB: false, token),
            "Draw" => token => device.DrawAsync(drawVolume, token),
            "Trigger" => token => device.SetTriggerModeAsync(externalTrigger, token),
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };

        if (!Confirm("设备操作", $"确定{target}？"))
            return;

        await (_operation = ExecuteAsync(label, async token =>
        {
            await send(token);
            return command == "Trigger" ? "设备已应答触发模式设置。" : $"{label}完成，设备已空闲。";
        }, command != "Trigger"));
    }

    private bool TryVolume(TextBox input, string label, out float volume)
    {
        try
        {
            volume = As160Parameter.ParseFloat(input.Text, label, positive: true);
            return true;
        }
        catch (ArgumentException error)
        {
            CommandStatus.Text = error.Message;
            input.Focus();
            input.SelectAll();
            volume = 0;
            return false;
        }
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
        CommandStatus.Text = "已请求停止，正在等待设备恢复空闲…";
        UpdateControls();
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
                    return device.ConnectionError is null && device.FreshStatus is { State: As160State.Idle }
                        ? "设备已恢复空闲。" : "设备状态未知，请检查仪器。";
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
            CommandStatus.Text = _stopRequested ? "正在等待仪器停止并恢复空闲…" : "已停止等待设备结果。";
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
        var review = device?.PendingParameterReview;
        var recoveryNeeded = device is { NeedsRecovery: true };
        var state = device is null ? "连接中断" : _stopRequested ? "停止确认中" : _busy ? "命令执行中" :
            recoveryNeeded ? "设备待恢复" : savePending ? "参数保存未确认" :
            review is not null ? "参数待复核" : ready ? "设备空闲" : "等待设备空闲";
        var status = _device is null ? "设备未连接" : $"{_device.Port}  ·  {state}";
        ReviewNotice.Visibility = available && review is not null ? Visibility.Visible : Visibility.Collapsed;
        if (available && review is not null)
            ReviewNotice.Text = savePending
                ? $"「{review.Parameter.Label}」保存结果未确认，暂停操作。请等待应答，长时间无应答时重新连接并核对参数。"
                : $"请选中「{review.Parameter.Label}」并点击「读取」，核对当前值后方可继续操作。";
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
        var canRead = available && device is not null && !recoveryNeeded && !savePending;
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
