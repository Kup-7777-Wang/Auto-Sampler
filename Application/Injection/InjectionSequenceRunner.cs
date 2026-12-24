using System.Diagnostics;
using Autosampler.Application.Common;
using Autosampler.Application.Devices;
using Autosampler.Domain.Sequences;

namespace Autosampler.Application.Injection;

public sealed record InjectionJob(InjectionRow Row, InjectionRequest Request, int Seconds);

public sealed class InjectionSequenceRunner(IInjectionDevice device)
{
    public async Task RunAsync(IReadOnlyList<InjectionJob> jobs, CancellationToken token)
    {
        foreach (var job in jobs)
        {
            token.ThrowIfCancellationRequested();
            var row = job.Row;
            row.Status = "等待切阀";
            await device.InjectUntilValveSwitchedAsync(job.Request, token);
            token.ThrowIfCancellationRequested();
            var timer = Stopwatch.StartNew();
            row.Status = "采集中";
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var remaining = job.Seconds - timer.Elapsed.TotalSeconds;
                var seconds = (int)Math.Ceiling(Math.Max(0, remaining));
                row.TimeProgress = $"{SequenceInput.Time(seconds)} / {SequenceInput.Time(job.Seconds)}";
                row.Progress = job.Seconds == 0 ? 100 : 100d * (job.Seconds - seconds) / job.Seconds;
                if (remaining <= 0)
                    break;
                var untilNextSecond = remaining - seconds + 1d;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(10, 1000 * untilNextSecond)), token);
            }
            row.Status = "已完成";
        }
    }
}
