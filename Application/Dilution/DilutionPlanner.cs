using Autosampler.Application.Common;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Sequences;

namespace Autosampler.Application.Dilution;

public sealed record DilutionStep(
    int RowNumber, int Stage, string Source, string Destination,
    decimal Factor, decimal MotherVolume, decimal DiluentVolume);

public sealed record SourceUsage(string Position, decimal Volume, decimal Capacity)
{
    public string Status => Volume > Capacity ? "超出 " + SequenceInput.Number(Volume - Capacity) + " µL" : "正常";
}

public sealed record DilutionPlan(
    IReadOnlyList<DilutionStep> Steps,
    IReadOnlyList<SourceUsage> Usage,
    IReadOnlyDictionary<DilutionRow, string> Statuses);

public sealed class DilutionPlanner(InstrumentProfile profile)
{
    public DilutionPlan Create(IEnumerable<DilutionRow> rows)
    {
        var steps = new List<DilutionStep>();
        var statuses = new Dictionary<DilutionRow, string>();
        var sourcesByRow = new Dictionary<DilutionRow, IReadOnlyList<string>>();
        foreach (var row in rows)
        {
            if (!row.Enabled)
            {
                statuses[row] = "未勾选";
                continue;
            }

            var issue = Validate(row, out var source, out var destination, out var middle, out var factor);
            if (issue is not null)
            {
                statuses[row] = issue;
                continue;
            }

            if (factor > profile.MaxStageFactor)
            {
                steps.Add(CreateStep(row, 1, source, middle, profile.MaxStageFactor));
                steps.Add(CreateStep(row, 2, middle, destination, factor / profile.MaxStageFactor));
                sourcesByRow[row] = [source, middle];
            }
            else
            {
                steps.Add(CreateStep(row, 1, source, destination, factor));
                sourcesByRow[row] = [source];
            }
            statuses[row] = "已计算";
        }

        var totals = steps.GroupBy(step => step.Source)
            .ToDictionary(group => group.Key, group => group.Sum(step => step.MotherVolume));
        var usage = profile.Positions.Where(totals.ContainsKey)
            .Select(position => new SourceUsage(position, totals[position], profile.SourceCapacity))
            .ToArray();
        var overCapacity = usage.Where(item => item.Volume > item.Capacity)
            .Select(item => item.Position).ToHashSet();
        foreach (var (row, sources) in sourcesByRow)
        {
            var exceeded = sources.Where(overCapacity.Contains).ToArray();
            if (exceeded.Length > 0)
                statuses[row] = $"{string.Join("、", exceeded)} 用量超限";
        }

        return new(steps, usage, statuses);
    }

    private string? Validate(DilutionRow row, out string source, out string destination,
        out string middle, out decimal factor)
    {
        source = profile.ResolvePosition(row.Source) ?? "";
        destination = profile.ResolvePosition(row.Destination) ?? "";
        middle = profile.ResolvePosition(row.Intermediate) ?? "";
        if (!SequenceInput.TryNumber(row.Factor, out factor) || factor < 1 || factor > profile.MaxDilutionFactor)
            return $"倍数须为 1–{SequenceInput.Number(profile.MaxDilutionFactor)}";
        if (source.Length == 0 || destination.Length == 0)
            return "母液或目标瓶位无效";
        if (source == destination)
            return "母液与目标瓶位相同";
        if (factor <= profile.MaxStageFactor)
            return null;
        if (middle.Length == 0)
            return "请选择中间瓶位";
        return middle == source || middle == destination ? "中间瓶位须不同" : null;
    }

    private DilutionStep CreateStep(DilutionRow row, int stage, string source, string destination,
        decimal factor)
    {
        var mother = Math.Round(profile.FillVolume / factor / profile.VolumeStep,
            MidpointRounding.AwayFromZero) * profile.VolumeStep;
        return new(row.Number, stage, source, destination, factor, mother, profile.FillVolume - mother);
    }
}
