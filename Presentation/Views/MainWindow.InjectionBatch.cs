using System.Windows;
using Autosampler.Application.Injection;
using Autosampler.Domain.Sequences;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private void BatchAddInjections(object sender, RoutedEventArgs e)
    {
        if (_running != null || InjectionGrid.IsReadOnly || !SequenceGridEditing.Commit(InjectionGrid)) return;
        if (_dilutionRefreshQueued) RefreshDilution();
        var placeholder = FirstEditableIndex == 0 && Injections.Count == 1 && Injections[0] is
            { Enabled: true, IsLocked: false, Name.Length: 0, Position.Length: 0, Volume.Length: 0,
                AcquisitionTime.Length: 0, Method: null };
        IReadOnlyList<InjectionRow> existing = placeholder ? [] : Injections;
        var selected = SequenceTableView.ViewedCell(InjectionGrid).Item as InjectionRow;
        var positions = _dilutionBottles.Scan(Dilutions, _dilutionSettings.Protected)
            .Uses.Select(u => u.Position).ToHashSet();
        var builder = new InjectionBatchBuilder(Profile);
        var preview = InjectionBatchView.Show(this, GetCurrentMonitorWorkArea(), selected, existing.Count, Profile.Positions[0],
            request => builder.Preview(request, existing, positions, _dilutionSettings.Protected, UsesSimulation));
        if (preview is null || _running != null || InjectionGrid.IsReadOnly) return;

        SaveUndo(true);
        _positionTargets.Remove(InjectionGrid);
        if (placeholder)
        {
            Detach(Injections[0]);
            Injections.Clear();
        }
        foreach (var row in preview.Rows)
        {
            Injections.Add(row);
            Attach(row);
        }
        MarkChanged(true);
        SequenceGridEditing.FocusSampleName(InjectionGrid, preview.Rows[0]);
        var missing = preview.MissingFields.Count == 0 ? "" : $"请补齐{string.Join("、", preview.MissingFields)}。";
        StatusLine.Text = $"已添加 {preview.Rows.Count} 针。{missing}可用 Ctrl+Z 撤销。";
    }
}
