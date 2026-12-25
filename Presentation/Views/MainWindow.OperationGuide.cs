using System.Windows.Input;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private WorkbenchDialog? _operationGuide;

    private void OpenOperationGuide(object sender, ExecutedRoutedEventArgs e)
    {
        var page = MainTabs.SelectedItem == InjectionTab ? OperationGuideView.Entry.Injection :
            MainTabs.SelectedItem == DilutionTab ? OperationGuideView.Entry.Dilution :
            MainTabs.SelectedItem == TrayOverviewTab ? OperationGuideView.Entry.Tray :
            OperationGuideView.Entry.Method;
        if (_operationGuide is { IsVisible: true } openGuide)
        {
            openGuide.Activate();
            if (openGuide.Body.Content is OperationGuideView view)
                view.OpenPage(page);
            return;
        }

        var guide = OperationGuideView.Create(this, GetCurrentMonitorWorkArea(), page);
        guide.Closed += (_, _) => _operationGuide = null;
        _operationGuide = guide;
        guide.Show();
    }
}
