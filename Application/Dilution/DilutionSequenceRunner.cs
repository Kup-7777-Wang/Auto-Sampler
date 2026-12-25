using Autosampler.Application.Devices;
using Autosampler.Domain.Sequences;

namespace Autosampler.Application.Dilution;

internal sealed record DilutionJob(DilutionRow Row, DilutionVolumes Volumes);

internal sealed class DilutionSequenceRunner(IDilutionDevice device)
{
    public static IReadOnlyList<DilutionJob> CreateJobs(IEnumerable<DilutionRow> rows, DilutionPlan plan)
    {
        if (!plan.IsComplete)
            throw new InvalidOperationException("稀释序列的瓶位或用量校验未通过。");

        return rows.Where(row => row.Enabled).Select(row => new DilutionJob(row, plan.Previews[row])).ToArray();
    }

    public async Task RunAsync(IReadOnlyList<DilutionJob> jobs, CancellationToken token,
        Action<DilutionJob, DilutionStep> startStep, CancellationToken shutdown = default,
        Action<DilutionJob, DilutionStep>? confirmStep = null)
    {
        try
        {
            foreach (var job in jobs)
            {
                foreach (var step in job.Volumes.Steps)
                {
                    token.ThrowIfCancellationRequested();
                    startStep(job, step);
                    job.Row.Status = "运行中";
                    await device.DiluteAsync(step, token);
                    confirmStep?.Invoke(job, step);
                    token.ThrowIfCancellationRequested();
                }
                job.Row.Status = "已完成";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            if (!shutdown.IsCancellationRequested)
                await device.StopAsync(shutdown);
            throw;
        }
    }
}
