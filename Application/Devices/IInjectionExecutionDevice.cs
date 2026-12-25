namespace Autosampler.Application.Devices;

// Devices with a separate physical completion stage implement this in addition to the valve notification.
internal interface IInjectionExecutionDevice : IInjectionDevice
{
    long ValveSwitchTimestamp { get; }
    Task WaitForInjectionCompletionAsync(CancellationToken token);
    Task StopAsync(CancellationToken token);
}
