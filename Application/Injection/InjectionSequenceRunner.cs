using System.Diagnostics;
using Autosampler.Application.Common;
using Autosampler.Application.Devices;
using Autosampler.Domain.Sequences;

namespace Autosampler.Application.Injection;

public sealed record InjectionJob(InjectionRow Row, InjectionRequest Request, int Seconds);

public sealed class InjectionSequenceRunner(IInjectionDevice device)
{
    public Task RunAsync(IReadOnlyList<InjectionJob> jobs, CancellationToken token) =>
        RunAsync(jobs, token, null);

    internal async Task RunAsync(IReadOnlyList<InjectionJob> jobs, CancellationToken token,
        Action<InjectionRow>? recordAttempt, CancellationToken shutdown = default)
    {
        try
        {
            await RunJobsAsync(jobs, token, recordAttempt);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!shutdown.IsCancellationRequested && device is IInjectionExecutionDevice tracked)
                await tracked.StopAsync(shutdown);
            throw;
        }
    }

    private async Task RunJobsAsync(IReadOnlyList<InjectionJob> jobs, CancellationToken token,
        Action<InjectionRow>? recordAttempt)
    {
        var tracked = device as IInjectionExecutionDevice;
        foreach (var job in jobs)
        {
            token.ThrowIfCancellationRequested();
            var row = job.Row;
            recordAttempt?.Invoke(row);
            if (tracked is not null && job.Request.Method.RequiresPreWash)
            {
                row.Status = "进样前清洗";
                await tracked.InjectUntilValveSwitchedAsync(job.Request, token, () => row.Status = "等待切阀");
            }
            else
            {
                row.Status = "等待切阀";
                await device.InjectUntilValveSwitchedAsync(job.Request, token);
            }
            token.ThrowIfCancellationRequested();

            var startedAt = tracked?.ValveSwitchTimestamp ?? Stopwatch.GetTimestamp();
            var completion = tracked?.WaitForInjectionCompletionAsync(token) ?? Task.CompletedTask;
            row.Status = "采集中";
            try
            {
                await CollectAsync(job, startedAt, completion, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // Let the canceled response reader release the request before sending a stop with a new SN.
                await completion.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }

            row.Status = "已完成";
        }
    }

    private static async Task CollectAsync(InjectionJob job, long startedAt, Task completion, CancellationToken token)
    {
        var row = job.Row;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (completion.IsCompleted)
                await completion;
            var remaining = job.Seconds - Stopwatch.GetElapsedTime(startedAt).TotalSeconds;
            var seconds = (int)Math.Ceiling(Math.Max(0, remaining));
            row.TimeProgress = $"{SequenceInput.Time(seconds)} / {SequenceInput.Time(job.Seconds)}";
            row.Progress = job.Seconds == 0 ? 100 : 100d * (job.Seconds - seconds) / job.Seconds;
            if (remaining <= 0)
                break;
            var untilNextSecond = remaining - seconds + 1d;
            var tick = Task.Delay(TimeSpan.FromMilliseconds(Math.Max(10, 1000 * untilNextSecond)), token);
            if (!completion.IsCompletedSuccessfully && await Task.WhenAny(tick, completion) == completion)
                await completion;
            await tick;
        }
        if (!completion.IsCompleted)
            row.Status = "等待设备完成";
        await completion;
        token.ThrowIfCancellationRequested();
    }
}
