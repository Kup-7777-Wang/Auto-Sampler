using System.Diagnostics;
using System.IO;
using System.Security;

namespace Autosampler.Infrastructure.Devices.As160;

// Only one transport is held at a time. The owner takes over the successful connection.
internal sealed class As160Discovery(Func<string[]> portNames, Func<string, IAs160Transport> open,
    As160Timeouts timeouts, TimeSpan listenTime, TimeSpan pollTime, TimeSpan retryTime)
{
    public static As160Discovery ForSerialPorts() => new(
        As160SerialPort.PortNames, port => new As160SerialPort(port), As160Timeouts.Default,
        TimeSpan.FromMilliseconds(1800), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20));

    internal string[] PortNames() => portNames();
    internal Task<IAs160Transport> OpenAsync(string port, CancellationToken token) =>
        Task.Run(() => open(port), token);

    private static bool PortFailure(Exception error) => error is IOException or InvalidOperationException
        or UnauthorizedAccessException or SecurityException or ArgumentException or TimeoutException;

    public async Task<As160Device> FindAsync(string? lastPort, CancellationToken token,
        IProgress<string>? progress = null)
    {
        var attempted = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string[] ports;
            try
            {
                ports = await Task.Run(PortNames, token).ConfigureAwait(false);
            }
            catch (Exception error) when (PortFailure(error))
            {
                progress?.Report("等待读取串口");
                await Task.Delay(pollTime, token).ConfigureAwait(false);
                continue;
            }

            // Try new arrivals immediately. Avoid continually reopening unrelated ports.
            foreach (var removed in attempted.Keys.Except(ports, StringComparer.OrdinalIgnoreCase).ToArray())
                attempted.Remove(removed);
            foreach (var port in ports.Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(p => string.Equals(lastPort, p, StringComparison.OrdinalIgnoreCase))
                .ThenBy(p => p.Length).ThenBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                token.ThrowIfCancellationRequested();
                if (attempted.TryGetValue(port, out var since) && Stopwatch.GetElapsedTime(since) < retryTime)
                    continue;

                progress?.Report($"识别 {port}");
                try
                {
                    var device = await ProbeAsync(port, token).ConfigureAwait(false);
                    if (device is not null)
                        return device;
                }
                catch (Exception error) when (PortFailure(error))
                {
                    Trace.TraceInformation("AS160 跳过 {0}，{1}", port, error.Message);
                }
                attempted[port] = Stopwatch.GetTimestamp();
            }

            progress?.Report(ports.Length == 0 ? "等待串口" : "等待 AS160");
            await Task.Delay(pollTime, token).ConfigureAwait(false);
        }
    }

    private async Task<As160Device?> ProbeAsync(string port, CancellationToken token)
    {
        var transport = await OpenAsync(port, token).ConfigureAwait(false);
        var candidate = new As160Device(port, transport, timeouts);
        var matched = false;
        try
        {
            // The firmware announces its state about once per second even before selecting
            // a control interface. Never transmit to a silent or unrelated device.
            var started = Stopwatch.GetTimestamp();
            while (candidate.FreshStatus is not { } state || !Enum.IsDefined(state.State) ||
                !(state.Sks is 0 or 1 || state.Sks is null && state.IsFault))
            {
                if (candidate.ConnectionError is not null || Stopwatch.GetElapsedTime(started) >= listenTime)
                    return null;
                await Task.Delay(40, token).ConfigureAwait(false);
            }

            token.ThrowIfCancellationRequested();
            // A matching version reply selects the port. First contact can cause firmware
            // initialization. StartProblem continues to gate motion until a fresh Idle report.
            await candidate.QueryVersionAsync(token).ConfigureAwait(false);
            await candidate.TryReadTriggerBoardVersionAsync(token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (candidate.ConnectionError is not null) return null;
            matched = true;
            return candidate;
        }
        finally
        {
            if (!matched)
                await candidate.DisposeAsync().ConfigureAwait(false);
        }
    }
}
