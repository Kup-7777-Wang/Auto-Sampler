using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Autosampler.Application.Common;
using Autosampler.Domain.Sequences;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private static bool IsNameTarget(DataGrid grid) =>
        !grid.HasItems || grid.CurrentCell.Column?.SortMemberPath == nameof(SequenceRow.Name);

    private bool CanPasteHere(DataGrid grid) =>
        _running is null && !grid.IsReadOnly && (grid != DilutionGrid || !_dilutionDispatched) &&
        grid.CurrentCell.Item is not SequenceRow { IsLocked: true } &&
        (IsNameTarget(grid) || (grid == DilutionGrid && grid.CurrentCell.IsValid));

    private void CanPasteSequence(object sender, CanExecuteRoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox)
        {
            e.ContinueRouting = true;
            return;
        }
        e.CanExecute = CanPasteHere((DataGrid)sender);
        e.Handled = true;
    }

    private string? ReadSequenceClipboard()
    {
        try
        {
            var text = Clipboard.GetText();
            if (text.Length > 0) return text;
            StatusLine.Text = "请先从 Excel 复制单元格。";
        }
        catch (ExternalException)
        {
            StatusLine.Text = "暂时无法读取剪贴板，请重试。";
        }
        return null;
    }

    // A TextBox handles Paste before it bubbles up to the table. Intercept lists only.
    private void PreviewEditorPaste(object sender, ExecutedRoutedEventArgs e)
    {
        var grid = (DataGrid)sender;
        if (e.Command != ApplicationCommands.Paste || e.OriginalSource is not TextBox ||
            !IsNameTarget(grid) || !CanPasteHere(grid)) return;
        var text = ReadSequenceClipboard();
        if (text is null) { e.Handled = true; return; }
        if (!text.AsSpan().TrimEnd("\r\n").ContainsAny('\r', '\n', '\t')) return;
        e.Handled = true;
        PasteSequenceText(grid, text);
    }

    private void PasteSequence(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.OriginalSource is TextBox) return;
        e.Handled = true;
        if (ReadSequenceClipboard() is { } text) PasteSequenceText((DataGrid)sender, text);
    }

    private void PasteSequenceText(DataGrid grid, string text)
    {
        if (!CanPasteHere(grid) || !SequenceGridEditing.Commit(grid)) return;
        if (_dilutionRefreshQueued) RefreshDilution();
        if (grid == DilutionGrid && grid.HasItems && (!IsNameTarget(grid) ||
            (text.Contains('\t') && !SampleNamePaste.HasEmbeddedSeparator(text))))
        {
            PasteDilutionCells(text);
            return;
        }

        if (grid == InjectionGrid) PasteNames(grid, Injections, text);
        else PasteNames(grid, Dilutions, text);
    }

    private void PasteNames<T>(DataGrid grid, ObservableCollection<T> rows, string text) where T : SequenceRow, new()
    {
        var injection = grid == InjectionGrid;
        var start = rows.Count == 0 ? 0 : grid.CurrentItem is T current ? rows.IndexOf(current) : -1;
        if (grid.SelectedCells.Count > 1 && grid.SelectedCells.All(c => c.Column == grid.CurrentCell.Column))
        {
            var selected = grid.SelectedCells.Select(c => ((T)c.Item).Number).ToArray();
            start = selected.Min() - 1;
            if (selected.Max() - start != selected.Length)
            {
                StatusLine.Text = "请选择一个起始单元格或连续的样品名称区域。";
                return;
            }
        }

        if (injection && start < FirstEditableIndex) { LockedHint(); return; }
        var plan = SampleNamePaste.Prepare(rows, start, text);
        if (plan.Error is { } issue) { StatusLine.Text = issue; return; }
        if (!ConfirmNamePaste(plan, injection) || !CanPasteHere(grid) ||
            (injection && start < FirstEditableIndex) || rows.Skip(start).Take(plan.Rows.Count).Any(r => r.IsLocked))
            return;

        SaveUndo(injection);
        if (injection) _positionTargets.Remove(grid);
        else ExitDilutionPositionMode();
        foreach (var change in plan.Rows)
        {
            if (change.Added)
            {
                var row = new T { Number = change.Number, Name = change.After };
                rows.Add(row);
                Attach(row);
            }
            else rows[change.Number - 1].Name = change.After;
        }
        MarkChanged(injection);
        if (!injection) RefreshDilution();
        SequenceGridEditing.FocusSampleName(grid, rows[start]);
        StatusLine.Text = $"已更新 {plan.Rows.Count(r => r.Before != r.After)} 行样品名称。可用 Ctrl+Z 撤销。";
    }

    private bool ConfirmNamePaste(SampleNamePaste plan, bool injection)
    {
        var rows = plan.Rows;
        var added = rows.Count(r => r.Added);
        var replaced = rows.Count(r => r.Overwrite);
        var panel = new StackPanel();
        var dialog = ReviewDialog(injection ? "粘贴进样样品名称" : "粘贴稀释样品名称", panel, injection ? "IconList" : "IconFlask");
        panel.Children.Add(ReviewText($"第 {rows[0].Number} 至 {rows[^1].Number} 行，替换 {replaced} 个已有名称，新增 {added} 行。",
            replaced > 0 ? "Warning" : "Navy", true));
        panel.Children.Add(ReviewText((plan.SkippedHeader ? "已跳过「样品名称」表头。" : "") +
            "按行对齐，含未勾选行。空白格保留原名称，其他列不变。", "Muted"));
        panel.Children.Add(new ContentControl
        {
            Content = rows, ContentTemplate = (DataTemplate)FindResource("NamePastePreview"),
            HorizontalContentAlignment = HorizontalAlignment.Stretch
        });
        if (added > 0) panel.Children.Add(ReviewText(injection
            ? "新增行请补齐瓶位、进样量、方法和采集时间。"
            : "新增行可用「自动分配」补齐瓶位和倍数。", "Muted"));
        var cancel = dialog.AddAction("取消", cancel: true);
        var paste = dialog.AddAction("确认粘贴", WorkbenchDialogTone.Primary);
        paste.Click += (_, _) => dialog.Accept();
        return dialog.ShowWithShade(cancel) == true;
    }
}
