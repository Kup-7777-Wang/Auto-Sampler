using Autosampler.Domain.Sequences;

namespace Autosampler.Application.Dilution;

internal static class DilutionPreviewRows
{
    public static DilutionRow CopyForPreview(this DilutionRow original)
    {
        var draft = original.CopyConfiguration();
        draft.Number = original.Number;
        draft.IntermediateAssignment = original.IntermediateAssignment;
        draft.DestinationAssignment = original.DestinationAssignment;
        return draft;
    }
}

// Preview on detached rows. Neither column selection nor cancellation may alter the sequence.
public sealed record DilutionPastePlan(IReadOnlyList<string> Fields, IReadOnlyList<DilutionRow> Drafts,
    bool CanChooseLastField, string? Error)
{
    public IReadOnlyList<string> Notices { get; init; } = [];

    public static DilutionPastePlan Prepare(IReadOnlyList<DilutionRow> rows, int start,
        IReadOnlyList<string[]> lines, IReadOnlyList<string> columns, DilutionBottleAllocator bottles,
        DilutionAllocationSettings settings, bool lastIsMiddle = false)
    {
        if (start < 0 || start > rows.Count || lines.Count == 0 || columns.Count == 0)
            return new([], [], false, "请先选择粘贴位置。");
        var width = lines[0].Length;
        if (width == 0 || lines.Any(line => line.Length != width))
            return new([], [], false, "各行的列数不同，请保留空白列，或分开粘贴不同格式的数据。");
        if (width > columns.Count)
            return new([], [], false, "粘贴区域超出表格列数。");

        var visible = columns.Take(width).ToArray();
        var editable = columns.Where(DilutionPaste.IsEditable).ToArray();
        var levelIndex = Array.IndexOf(visible, "Level");
        static bool IsLevel(string value) => value.Trim() is "一级" or "二级" or "异常" or "—";
        var includesLevel = levelIndex >= 0 && lines.Any(line => IsLevel(line[levelIndex]));
        var compact = !includesLevel && DilutionPaste.IsEditable(columns[0]) && width <= editable.Length;
        var fields = compact ? editable[..width] : visible;
        // A three-column lab sheet often omits the intermediate bottle. Keep the mapping explicit.
        var choose = fields[^1] == nameof(DilutionRow.Intermediate) &&
            fields.Contains(nameof(DilutionRow.Factor)) && editable.Contains(nameof(DilutionRow.Destination));
        if (choose && !lastIsMiddle)
            fields[^1] = nameof(DilutionRow.Destination);

        DilutionPastePlan Error(string error) => new(fields, [], choose, error);
        if (!fields.Any(DilutionPaste.IsEditable))
            return Error("请选择可编辑的列进行粘贴。");
        if (DilutionPaste.Validate(lines, fields) is { } error)
            return Error(error);

        var drafts = new List<DilutionRow>(lines.Count);
        var allocateFor = new HashSet<DilutionRow>();
        for (var i = 0; i < lines.Count; i++)
        {
            var index = start + i;
            if (!compact && levelIndex >= 0 && !string.IsNullOrWhiteSpace(lines[i][levelIndex]) &&
                !IsLevel(lines[i][levelIndex]))
                return Error($"第 {index + 1} 行：「{lines[i][levelIndex]}」落在只读的稀释级数列。请核对列顺序。");
            var original = index < rows.Count ? rows[index] : null;
            var draft = original?.CopyForPreview() ?? new DilutionRow();
            draft.Number = index + 1;
            if (DilutionPaste.IntermediateIssue(draft, fields, lines[i], bottles) is { } issue)
                return Error($"第 {draft.Number} 行：{issue}");
            DilutionPaste.Apply(draft, fields, lines[i], bottles);
            if (original is null || original.Source != draft.Source || original.Factor != draft.Factor ||
                original.Intermediate != draft.Intermediate || original.Destination != draft.Destination)
                allocateFor.Add(draft);
            drafts.Add(draft);
        }
        bottles.ClearUnusedIntermediates(drafts);
        var all = rows.Take(start).Concat(drafts).Concat(rows.Skip(start + lines.Count)).ToArray();
        var notices = new List<string>();
        var consumers = all.Select((row, index) => (row, index))
            .ToLookup(item => item.row.Source.Trim(), StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < drafts.Count && start + i < rows.Count; i++)
        {
            var oldTarget = rows[start + i].Destination.Trim();
            if (oldTarget.Length == 0 || oldTarget.Equals(drafts[i].Destination.Trim(), StringComparison.OrdinalIgnoreCase))
                continue;
            if (settings.InjectionPositions.Contains(oldTarget.ToUpperInvariant()))
                return Error($"第 {drafts[i].Number} 行目标瓶 {oldTarget} 仍被进样表引用。请先调整进样表中的瓶位。");
            var dependents = consumers[oldTarget].Where(item => item.index != start + i).Select(item => item.index + 1).ToArray();
            if (dependents.Length > 0)
                return Error($"第 {drafts[i].Number} 行目标瓶 {oldTarget} 仍是第 {string.Join("、", dependents)} 行的母液瓶。请同步调整引用它的母液瓶位。");
        }

        if (settings.Confirmed && allocateFor.Count > 0)
        {
            var result = bottles.Allocate(all, settings, onlyRows: allocateFor);
            if (result.Intermediate.Missing > 0)
                notices.Add(DilutionBatchBuilder.Shortage("中间瓶", result.Intermediate, result.MissingIntermediateRows));
            if (result.Target.Missing > 0)
                notices.Add(DilutionBatchBuilder.Shortage("目标瓶", result.Target, result.MissingTargetRows));
        }
        var shared = bottles.Scan(drafts, settings.Protected).Uses
            .Where(use => settings.InjectionPositions.Contains(use.Position))
            .Select(use => $"第 {use.Row.Number} 行{DilutionOccupancy.FieldName(use.Field)} {use.Position}").ToArray();
        if (shared.Length > 0)
            notices.Add($"进样表也引用了以下瓶位。请确认用途和操作顺序后再粘贴。{string.Join("、", shared)}");
        return new(fields, drafts, choose, null) { Notices = notices };
    }
}
