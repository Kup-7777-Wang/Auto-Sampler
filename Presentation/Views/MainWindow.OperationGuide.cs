using System.Windows.Input;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private WorkbenchDialog? _operationGuide;

    private void OpenOperationGuide(object sender, ExecutedRoutedEventArgs e)
    {
        if (_operationGuide is { IsVisible: true } openGuide)
        {
            openGuide.Activate();
            return;
        }

        var guide = OperationGuideView.Create(this, GetCurrentMonitorWorkArea());
        guide.Closed += (_, _) => _operationGuide = null;
        _operationGuide = guide;
        guide.Show();
    }
}
