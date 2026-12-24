using Autosampler.Domain.Methods;

namespace Autosampler.Application.Devices;

public sealed record InjectionRequest(string Position, decimal Volume, InjectorMethod Method);

public interface IInjectionDevice
{
    // Completes when the device reports that the injection valve has switched.
    Task InjectUntilValveSwitchedAsync(InjectionRequest request, CancellationToken token);
}
