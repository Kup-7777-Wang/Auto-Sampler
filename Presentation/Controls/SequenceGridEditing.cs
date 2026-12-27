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
    public static bool Commit(DataGrid grid)
    {
        var cellCommitted = grid.CommitEdit(DataGridEditingUnit.Cell, true);
        var rowCommitted = grid.CommitEdit(DataGridEditingUnit.Row, true);
        return cellCommitted && rowCommitted;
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

    public static DataGridCell? FindCell(DataGrid grid, DependencyObject? source)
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

    public static bool Insert<T>(DataGrid grid, ObservableCollection<T> rows, int count,
        Func<T?, T> create, Action<T> attach) where T : SequenceRow
    {
        if (!Commit(grid))
            return false;

        var source = SequenceTableView.ViewedCell(grid).Item as T;
        var index = source is null || source.IsLocked ? rows.Count : rows.IndexOf(source) + 1;
        var first = create(source);
        rows.Insert(index, first);
        attach(first);
        for (var offset = 1; offset < count; offset++)
        {
            var row = create(source);
            rows.Insert(index + offset, row);
            attach(row);
        }
        Renumber(rows);
        FocusSampleName(grid, first);
        return true;
    }

    public static void FocusSampleName(DataGrid grid, SequenceRow row)
    {
        var column = grid.Columns.First(item => (item as DataGridBoundColumn)?.Binding is Binding binding
            && binding.Path.Path == nameof(SequenceRow.Name));
        SelectCell(grid, row, column);
    }

    public static void SelectCell(DataGrid grid, SequenceRow row, DataGridColumn column)
    {
        grid.ScrollIntoView(row, column);
        grid.SelectedCells.Clear();
        grid.CurrentCell = new DataGridCellInfo(row, column);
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

    public static bool SupportsSeriesFill(DataGridColumn column) =>
        !column.IsReadOnly && column.SortMemberPath != nameof(InjectionRow.Method);

    public static int Fill<T>(DataGrid grid, IList<T> rows, InstrumentProfile profile, bool series,
        Func<T, PropertyDescriptor, object?, bool>? apply = null,
        Action<T, PropertyDescriptor, object?>? validate = null)
        where T : SequenceRow
    {
        Commit(grid);
        var updates = new List<(T Row, PropertyDescriptor Field, object? Value)>();
        var groups = grid.SelectedCells.Where(cell => cell.Item is T && !cell.Column.IsReadOnly
            && (!series || SupportsSeriesFill(cell.Column)))
            .GroupBy(cell => cell.Column);
        if (apply is not null)
            groups = groups.OrderBy(group => group.Key.DisplayIndex);
        foreach (var group in groups)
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
        // Validate all selected targets before changing any cell.
        if (validate is not null)
            foreach (var (row, field, value) in updates)
                validate(row, field, value);
        var count = 0;
        foreach (var (row, field, value) in updates)
        {
            if (apply is null)
            {
                field.SetValue(row, value);
                count++;
            }
            else if (apply(row, field, value))
                count++;
        }
        return count;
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

    public static int PromptCount(Window owner, DataGrid grid)
    {
        var count = InsertRowsDialog.Prompt(owner);
        if (count == 0)
            grid.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, (Action)(() =>
            {
                if (grid.IsVisible && grid.IsEnabled)
                    grid.Focus();
            }));
        return count;
    }

}
