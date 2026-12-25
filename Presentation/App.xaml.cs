using System.Windows;
using Autosampler.Domain.Instruments;
using Autosampler.Infrastructure.Devices;
using Autosampler.Presentation.Views;

namespace Autosampler.Presentation;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        MainWindow = e.Args.Contains("--simulate", StringComparer.OrdinalIgnoreCase)
            ? new MainWindow(InstrumentProfile.Ic160, new SimulatedInjectionDevice())
            : new MainWindow();
        MainWindow.Show();
    }
}
