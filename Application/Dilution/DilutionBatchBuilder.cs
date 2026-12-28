using System.Globalization;
using Autosampler.Application.Common;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Sequences;

namespace Autosampler.Application.Dilution;

public sealed record DilutionBatchRequest(string Prefix, int FirstNumber, int Count, string FirstSource,
    string FirstTarget, string Factor, bool AutoIntermediate, bool Descending, bool SkipOccupied);

public sealed record DilutionBatchPreview(IReadOnlyList<DilutionRow> Rows, decimal DiluentVolume,
    int StageCount, string? Error)
{
    public bool CanApply => Error is null && Rows.Count != 0;
    public IReadOnlyList<string> Notices { get; init; } = [];
    public IReadOnlyList<string> SharedInjectionPositions { get; init; } = [];
    public bool RequiresIntermediateConfirmation { get; init; }

    public bool CanAdd(bool intermediateConfirmed, bool sharedConfirmed) => CanApply &&
        (!RequiresIntermediateConfirmation || intermediateConfirmed) &&
        (SharedInjectionPositions.Count == 0 || sharedConfirmed);
}

public sealed class DilutionBatchBuilder(InstrumentProfile profile)
{
    private readonly DilutionBottleAllocator _bottles = new(profile);
    private readonly DilutionPlanner _planner = new(profile);

    public DilutionBatchPreview Preview(DilutionBatchRequest request, IReadOnlyList<DilutionRow> existing,
        DilutionAllocationSettings settings)
    {
        var notices = new List<string>();
        var level = _bottles.GetLevel(request.Factor, out var factor);
        if (request.Count < 1 || request.Count > profile.Positions.Count)
            return Error($"样品数量须为 1–{profile.Positions.Count} 的整数。");
        if (request.FirstNumber < 0 || (long)request.FirstNumber + request.Count - 1 > int.MaxValue)
            return Error("起始编号须为非负整数，末尾编号不能超过 2147483647。");
        if (level is not (DilutionLevel.Single or DilutionLevel.Double))
            return Error($"稀释倍数须为 1–{profile.MaxDilutionFactor:0}");
        if (_planner.CalculateVolumes(factor, "", null, "") is not { } volumes)
            return Error("量化后的体积超出当前仪器配置");

        if (profile.ResolvePosition(request.FirstSource) is not { } firstSource)
            return Error($"母液起始位置无效，请输入盘面瓶号，例如 {profile.Positions[0]}。");
        if (profile.ResolvePosition(request.FirstTarget) is not { } firstTarget)
            return Error($"目标瓶起始位置无效，请输入盘面瓶号，例如 {settings.Target.Start}。");
        var occupancy = _bottles.Scan(existing, settings.Protected);
        var reserved = new HashSet<string>(settings.Protected);
        if (request.SkipOccupied)
            reserved.UnionWith(settings.InjectionPositions);
        var sourceEnd = request.Descending ? profile.Positions[0] : profile.Positions[^1];
        var sources = Collect(firstSource, "母液瓶", out var issue);
        if (issue is not null)
            return Error(issue);
        reserved.UnionWith(sources);
        var targets = Collect(firstTarget, "目标瓶", out issue);
        if (issue is not null)
            return Error(issue);
        var shared = sources.Concat(targets).Where(settings.InjectionPositions.Contains).ToArray();
        if (shared.Length > 0)
            notices.Add($"进样表也引用了 {string.Join("、", shared)}。请确认母液来源、目标瓶是否为空及进样顺序。");
        if (settings.Confirmed && settings.AllocateTarget)
        {
            var outside = targets.Except(settings.Target.Positions(profile)).ToArray();
            if (outside.Length > 0)
                notices.Add($"下列位置在已确认的目标瓶区外，添加前请核对空瓶：{string.Join("、", outside)}");
        }

        var drafts = sources.Select((source, index) => new DilutionRow
        {
            Number = existing.Count + index + 1,
            Name = request.Prefix + (request.FirstNumber + index).ToString("D2", CultureInfo.InvariantCulture),
            Source = source,
            Destination = targets[index],
            Factor = SequenceInput.Number(factor)
        }).ToArray();
        var combined = existing.Concat(drafts).ToArray();
        var preview = new DilutionBatchPreview(drafts, volumes.DiluentVolume * request.Count, volumes.Steps.Count, null)
            { Notices = notices, SharedInjectionPositions = shared };
        if (level == DilutionLevel.Double && request.AutoIntermediate)
        {
            // Only assign detached drafts. Consent for this preview never changes the saved bottle settings.
            preview = preview with { RequiresIntermediateConfirmation = !settings.Confirmed || !settings.AllocateIntermediate };
            var allocation = _bottles.Allocate(combined, settings with { Confirmed = true, AllocateIntermediate = true },
                onlyRows: drafts.ToHashSet());
            if (allocation.Intermediate.Missing > 0)
                return preview with { Error = Shortage("中间瓶", allocation.Intermediate, allocation.MissingIntermediateRows) };
        }

        var plan = _planner.Create(combined, settings.Protected);
        var problem = drafts.FirstOrDefault(row => plan.Rows[row].HasIssue);
        return problem is null ? preview : preview with
        {
            Error = $"第 {problem.Number} 行 · {plan.Rows[problem].Message}"
        };

        string[] Collect(string first, string fieldName, out string? error)
        {
            var candidates = new BottleRange(first, sourceEnd, request.Descending).Positions(profile).ToArray();
            bool IsTaken(string position) => reserved.Contains(position) || occupancy.IsUsed(position);
            var values = candidates.Where(pos => !request.SkipOccupied || !IsTaken(pos)).Take(request.Count).ToArray();
            if (request.SkipOccupied)
            {
                var considered = values.Length == request.Count ? candidates.TakeWhile(pos => pos != values[^1]) : candidates;
                var skipped = considered.Where(IsTaken).ToArray();
                if (skipped.Length > 0)
                    notices.Add($"{fieldName}跳过已占用或保留的位置 {string.Join("、", skipped)}");
            }
            if (values.Length > 1 && values[0].Split('-')[0] != values[^1].Split('-')[0])
                notices.Add($"{fieldName}跨盘分配：{values[0]} 至 {values[^1]}");
            var conflict = values.FirstOrDefault(IsTaken);
            error = conflict is not null ? $"{fieldName} {conflict} 已占用" :
                values.Length < request.Count ? Shortage(fieldName, new(request.Count, values.Length),
                    Enumerable.Range(existing.Count + values.Length + 1, request.Count - values.Length).ToArray()) : null;
            return values;
        }

        DilutionBatchPreview Error(string text) => new([], 0, 0, text) { Notices = notices };
    }

    public static string Shortage(string label, BottleRequest request, IReadOnlyList<int>? rows = null) =>
        $"{label}需要 {request.Needed} 个，当前可用 {request.Assigned} 个，缺少 {request.Missing} 个" +
        (rows is { Count: > 0 } ? $"，涉及第 {string.Join("、", rows)} 行" : "");
}

public static class DilutionPaste
{
    public static IReadOnlyList<string[]> Parse(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n')
        .TrimEnd('\n').Split('\n').Select(line => line.Split('\t')).ToArray();

    public static bool IsEditable(string field) => field is nameof(DilutionRow.Name) or nameof(DilutionRow.Enabled) or
        nameof(DilutionRow.Factor) or nameof(DilutionRow.Source) or nameof(DilutionRow.Intermediate) or nameof(DilutionRow.Destination);

    public static string? Validate(IReadOnlyList<string[]> lines, IReadOnlyList<string> columns)
    {
        if (lines.Any(line => line.Length > columns.Count))
            return "粘贴区域超出表格列数";
        if (lines.Any(line => line.Select((value, index) => (value, index))
            .Any(cell => columns[cell.index] == nameof(DilutionRow.Enabled) && ParseEnabled(cell.value) is null)))
            return "勾选列仅接受勾选值，例如 True、False、1、0、√、× 或空白";
        return null;
    }

    public static void Apply(DilutionRow row, IReadOnlyList<string> fields, IReadOnlyList<string> values,
        DilutionBottleAllocator bottles)
    {
        if (IntermediateIssue(row, fields, values, bottles) is { } issue)
            throw new ArgumentException(issue, nameof(values));
        // Factor can change the availability of the intermediate cell in this same paste.
        for (var index = 0; index < values.Count; index++)
            if (fields[index] == nameof(DilutionRow.Factor))
                row.Factor = values[index].Trim();

        for (var index = 0; index < values.Count; index++)
        {
            var value = values[index];
            switch (fields[index])
            {
                case nameof(DilutionRow.Name): row.Name = value; break;
                case nameof(DilutionRow.Enabled): row.Enabled = ParseEnabled(value) == true; break;
                case nameof(DilutionRow.Source): row.Source = value.Trim(); break;
                case nameof(DilutionRow.Destination):
                    PastePosition(DilutionPosition.Destination, row.Destination, value);
                    break;
                case nameof(DilutionRow.Intermediate) when bottles.GetLevel(row.Factor, out _) == DilutionLevel.Double:
                    PastePosition(DilutionPosition.Intermediate, row.Intermediate, value);
                    break;
            }
        }

        // Spreadsheet blanks are placeholders. Repeating a bottle must not change its assignment type.
        void PastePosition(DilutionPosition field, string previous, string text)
        {
            var position = text.Trim();
            if (position.Length != 0 && !position.Equals(previous.Trim(), StringComparison.OrdinalIgnoreCase))
                row.Assign(field, position);
        }
    }

    internal static string? IntermediateIssue(DilutionRow row, IReadOnlyList<string> fields, IReadOnlyList<string> values,
        DilutionBottleAllocator bottles)
    {
        var factor = row.Factor;
        var middle = "";
        for (var i = 0; i < values.Count; i++)
        {
            if (fields[i] == nameof(DilutionRow.Factor)) factor = values[i];
            if (fields[i] == nameof(DilutionRow.Intermediate)) middle = values[i].Trim();
        }
        return middle.Length != 0 && bottles.GetLevel(factor, out _) != DilutionLevel.Double
            ? $"「{middle}」对应中间瓶位，仅二级稀释可填写。请核对列顺序，一级稀释请留空中间瓶位。"
            : null;
    }

    private static bool? ParseEnabled(string value) => value.Trim().ToLowerInvariant() switch
    {
        "true" or "1" or "√" or "是" or "已勾选" => true,
        "false" or "0" or "×" or "否" or "未勾选" or "" => false,
        _ => null
    };
}
