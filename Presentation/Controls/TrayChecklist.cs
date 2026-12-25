using System.Printing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Sequences;

namespace Autosampler.Presentation.Controls;

internal static class TrayChecklist
{
    public static void Show(Window owner, InstrumentProfile profile, IEnumerable<TrayReference> references)
    {
        var tasks = references.Where(r => r.Row.Enabled &&
            (r.Role != TrayRole.Intermediate || r.Row is DilutionRow { Configuration.CanEditIntermediate: true }))
            .ToArray();
        var invalid = tasks.FirstOrDefault(r => profile.ResolvePosition(r.Position) is null);
        if (invalid is not null)
        {
            MessageBox.Show(owner,
                $"第 {invalid.Row.Number} 行的{TrayReference.RoleText(invalid.Role)}瓶位为空或无效。请先补全已勾选任务的瓶位。",
                "无法生成装瓶清单", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var timestamp = DateTime.Now;
        var preview = new FlowDocumentScrollViewer
        {
            Document = BuildDocument(profile, tasks, timestamp),
            Height = Math.Clamp(owner.ActualHeight - 165, 200, 590),
            IsToolBarVisible = false,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Background = Brushes.White
        };
        var dialog = new WorkbenchDialog(owner, "装瓶清单", "IconTray",
            Math.Clamp(owner.ActualWidth - 80, 440, 800), preview);
        var print = dialog.AddAction("打印…", WorkbenchDialogTone.Primary);
        var close = dialog.AddAction("关闭", cancel: true);
        print.Click += (_, _) =>
        {
            try
            {
                var printer = new PrintDialog();
                if (printer.ShowDialog() != true) return;
                var document = BuildDocument(profile, tasks, timestamp);
                var paginator = ((IDocumentPaginatorSource)document).DocumentPaginator;
                paginator.PageSize = new Size(printer.PrintableAreaWidth, printer.PrintableAreaHeight);
                printer.PrintDocument(paginator, "装瓶核对清单");
            }
            catch (Exception error) when (error is PrintSystemException or InvalidOperationException or
                System.IO.IOException or ArgumentException or System.Runtime.InteropServices.COMException)
            {
                MessageBox.Show(dialog, $"打印失败，请检查打印机设置。\n{error.Message}",
                    "装瓶清单", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
        dialog.ShowWithShade(close);
    }

    internal static FlowDocument BuildDocument(InstrumentProfile profile, IReadOnlyList<TrayReference> tasks,
        DateTime timestamp)
    {
        var byPosition = tasks.ToLookup(r => profile.ResolvePosition(r.Position));
        var document = new FlowDocument
        {
            FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI"),
            FontSize = 13, ColumnWidth = double.PositiveInfinity,
            PagePadding = new Thickness(26), TextAlignment = TextAlignment.Left,
            Foreground = Brushes.Black, Background = Brushes.White
        };
        document.Blocks.Add(new Paragraph(new Run($"{profile.Name}  /  装瓶核对清单"))
        {
            FontSize = 19, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 7)
        });
        document.Blocks.Add(new Paragraph(new Run(
            $"{timestamp:yyyy-MM-dd HH:mm}    已勾选任务涉及 {byPosition.Count} 个瓶位    核对人 __________\n" +
            "从前向后逐排核对，每排从左向右。共用瓶位须确认用途及执行顺序。"))
            { Margin = new Thickness(0, 0, 0, 12) });

        foreach (var tray in profile.Trays)
        {
            var rack = Enumerable.Range(1, tray.Positions)
                .Where(number => byPosition.Contains($"{tray.Label}-{number}")).ToArray();
            if (rack.Length == 0) continue;
            var title = tray.Label switch { "L" => "左盘 L", "R" => "右盘 R", _ => tray.Label };
            document.Blocks.Add(new Paragraph(new Run($"{title}   ·   {rack.Length} 个瓶位"))
            {
                FontWeight = FontWeights.SemiBold, FontSize = 15, KeepWithNext = true,
                Margin = new Thickness(0, 8, 0, 6)
            });
            var table = new Table { CellSpacing = 0 };
            foreach (var weight in new[] { 24, 30, 46 })
                table.Columns.Add(new TableColumn { Width = new GridLength(weight, GridUnitType.Star) });
            var group = new TableRowGroup();
            table.RowGroups.Add(group);
            AddRow(group, "核对 / 瓶位", "序列及用途", "样品名称 / 状态", header: true);
            foreach (var number in rack)
            {
                var position = $"{tray.Label}-{number}";
                var uses = byPosition[position].OrderBy(r => r.Row is InjectionRow).ThenBy(r => r.Row.Number).ToArray();
                var shared = uses.Any(r => r.Row is InjectionRow) && uses.Any(r => r.Row is DilutionRow);
                var location = $"第 {(number - 1) / tray.Columns + 1} 排 第 {(number - 1) % tray.Columns + 1} 列";
                for (var i = 0; i < uses.Length; i++)
                {
                    var reference = uses[i];
                    var label = i == 0 ? $"□ {position}\n{location}" : $"{position}（同瓶）";
                    var role = (shared ? "共用 · " : "") + reference.Detail;
                    AddRow(group, label, role, $"{reference.SampleName}\n{reference.StatusText}");
                }
            }
            document.Blocks.Add(table);
        }
        return document;
    }

    private static void AddRow(TableRowGroup group, string position, string role, string detail, bool header = false)
    {
        var row = new TableRow();
        if (header)
        {
            row.Background = Brushes.WhiteSmoke;
            row.FontWeight = FontWeights.SemiBold;
        }
        foreach (var text in new[] { position, role, detail })
            row.Cells.Add(new TableCell(new Paragraph(new Run(text)) { Margin = new Thickness(0) })
            {
                BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(4, 6, 4, 6)
            });
        group.Rows.Add(row);
    }
}
