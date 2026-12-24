using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Autosampler.Application.Common;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Sequences;

namespace Autosampler.Presentation.Controls;

internal static class SequenceGridEditing
{
    public static void Commit(DataGrid grid)
    {
        grid.CommitEdit(DataGridEditingUnit.Cell, true);
        grid.CommitEdit(DataGridEditingUnit.Row, true);
    }

    public static void SelectContextTarget(DataGrid grid, DependencyObject? source)
    {
        var cell = FindCell(grid, source);
        if (cell is null)
        {
            Commit(grid);
            grid.SelectedCells.Clear();
            grid.CurrentCell = new DataGridCellInfo();
            return;
        }

        var target = new DataGridCellInfo(cell);
        if (!grid.SelectedCells.Contains(target))
        {
            Commit(grid);
            grid.SelectedCells.Clear();
            grid.SelectedCells.Add(target);
        }
        grid.CurrentCell = target;
    }

    private static DataGridCell? FindCell(DataGrid grid, DependencyObject? source)
    {
        while (source is not null && source != grid)
        {
            if (source is DataGridCell cell)
                return cell;
            source = source is Visual ? VisualTreeHelper.GetParent(source) : LogicalTreeHelper.GetParent(source);
        }
        return null;
    }

    public static void Renumber<T>(IList<T> rows) where T : SequenceRow
    {
        for (var i = 0; i < rows.Count; i++)
            rows[i].Number = i + 1;
    }

    public static void Insert<T>(DataGrid grid, ObservableCollection<T> rows, int count,
        Action<T> attach) where T : SequenceRow, new()
    {
        Commit(grid);
        var index = grid.CurrentItem is T current ? rows.IndexOf(current) + 1 : rows.Count;
        var first = new T();
        rows.Insert(index, first);
        attach(first);
        for (var i = 1; i < count; i++)
        {
            var row = new T();
            rows.Insert(index + i, row);
            attach(row);
        }
        Renumber(rows);
        var column = grid.Columns.First(item => (item as DataGridBoundColumn)?.Binding is Binding binding
            && binding.Path.Path == nameof(SequenceRow.Name));
        grid.ScrollIntoView(first, column);
        grid.SelectedCells.Clear();
        grid.CurrentCell = new DataGridCellInfo(first, column);
        grid.SelectedCells.Add(grid.CurrentCell);
        grid.Focus();
    }

    public static int Delete<T>(DataGrid grid, IList<T> rows, Action<T> detach) where T : SequenceRow
    {
        Commit(grid);
        var selected = grid.SelectedCells.Select(cell => cell.Item).OfType<T>().Distinct().ToArray();
        foreach (var row in selected)
        {
            detach(row);
            rows.Remove(row);
        }
        Renumber(rows);
        return selected.Length;
    }

    public static int Fill<T>(DataGrid grid, IList<T> rows, InstrumentProfile profile, bool series)
        where T : SequenceRow
    {
        Commit(grid);
        var updates = new List<(T Row, PropertyDescriptor Field, object? Value)>();
        foreach (var group in grid.SelectedCells.Where(cell => cell.Item is T && !cell.Column.IsReadOnly)
                     .GroupBy(cell => cell.Column))
        {
            var column = group.Key;
            var fieldName = column is DataGridBoundColumn bound && bound.Binding is Binding binding
                ? binding.Path.Path : column.SortMemberPath;
            var field = TypeDescriptor.GetProperties(typeof(T))[fieldName];
            var indexes = group.Select(cell => rows.IndexOf((T)cell.Item)).Distinct().Order().ToArray();
            if (field is null || field.IsReadOnly || indexes.Length < 2)
                continue;
            if (indexes[^1] - indexes[0] + 1 != indexes.Length)
                throw new InvalidOperationException("请在同一列选择连续的单元格。");

            var firstValue = field.GetValue(rows[indexes[0]]);
            for (var offset = 1; offset < indexes.Length; offset++)
            {
                var value = series ? Increment(fieldName, firstValue as string, offset, profile) : firstValue;
                updates.Add((rows[indexes[offset]], field, value));
            }
        }
        foreach (var (row, field, value) in updates)
            field.SetValue(row, value);
        return updates.Count;
    }

    private static string Increment(string field, string? value, int offset, InstrumentProfile profile)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException("请先填写序列填充的起始值。");
        if (field is nameof(InjectionRow.Position) or nameof(DilutionRow.Source)
            or nameof(DilutionRow.Intermediate) or nameof(DilutionRow.Destination))
        {
            var start = profile.ResolvePosition(value);
            var index = Array.IndexOf(profile.Positions.ToArray(), start);
            if (index < 0 || index + offset >= profile.Positions.Count)
                throw new InvalidOperationException("序列填充超出可用瓶位。");
            return profile.Positions[index + offset];
        }
        if ((field is nameof(InjectionRow.AcquisitionTime) or nameof(InjectionRow.Volume) or nameof(DilutionRow.Factor)) &&
            SequenceInput.TryNumber(value, out var number))
            return SequenceInput.Number(number + offset);
        if (field == nameof(SequenceRow.Name))
        {
            var match = Regex.Match(value, @"^(.*?)([0-9]+)$");
            if (match.Success && long.TryParse(match.Groups[2].Value, out var suffix))
            {
                var next = checked(suffix + offset).ToString(CultureInfo.InvariantCulture);
                return match.Groups[1].Value + next.PadLeft(match.Groups[2].Length, '0');
            }
        }
        throw new InvalidOperationException("请选择瓶位、数字或以数字结尾的样品名称。");
    }

    public static int PromptCount(Window owner)
    {
        var panel = new StackPanel { Margin = new Thickness(18) };
        var input = new TextBox { Text = "5", Height = 32, Margin = new Thickness(0, 6, 0, 10) };
        var error = new TextBlock { Foreground = System.Windows.Media.Brushes.Firebrick };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var insert = new Button { Content = "插入", IsDefault = true };
        buttons.Children.Add(insert);
        buttons.Children.Add(new Button { Content = "取消", IsCancel = true });
        panel.Children.Add(new Label { Content = "插入行数", Target = input });
        panel.Children.Add(input);
        panel.Children.Add(error);
        panel.Children.Add(buttons);
        var dialog = new Window
        {
            Title = "插入多行", Owner = owner, Content = panel, Width = 285,
            SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, FontFamily = owner.FontFamily
        };
        var count = 0;
        insert.Click += (_, _) =>
        {
            if (int.TryParse(input.Text, out count) && count > 0)
                dialog.DialogResult = true;
            else
                error.Text = "请输入大于 0 的整数。";
        };
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog() == true ? count : 0;
    }
}
