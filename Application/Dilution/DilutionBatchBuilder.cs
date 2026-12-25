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
}

public sealed class DilutionBatchBuilder(InstrumentProfile profile)
{
    private readonly DilutionBottleAllocator _bottles = new(profile);
    private readonly DilutionPlanner _planner = new(profile);

    public DilutionBatchPreview Preview(DilutionBatchRequest request, IReadOnlyList<DilutionRow> existing,
        DilutionAllocationSettings settings)
    {
        var level = _bottles.GetLevel(request.Factor, out var factor);
        if (request.Count < 1 || request.Count > profile.Positions.Count || request.FirstNumber < 0 ||
            (long)request.FirstNumber + request.Count - 1 > int.MaxValue)
            return Error("样品数量或起始编号无效");
        if (level is not (DilutionLevel.Single or DilutionLevel.Double))
            return Error($"稀释倍数须为 1–{profile.MaxDilutionFactor:0}");
        if (_planner.CalculateVolumes(factor, "", null, "") is not { } volumes)
            return Error("量化后的体积超出当前仪器配置");

        var occupancy = _bottles.Scan(existing, settings.Protected);
        var reserved = new HashSet<string>(settings.Protected);
        var sourceEnd = request.Descending ? profile.Positions[0] : profile.Positions[^1];
        IEnumerable<string> From(string start) => new BottleRange(start, sourceEnd, request.Descending)
            .Positions(profile).SkipWhile(position => position != profile.ResolvePosition(start));
        var sources = Collect(request.FirstSource, "母液瓶", out var issue);
        if (issue is not null)
            return Error(issue);
        reserved.UnionWith(sources);
        var targets = Collect(request.FirstTarget, "目标瓶", out issue);
        if (issue is not null)
            return Error(issue);

        var drafts = sources.Select((source, index) => new DilutionRow
        {
            Number = existing.Count + index + 1,
            Name = request.Prefix + (request.FirstNumber + index).ToString("D2", CultureInfo.InvariantCulture),
            Source = source,
            Destination = targets[index],
            Factor = SequenceInput.Number(factor)
        }).ToArray();
        var combined = existing.Concat(drafts).ToArray();
        var preview = new DilutionBatchPreview(drafts, volumes.DiluentVolume * request.Count, volumes.Steps.Count, null);
        if (level == DilutionLevel.Double && request.AutoIntermediate)
        {
            if (!settings.Confirmed || !settings.AllocateIntermediate)
                return preview with { Error = "请先在瓶位设置中启用中间瓶自动分配并确认空瓶区域" };
            var allocation = _bottles.Allocate(combined, settings, onlyRows: drafts.ToHashSet());
            if (allocation.Intermediate.Missing > 0)
                return preview with { Error = Shortage("中间瓶", allocation.Intermediate) };
        }

        var plan = _planner.Create(combined, settings.Protected);
        var problem = drafts.FirstOrDefault(row => plan.Rows[row].HasIssue);
        return problem is null ? preview : preview with
        {
            Error = $"第 {problem.Number} 行 · {plan.Rows[problem].Message}"
        };

        string[] Collect(string first, string fieldName, out string? error)
        {
            var candidates = From(first);
            bool IsTaken(string position) => reserved.Contains(position) || occupancy.IsUsed(position);
            if (request.SkipOccupied)
                candidates = candidates.Where(position => !IsTaken(position));
            var values = candidates.Take(request.Count).ToArray();
            var conflict = values.FirstOrDefault(IsTaken);
            error = conflict is not null ? $"{fieldName} {conflict} 已占用" :
                values.Length < request.Count ? Shortage(fieldName, new(request.Count, values.Length)) : null;
            return values;
        }

        DilutionBatchPreview Error(string text) => new([], 0, 0, text);
    }

    public static string Shortage(string label, BottleRequest request) =>
        $"{label}需要 {request.Needed} 个，当前可用 {request.Assigned} 个，缺少 {request.Missing} 个";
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
                case nameof(DilutionRow.Destination): row.Assign(DilutionPosition.Destination, value.Trim()); break;
                case nameof(DilutionRow.Intermediate) when bottles.GetLevel(row.Factor, out _) == DilutionLevel.Double:
                    row.Assign(DilutionPosition.Intermediate, value.Trim());
                    break;
            }
        }
    }

    private static bool? ParseEnabled(string value) => value.Trim().ToLowerInvariant() switch
    {
        "true" or "1" or "√" or "是" or "已勾选" => true,
        "false" or "0" or "×" or "否" or "未勾选" or "" => false,
        _ => null
    };
}
