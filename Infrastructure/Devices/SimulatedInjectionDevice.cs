using Autosampler.Application.Devices;

namespace Autosampler.Infrastructure.Devices;

public sealed class SimulatedInjectionDevice : IInjectionDevice
{
    public Task InjectUntilValveSwitchedAsync(InjectionRequest request, CancellationToken token) =>
        Task.Delay(TimeSpan.FromMilliseconds(650), token);
}
