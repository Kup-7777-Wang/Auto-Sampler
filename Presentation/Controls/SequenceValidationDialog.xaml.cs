using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Autosampler.Application.Common;

namespace Autosampler.Presentation.Controls;

public partial class SequenceValidationDialog : UserControl
{
    private WorkbenchDialog? _dialog;
    private SequenceValidationIssue? _target;

    private SequenceValidationDialog()
    {
        InitializeComponent();
    }

    internal static SequenceValidationIssue? Show(Window owner, string title, Size workArea,
        IReadOnlyList<SequenceValidationIssue> issues, string? blockingMessage = null)
    {
        var view = new SequenceValidationDialog();
        var groups = issues
            .GroupBy(issue => (issue.FieldKey, issue.Code, issue.Message, issue.Detail))
            .Select(group => new SequenceValidationGroup(group.ToArray()))
            .ToArray();
        view.ErrorGrid.ItemsSource = groups;
        view.Details.Visibility = groups.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (blockingMessage is not null)
        {
            view.Summary.Text = blockingMessage;
        }
        else
        {
            var errorRows = issues.Select(issue => issue.Row).Distinct().Count();
            view.Summary.Inlines.Add(new Run("发现 "));
            view.Summary.Inlines.Add(new Run($"{errorRows} 行") { FontWeight = FontWeights.SemiBold });
            view.Summary.Inlines.Add(new Run("配置错误，请修改后重新启动。"));
        }

        var width = Math.Min(650, Math.Max(1, workArea.Width - 32));
        var height = Math.Min(500, workArea.Height - 8);
        var dialog = new WorkbenchDialog(owner, title, "IconWarning", width, view, minBodyHeight: 0)
        {
            MinWidth = Math.Min(560, width) + 24,
            MaxHeight = height
        };
        view._dialog = dialog;
        dialog.Body.Margin = new Thickness(16, 0, 16, 0);
        dialog.Body.MaxHeight = Math.Max(0, height - 124); // Frame, title bar, and footer.
        dialog.TitleIcon.Stroke = new SolidColorBrush(Color.FromRgb(245, 158, 11));

        var close = dialog.AddAction("关闭", cancel: true);
        var locate = dialog.AddAction("定位错误", WorkbenchDialogTone.Primary);
        locate.Width = 100;
        locate.IsEnabled = groups.Length > 0;
        locate.Click += (_, _) => view.Locate(groups[0]);
        return dialog.ShowWithShade(close) == true ? view._target : null;
    }

    private void LocateClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: SequenceValidationGroup group })
            Locate(group);
    }

    private void LocateDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;

        for (var target = e.OriginalSource as DependencyObject; target is Visual; target = VisualTreeHelper.GetParent(target))
        {
            if (target is ButtonBase || target == ErrorGrid)
                return;
            if (target is DataGridRow { Item: SequenceValidationGroup group })
            {
                e.Handled = true;
                Locate(group);
                return;
            }
        }
    }

    private void Locate(SequenceValidationGroup group)
    {
        if (_target is not null)
            return;
        _target = group.First;
        _dialog!.Accept();
    }
}

internal sealed class SequenceValidationGroup
{
    public SequenceValidationGroup(IReadOnlyList<SequenceValidationIssue> issues)
    {
        Issues = issues;
        var rows = issues.Select(issue => issue.Row.Number).Distinct().Order().ToArray();
        RowRange = FormatRange(rows);
        AffectedRowsDetail = $"共 {rows.Length} 行\n{RowRange}";
    }

    public IReadOnlyList<SequenceValidationIssue> Issues { get; }
    public SequenceValidationIssue First => Issues[0];
    public string RowRange { get; }
    public string AffectedRowsDetail { get; }

    private static string FormatRange(IReadOnlyList<int> rows)
    {
        var ranges = new List<string>();
        for (var start = 0; start < rows.Count;)
        {
            var end = start;
            while (end + 1 < rows.Count && rows[end + 1] == rows[end] + 1)
                end++;
            ranges.Add(end == start ? $"{rows[start]}" : $"{rows[start]}～{rows[end]}");
            start = end + 1;
        }
        return $"第{string.Join("、", ranges)}行";
    }
}
