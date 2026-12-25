using Autosampler.Domain.Sequences;

namespace Autosampler.Presentation.Controls;

internal readonly record struct TrayProgress(StatusTone Tone, bool IsPartial, string Summary)
{
    public static TrayProgress From(IReadOnlyList<TrayReference> references)
    {
        if (references.Count == 0)
            return new(StatusTone.Idle, false, "");

        // 一个稀释行可能在本瓶出现多次，统计执行结果时每行只计一次。
        var rows = references.Select(r => r.Row).Where(row => row.Enabled).Distinct().ToArray();
        if (rows.Length == 0)
            return new(StatusTone.Skipped, false, "本瓶没有勾选的任务");

        var complete = rows.Count(row => row.Status == "已完成");
        var running = rows.Any(row => SequenceStatusToneConverter.Classify(row.Status) == StatusTone.Running);
        var error = rows.Any(row => SequenceStatusToneConverter.Classify(row.Status) == StatusTone.Error ||
            row is DilutionRow { Configuration.HasIssue: true });
        var tone = running ? StatusTone.Running : error ? StatusTone.Error :
            rows.Any(row => row.Status == "已停止") ? StatusTone.Stopped :
            complete == rows.Length ? StatusTone.Complete : StatusTone.Idle;

        var summary = new List<string>();
        var injections = rows.OfType<InjectionRow>().ToArray();
        if (injections.Length > 0 && references.Count > 1)
        {
            var done = injections.Count(row => row.Status == "已完成");
            var next = injections.FirstOrDefault(row => row.Status is "待处理" or "待进样");
            var active = injections.FirstOrDefault(row => SequenceStatusToneConverter.Classify(row.Status) == StatusTone.Running)
                ?? injections.FirstOrDefault(row => row.Status is "已停止" or "运行异常" or "参数有误");
            summary.Add($"进样已完成 {done}/{injections.Length} 针");
            if (active is not null)
                summary.Add($"进样第 {active.Number} 行 · {active.Status}");
            else if (next is not null)
                summary.Add($"待进样第 {next.Number} 行");
        }
        var dilutions = rows.OfType<DilutionRow>().ToArray();
        if (dilutions.Length == 1)
            summary.Add($"稀释配置 {dilutions[0].Configuration.Status} · 执行 {dilutions[0].Status}");
        else if (dilutions.Length > 1)
            summary.Add($"稀释已完成 {dilutions.Count(row => row.Status == "已完成")}/{dilutions.Length} 行");
        return new(tone, tone == StatusTone.Idle && complete > 0, string.Join(Environment.NewLine, summary));
    }
}
