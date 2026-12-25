using Autosampler.Application.Dilution;

namespace Autosampler.Application.Devices;

internal interface IDilutionDevice
{
    // Completes after the group succeeds and the device has returned to idle.
    Task DiluteAsync(DilutionStep step, CancellationToken token);
    Task StopAsync(CancellationToken token);
}
