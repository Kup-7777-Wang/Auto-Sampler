using Autosampler.Application.Common;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Sequences;

namespace Autosampler.Application.Dilution;

public sealed record DilutionStep(
    int Stage, string Source, string Destination, decimal Factor,
    decimal MotherVolume, decimal DiluentVolume, decimal FinalVolume)
{
    public decimal ActualFactor => FinalVolume / MotherVolume;
}

public sealed record DilutionVolumes(IReadOnlyList<DilutionStep> Steps, decimal TargetFactor)
{
    public decimal SourceVolume => Steps[0].MotherVolume;
    public decimal DiluentVolume => Steps.Sum(step => step.DiluentVolume);
    public decimal ActualFactor => Steps.Count == 1 ? Steps[0].ActualFactor :
        Steps[0].FinalVolume * Steps[1].FinalVolume / (Steps[0].MotherVolume * Steps[1].MotherVolume);
    public decimal RelativeErrorPercent => Math.Abs(ActualFactor - TargetFactor) / TargetFactor * 100m;
}

public sealed record SourceUsage(string Position, decimal Volume, decimal Capacity, IReadOnlyList<DilutionRow> Rows)
{
    public decimal Shortage => Math.Max(0, Volume - Capacity);
    public string? Issue => Shortage == 0 ? null :
        $"母液瓶 {Position} 可用体积不足，累计需要 {Volume:0.0} µL，当前可用 {Capacity:0.0} µL，缺少 {Shortage:0.0} µL。涉及第 {string.Join("、", Rows.Select(row => row.Number))} 行。";
}

public sealed record DilutionPlan(
    IReadOnlyDictionary<DilutionRow, DilutionConfiguration> Rows,
    IReadOnlyDictionary<DilutionRow, DilutionVolumes> Previews,
    IReadOnlyList<SourceUsage> Usage,
    IReadOnlySet<string> ConflictPositions)
{
    public bool IsComplete => Rows.Keys.Any(row => row.Enabled) &&
        Rows.Where(entry => entry.Key.Enabled).All(entry => !entry.Value.HasIssue && Previews.ContainsKey(entry.Key));
}

public sealed class DilutionPlanner(InstrumentProfile profile)
{
    private readonly DilutionBottleAllocator _bottles = new(profile);

    public DilutionPlan Create(IReadOnlyList<DilutionRow> rows, IReadOnlySet<string> protectedPositions, bool calculated = false)
    {
        var results = new Dictionary<DilutionRow, DilutionConfiguration>();
        var previews = new Dictionary<DilutionRow, DilutionVolumes>();
        var conflicts = new HashSet<string>();
        var occupancy = _bottles.Scan(rows, protectedPositions);
        var destinations = occupancy.Uses.Where(use => use.Field == DilutionPosition.Destination && use.Row.Enabled)
            .ToLookup(use => use.Position, use => use.Row);

        foreach (var row in rows)
        {
            var level = _bottles.GetLevel(row.Factor, out var factor);
            var source = Resolve(DilutionPosition.Source, row.Source, out var sourceIssue);
            var target = Resolve(DilutionPosition.Destination, row.Destination, out var targetIssue);
            string? middleIssue = null;
            var middle = level == DilutionLevel.Double
                ? Resolve(DilutionPosition.Intermediate, row.Intermediate, out middleIssue)
                : null;
            var factorIssue = level == DilutionLevel.Invalid
                ? $"稀释倍数须为 1–{SequenceInput.Number(profile.MaxDilutionFactor)}"
                : null;
            var missingMiddle = level == DilutionLevel.Double && middle is null && middleIssue is null;

            if (row.Enabled && sourceIssue is null && source is not null)
            {
                var dependency = destinations[source].FirstOrDefault(previous =>
                    !ReferenceEquals(row, previous) && results.ContainsKey(previous));
                if (dependency is not null && !previews.ContainsKey(dependency))
                    sourceIssue = $"级联母液 {source} 依赖第 {dependency.Number} 行，前序任务尚未配置完成";
            }

            DilutionVolumes? volumes = null;
            if (factorIssue is null && sourceIssue is null && middleIssue is null && targetIssue is null &&
                level is DilutionLevel.Single or DilutionLevel.Double && source is not null && target is not null && !missingMiddle)
            {
                volumes = CalculateVolumes(factor, source, middle, target);
                if (volumes is null)
                    factorIssue = "量化后的体积超出当前仪器配置";
                else
                    previews[row] = volumes;
            }

            var issues = new[] { factorIssue, sourceIssue, middleIssue, targetIssue }.OfType<string>().Distinct().ToArray();
            var status = issues.Length != 0 ? "配置异常" : !row.Enabled ? "未勾选" :
                missingMiddle ? "待分配" :
                level == DilutionLevel.Unset || source is null || target is null ? "待配置" : !calculated ? "待计算" :
                volumes!.RelativeErrorPercent == 0 ? "就绪" : "精度待确认";
            var message = issues.Length != 0 ? string.Join("；", issues) : status switch
            {
                "待分配" => "请选择中间瓶，或确认空瓶区域后自动分配",
                "待配置" => "请填写稀释倍数、母液位置和目标位置",
                "精度待确认" => "设备允许的相对误差尚未确认",
                _ => null
            };
            results[row] = new(level, status, message, factorIssue, sourceIssue, middleIssue, targetIssue);

            string? Resolve(DilutionPosition field, string value, out string? issue)
            {
                issue = null;
                if (string.IsNullOrWhiteSpace(value))
                    return null;
                var position = profile.ResolvePosition(value);
                issue = position is null
                    ? $"{DilutionOccupancy.FieldName(field)}位 {value} 无效"
                    : occupancy.ChoiceIssue(row, field, position);
                if (issue is not null && position is not null)
                    conflicts.Add(position);
                return position;
            }
        }

        var usage = previews.Where(entry => entry.Key.Enabled)
            .SelectMany(entry => entry.Value.Steps.Select(step => (Row: entry.Key, Step: step)))
            .GroupBy(entry => entry.Step.Source)
            .Select(group => new SourceUsage(group.Key, group.Sum(entry => entry.Step.MotherVolume),
                destinations[group.Key].Any() || previews.Values.Any(plan =>
                    plan.Steps.Count == 2 && plan.Steps[0].Destination == group.Key)
                    ? profile.FillVolume : profile.SourceCapacity,
                group.Select(entry => entry.Row).Distinct().ToArray()))
            .ToDictionary(item => item.Position);
        var orderedUsage = profile.Positions.Where(usage.ContainsKey).Select(position => usage[position]).ToArray();
        foreach (var item in orderedUsage.Where(item => item.Shortage > 0))
        {
            conflicts.Add(item.Position);
            foreach (var row in item.Rows)
            {
                var result = results[row];
                var originalSource = profile.ResolvePosition(row.Source) == item.Position;
                results[row] = result with
                {
                    Status = "配置异常",
                    Message = item.Issue,
                    SourceIssue = originalSource ? item.Issue : result.SourceIssue,
                    IntermediateIssue = originalSource ? result.IntermediateIssue : item.Issue
                };
            }
        }
        return new(results, previews, orderedUsage, conflicts);
    }

    public DilutionVolumes? CalculateVolumes(decimal factor, string source, string? middle, string target)
    {
        if (factor < 1 || factor > profile.MaxDilutionFactor || profile.MaxStageFactor <= 0 ||
            profile.FillVolume <= 0 || profile.VolumeStep <= 0 || profile.SourceCapacity <= 0)
            return null;
        if (factor <= profile.MaxStageFactor)
        {
            var step = MakeStep(1, source, target, factor);
            return step is null ? null : new([step], factor);
        }

        // AS160 keeps the established first stage at 100× and calculates the remainder in stage two.
        var first = MakeStep(1, source, middle ?? "", profile.MaxStageFactor);
        var second = MakeStep(2, middle ?? "", target, factor / profile.MaxStageFactor);
        return first is null || second is null ? null : new([first, second], factor);
    }

    private DilutionStep? MakeStep(int stage, string source, string target, decimal factor)
    {
        if (factor < 1 || factor > profile.MaxStageFactor)
            return null;
        var sample = decimal.Round(profile.FillVolume / factor / profile.VolumeStep,
            MidpointRounding.AwayFromZero) * profile.VolumeStep;
        var diluent = profile.FillVolume - sample;
        if (sample <= 0 || diluent < 0 || diluent % profile.VolumeStep != 0 ||
            profile.FillVolume > profile.MaxStageFactor * sample)
            return null;
        return new(stage, source, target, factor, sample, diluent, profile.FillVolume);
    }
}
