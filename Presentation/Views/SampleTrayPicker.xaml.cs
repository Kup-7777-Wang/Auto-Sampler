using System.Windows;
using Autosampler.Domain.Instruments;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class SampleTrayPicker : Window
{
    public SampleTrayPicker(InstrumentProfile profile, IEnumerable<TrayReference> references, string currentPosition, string context)
    {
        InitializeComponent();
        ContextLabel.Text = context;
        SampleTray.SelectionChanged += (_, _) => Confirm.IsEnabled = SelectedPosition is not null;
        SampleTray.SetLayout(profile, references, currentPosition);
    }

    public string? SelectedPosition => SampleTray.SelectedPosition;

    private void ConfirmSelection(object sender, RoutedEventArgs e)
    {
        if (SelectedPosition is not null)
            DialogResult = true;
    }
}
