using Autosampler.Application.Common;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Sequences;

namespace Autosampler.Application.Dilution;

public enum SourceFill { Keep, Ascending, Descending, Shared }

public sealed record BottlePreviewRow(DilutionRow Original, DilutionRow Draft)
{
    public bool SourceChanged => Original.Source != Draft.Source;
    public bool FactorChanged => Original.Factor != Draft.Factor;
    public bool MiddleChanged => Original.Intermediate != Draft.Intermediate;
    public bool TargetChanged => Original.Destination != Draft.Destination;
    public bool Changed => SourceChanged || FactorChanged || MiddleChanged || TargetChanged;
    public string Source => Display(Original.Source, Draft.Source);
    public string Factor => Display(Original.Factor, Draft.Factor);
    public string Intermediate => Display(Original.Intermediate, Draft.Intermediate);
    public string Target => Display(Original.Destination, Draft.Destination);

    private static string Display(string oldValue, string value) => string.IsNullOrWhiteSpace(value) ? "—" :
        string.IsNullOrWhiteSpace(oldValue) || oldValue == value ? value : $"{oldValue} → {value}";
}

public sealed record DilutionAllocationPreview(IReadOnlyList<BottlePreviewRow> Rows, IReadOnlyList<string> Notes,
    string? Error = null)
{
    public bool HasOutputs => Rows.Any(p => p.MiddleChanged || p.TargetChanged);
    public bool CanApply => Error is null && Rows.Any(p => p.Changed);

    // Work only on detached rows. Unselected rows still reserve their positions.
    public static DilutionAllocationPreview Prepare(InstrumentProfile profile, IReadOnlyList<DilutionRow> rows,
        IReadOnlySet<DilutionRow>? selected, DilutionAllocationSettings settings,
        SourceFill mode, string start, string factor, bool reassign = false)
    {
        var bottles = new DilutionBottleAllocator(profile);
        var drafts = rows.Select(r => r.CopyForPreview()).ToArray();
        var scope = rows.Zip(drafts, (r, d) => new BottlePreviewRow(r, d))
            .Where(p => p.Original.Enabled && (selected is null || selected.Contains(p.Original))).ToArray();
        var notes = new List<string>();
        DilutionAllocationPreview Fail(string error) => new([], [], error);
        if (scope.Length == 0) return Fail("当前范围没有勾选的行，请勾选任务或切换处理范围。");

        if (!reassign && !string.IsNullOrWhiteSpace(factor))
        {
            var level = bottles.GetLevel(factor, out var value);
            if (level is not (DilutionLevel.Single or DilutionLevel.Double))
                return Fail($"补填倍数须在 1 到 {profile.MaxDilutionFactor} 之间。留空可仅分配母液。");
            foreach (var item in scope.Where(p => string.IsNullOrWhiteSpace(p.Draft.Factor)))
            {
                if (level == DilutionLevel.Single && !string.IsNullOrWhiteSpace(item.Draft.Intermediate))
                    return Fail($"第 {item.Draft.Number} 行保留了中间瓶。请在表中单独确认该行倍数。");
                item.Draft.Factor = SequenceInput.Number(value);
            }
        }

        if (!reassign && mode != SourceFill.Keep && scope.Any(p => string.IsNullOrWhiteSpace(p.Draft.Source)))
        {
            if (profile.ResolvePosition(start) is not { } first)
                return Fail("请填写实际装有母液的起始瓶号，例如 L-1，或选择「保留原值」。");
            var scan = bottles.Scan(drafts, settings.Protected);
            var excluded = settings.InjectionPositions.Select(profile.ResolvePosition).OfType<string>().ToHashSet();
            if (mode == SourceFill.Shared)
            {
                if (excluded.Contains(first) || settings.Protected.Contains(first) ||
                    scan.Uses.Any(u => u.Position == first && u.Field != DilutionPosition.Source))
                    return Fail($"{first} 已保留、已用于配液或已被进样表引用。请改用其他母液瓶或在表中手动指定。");
                foreach (var item in scope.Where(p => string.IsNullOrWhiteSpace(p.Draft.Source)))
                    item.Draft.Source = first;
                notes.Add($"空白母液位置将共用 {first}，请核对样品和累计用量。");
            }
            else
            {
                var descending = mode == SourceFill.Descending;
                var end = descending ? profile.Positions[0] : profile.Positions[^1];
                var skipped = new List<string>();
                using var candidates = new BottleRange(first, end, descending).Positions(profile).GetEnumerator();
                foreach (var item in scope.Where(p => string.IsNullOrWhiteSpace(p.Draft.Source)))
                {
                    while (true)
                    {
                        if (!candidates.MoveNext())
                            return Fail($"第 {item.Draft.Number} 行起没有可用母液瓶。请更改起始瓶位、方向或缩小选区。");
                        var pos = candidates.Current;
                        if (!scan.IsUsed(pos) && !excluded.Contains(pos))
                        {
                            item.Draft.Source = pos;
                            break;
                        }
                        if (pos != first || profile.ResolvePosition(scope[0].Original.Source) != first)
                            skipped.Add(pos);
                    }
                }
                if (skipped.Count > 0) notes.Add($"母液跳过已用或保留瓶位 {string.Join("、", skipped)}。");
                if (scope.Any(p => p.SourceChanged && p.Draft.Source.Split('-')[0] != first.Split('-')[0]))
                    notes.Add("母液分配跨越左右盘，请核对实际装瓶顺序。");
            }
        }

        // Confirmation is collected by the dialog for the displayed output bottles only.
        var result = bottles.Allocate(drafts, settings with { Confirmed = true }, reassign, scope.Select(p => p.Draft).ToHashSet());
        if (result.Intermediate.Missing > 0)
            notes.Add(DilutionBatchBuilder.Shortage("中间瓶", result.Intermediate, result.MissingIntermediateRows));
        if (result.Target.Missing > 0)
            notes.Add(DilutionBatchBuilder.Shortage("目标瓶", result.Target, result.MissingTargetRows));
        if (reassign && (result.Intermediate.Missing > 0 || result.Target.Missing > 0))
            notes.Add("未能重排的瓶位保留原值。");
        var missing = scope.Count(p => string.IsNullOrWhiteSpace(p.Draft.Factor));
        if (missing > 0) notes.Add($"有 {missing} 行未填倍数，可先补母液。填写倍数后才能分配目标瓶和中间瓶。");
        if (scope.Any(p => string.IsNullOrWhiteSpace(p.Draft.Source)))
            notes.Add("有母液位置留空。可选择递增、递减或共用一瓶。");
        var invalid = scope.Where(p => bottles.GetLevel(p.Draft.Factor, out _) == DilutionLevel.Invalid)
            .Select(p => p.Draft.Number).ToArray();
        if (invalid.Length > 0) notes.Add($"第 {string.Join("、", invalid)} 行倍数无效，请在表中修改。");
        if (scope.Any(p => p.SourceChanged && !string.IsNullOrWhiteSpace(p.Draft.Factor)) && mode == SourceFill.Shared)
        {
            var plan = new DilutionPlanner(profile).Create(drafts, settings.Protected);
            if (plan.Usage.FirstOrDefault(u => u.Position == profile.ResolvePosition(start))?.Issue is { } shortage)
                notes.Add(shortage);
        }
        if (reassign)
        {
            var pinned = scope.Where(p => p.Original.DestinationAssignment == BottleAssignment.Automatic &&
                bottles.IsReferencedTarget(rows, p.Original)).Select(p => p.Original.Destination).ToArray();
            if (pinned.Length > 0) notes.Add($"级联引用的目标瓶保持原位 {string.Join("、", pinned)}。");
        }
        var skippedOutputs = settings.Intermediate.Positions(profile).Where(_ => settings.AllocateIntermediate)
            .Concat(settings.Target.Positions(profile).Where(_ => settings.AllocateTarget))
            .Where(settings.InjectionPositions.Contains).Distinct().ToArray();
        if (skippedOutputs.Length > 0) notes.Add($"进样表已引用，跳过 {string.Join("、", skippedOutputs)}。");
        return new(scope, notes);
    }
}
