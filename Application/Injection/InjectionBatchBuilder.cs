using System.Globalization;
using Autosampler.Application.Common;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Methods;
using Autosampler.Domain.Sequences;

namespace Autosampler.Application.Injection;

internal sealed record InjectionBatchRequest(string Prefix, int FirstNumber, int Count, int Repeats,
    string FirstPosition, bool Descending, bool SkipOccupied, string Volume, string Minutes, InjectorMethod? Method);

internal sealed record InjectionBatchPreview(IReadOnlyList<InjectionRow> Rows, string? Error = null)
{
    public IReadOnlyList<string> Notices { get; init; } = [];
    public IReadOnlyList<string> MissingFields { get; init; } = [];
    public bool NeedsConfirmation { get; init; }
    public bool CanAdd(bool confirmed) => Error is null && Rows.Count > 0 && (!NeedsConfirmation || confirmed);
}

internal sealed class InjectionBatchBuilder(InstrumentProfile profile)
{
    public InjectionBatchPreview Preview(InjectionBatchRequest input, IReadOnlyList<InjectionRow> existing,
        IReadOnlySet<string> dilutionPositions, IReadOnlySet<string> reserved, bool simulation = false)
    {
        if (input.Count < 1 || input.Count > profile.Positions.Count)
            return new([], $"样品数量须为 1–{profile.Positions.Count} 的整数。");
        if (input.FirstNumber < 0 || (long)input.FirstNumber + input.Count - 1 > int.MaxValue)
            return new([], "请检查起始编号，编号须为非负整数且不能溢出。");
        if (input.Repeats < 1 || (long)input.Repeats * input.Count > 10000)
            return new([], "每瓶进样次数须为正整数，单次批量添加最多 10000 针。");
        if (profile.ResolvePosition(input.FirstPosition) is not { } start)
            return new([], $"起始瓶位无效，请输入盘面瓶号，例如 {profile.Positions[0]}。");

        var template = new InjectionRow
        {
            Position = start, Method = input.Method,
            Volume = input.Volume.Trim(), AcquisitionTime = input.Minutes.Trim()
        };
        // Permit incomplete drafts just like a blank sequence row. Populated values use the run checks.
        var issues = new List<SequenceValidationIssue>();
        InjectionValidation.Check(template, profile, issues, requirePositiveVolume: !simulation);
        if (issues.FirstOrDefault(i => i.Code != SequenceValidationCode.Required) is { } problem)
            return new([], $"{problem.FieldLabel} · {problem.Message}");

        var used = existing.Select(r => profile.ResolvePosition(r.Position)).OfType<string>().ToHashSet();
        var skipped = new List<string>();
        var positions = new List<string>();
        var order = input.Descending ? profile.Positions.Reverse() : profile.Positions;
        foreach (var position in order.SkipWhile(p => p != start))
        {
            if (reserved.Contains(position) ||
                input.SkipOccupied && (used.Contains(position) || dilutionPositions.Contains(position)))
            {
                if (!input.SkipOccupied)
                    return new([], $"{position} 为保留位，请更换起始瓶位或勾选跳过已占用瓶位。");
                skipped.Add(position);
                continue;
            }
            positions.Add(position);
            if (positions.Count == input.Count) break;
        }

        var notes = new List<string>();
        if (skipped.Count > 0) notes.Add($"已跳过占用或保留位 {List(skipped)}。");
        if (positions.Count < input.Count)
            return new([], $"从 {start} 沿当前方向可用 {positions.Count} 瓶，需要 {input.Count} 瓶。请调整起点、方向或数量。")
                { Notices = notes };
        if (positions[0].Split('-')[0] != positions[^1].Split('-')[0])
            notes.Add("瓶位跨越左右盘，请核对装瓶顺序。");
        var reused = positions.Where(used.Contains).ToArray();
        var shared = positions.Where(dilutionPositions.Contains).ToArray();
        if (reused.Length > 0) notes.Add($"进样表已使用 {List(reused)}，请核对样品及剩余液量。");
        if (shared.Length > 0) notes.Add($"稀释表也使用 {List(shared)}，请核对装瓶和执行顺序。");

        var rows = new List<InjectionRow>(input.Count * input.Repeats);
        for (var i = 0; i < positions.Count; i++)
        {
            var name = input.Prefix + (input.FirstNumber + i).ToString("D2", CultureInfo.InvariantCulture);
            for (var repeat = 0; repeat < input.Repeats; repeat++)
            {
                var row = template.CopyConfiguration();
                row.Number = existing.Count + rows.Count + 1;
                row.Position = positions[i];
                row.Name = name;
                rows.Add(row);
            }
        }
        return new(rows)
        {
            Notices = notes, NeedsConfirmation = reused.Length + shared.Length > 0,
            MissingFields = issues.Select(i => i.FieldLabel).ToArray()
        };

        static string List(IReadOnlyList<string> values) => string.Join("、", values.Take(10)) +
            (values.Count > 10 ? $" 等 {values.Count} 处" : "");
    }
}
