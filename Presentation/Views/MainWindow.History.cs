using System.IO;
using System.Windows;
using System.Windows.Controls;
using Autosampler.Domain.Sequences;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private string LogDirectory => Path.Combine(MethodDirectory, "RunLogs");
    private string? _runLogPath;
    private string? _logProblem;
    private WorkbenchDialog? _historyWindow;
    private Action? _refreshHistory;

    private void BeginRunLog(bool injection)
    {
        _logProblem = null;
        var mode = UsesSimulation ? "模拟" : "实机";
        var kind = injection ? "进样" : "稀释";
        var sequence = injection ? _injectionPath : _dilutionPath;
        _runLogPath = Path.Combine(LogDirectory, $"{DateTime.Now:yyyyMMdd-HHmmss-fffffff}-{mode}{kind}.txt");
        LogRunEvent(null, $"开始{mode}{kind}", $"{Profile.Id}  {DeviceModeText}  {sequence ?? "未命名序列"}" +
            (injection ? $"  共 {_runJobs.Count} 针  从第 {_runJobs[0].Row.Number} 行开始  AS160 实机固件默认后洗" : ""));
        _refreshHistory?.Invoke();
    }

    private void LogRunEvent(SequenceRow? row, string action, string detail)
    {
        if (_runLogPath is null) return;
        var config = row switch
        {
            InjectionRow { Method: { } m } r when action is "进样前清洗" or "等待切阀" =>
                $"{r.Position}  进样量 {r.Volume} µL  {DescribeMethod(m)}  采集 {r.AcquisitionTime} min  方法 ID {m.Id}",
            InjectionRow r => r.Position,
            DilutionRow r when action == "开始稀释" => $"稀释 {r.Factor} 倍  母液 {r.Source}  中间瓶 {r.Intermediate}  目标瓶 {r.Destination}",
            _ => ""
        };
        var time = DateTimeOffset.Now;
        var stamp = row == null ? time.ToString("yyyy-MM-dd HH:mm:ss.fff zzz") : time.ToString("HH:mm:ss.fff");
        var line = $"{stamp}    {action}    " +
            (row is null ? "" : $"第 {row.Number} 行  {row.Name}  {config}  ") + detail;
        try
        {
            Directory.CreateDirectory(LogDirectory);
            var spacer = action is "进样前清洗" or "等待切阀" or "开始稀释" or "结束" ? Environment.NewLine : "";
            File.AppendAllText(_runLogPath, spacer + line.ReplaceLineEndings(" ").TrimEnd() + Environment.NewLine);
        }
        catch (Exception error) when (IsFileError(error))
        {
            _runLogPath = null;
            _logProblem = $"运行记录写入失败，记录可能不完整。{error.Message}";
        }
    }

    private void EndRunLog()
    {
        LogRunEvent(null, "结束", StatusLine.Text);
        _runLogPath = null;
        _refreshHistory?.Invoke();
    }

    private static TextBox ReadOnlyReport(double screenHeight) => new()
    {
        IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        MaxHeight = Math.Clamp(screenHeight - 290, 125, 510),
        Padding = new Thickness(10), VerticalContentAlignment = VerticalAlignment.Top
    };

    private void ShowRunHistory(object sender, RoutedEventArgs e)
    {
        if (_historyWindow != null) { _historyWindow.Activate(); return; }
        var area = GetCurrentMonitorWorkArea();
        var files = new ComboBox { Margin = new Thickness(0, 0, 0, 10), Height = 34 };
        var viewer = ReadOnlyReport(area.Height);
        viewer.Height = viewer.MaxHeight;
        var body = new StackPanel { Children = { files, viewer } };
        var window = new WorkbenchDialog(this, "运行记录", "IconList", Math.Clamp(area.Width - 60, 340, 825), body);
        void ReadSelection()
        {
            try
            {
                viewer.Text = files.SelectedItem is string name ? File.ReadAllText(Path.Combine(LogDirectory, name))
                    : "暂无运行记录。进样或稀释开始后，记录将保存在 " + LogDirectory;
                viewer.ScrollToHome();
            }
            catch (Exception error) when (IsFileError(error)) { viewer.Text = error.Message; }
        }
        void Refresh()
        {
            try
            {
                var last = files.SelectedItem as string;
                var names = Directory.Exists(LogDirectory) ? Directory.EnumerateFiles(LogDirectory, "*.txt")
                    .Select(Path.GetFileName).OrderDescending(StringComparer.Ordinal).ToArray() : [];
                files.ItemsSource = names;
                files.SelectedItem = last != null && names.Contains(last) ? last : names.FirstOrDefault();
                ReadSelection();
            }
            catch (Exception error) when (IsFileError(error)) { viewer.Text = error.Message; }
        }
        files.SelectionChanged += (_, _) => ReadSelection();
        window.AddAction("刷新记录").Click += (_, _) => Refresh();
        window.AddAction("关闭").Click += (_, _) => window.Close();
        window.Closed += (_, _) => { _historyWindow = null; _refreshHistory = null; };
        _historyWindow = window;
        _refreshHistory = Refresh;
        Refresh();
        window.Show();
    }
}
