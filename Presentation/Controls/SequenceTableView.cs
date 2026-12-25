using System.Windows;
using System.Windows.Controls;
using Autosampler.Domain.Sequences;

namespace Autosampler.Presentation.Controls;

public static class SequenceTableView
{
    public static readonly DependencyProperty ViewedRowProperty = DependencyProperty.RegisterAttached(
        "ViewedRow", typeof(SequenceRow), typeof(SequenceTableView));

    public static SequenceRow? GetViewedRow(DependencyObject element) =>
        (SequenceRow?)element.GetValue(ViewedRowProperty);

    public static void SetViewedRow(DependencyObject element, SequenceRow? value) =>
        element.SetValue(ViewedRowProperty, value);

    public static DataGridCellInfo ViewedCell(DataGrid grid)
    {
        var current = grid.CurrentCell;
        return current.Item is SequenceRow && grid.Items.Contains(current.Item) ? current :
            grid.SelectedCells.LastOrDefault(cell => cell.Item is SequenceRow && grid.Items.Contains(cell.Item));
    }
}
