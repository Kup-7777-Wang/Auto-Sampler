using System.IO;
using Autosampler.Domain.Sequences;

namespace Autosampler.Application.Common;

internal sealed record SampleNameChange(int Number, string? Before, string After)
{
    public bool Added => Before is null;
    public bool Overwrite => !string.IsNullOrEmpty(Before) && Before != After;
    public string Action => Added ? "新增" : Before == After ? "保留" : Overwrite ? "替换" : "填入";
}

// One Excel row corresponds to one sequence row, including unchecked rows and gaps.
internal sealed record SampleNamePaste(IReadOnlyList<SampleNameChange> Rows, bool SkippedHeader, string? Error)
{
    // Excel quotes a cell containing a line break or tab. Never split it across rows or columns.
    public static bool HasEmbeddedSeparator(string text)
    {
        foreach (var line in text.AsSpan().TrimStart('\uFEFF').EnumerateLines())
        {
            var value = line.TrimStart();
            if (value.IsEmpty || value[0] != '"') continue;
            var tab = value.IndexOf('\t');
            if (tab >= 0) value = value[..tab];
            if (value.Count('"') % 2 != 0) return true;
        }
        return false;
    }

    public static SampleNamePaste Prepare(IReadOnlyList<SequenceRow> rows, int start, string text)
    {
        static SampleNamePaste Fail(string message) => new([], false, message);
        if (start < 0 || start > rows.Count)
            return Fail("请先点选「样品名称」列的起始单元格。");
        if (HasEmbeddedSeparator(text))
            return Fail("样品名称中可能有单元格内换行或制表符。请在 Excel 中清除后再粘贴。");
        if (text.Contains('\t'))
            return Fail("请在 Excel 中只复制一列样品名称。");

        using var reader = new StringReader(text.TrimStart('\uFEFF').TrimEnd());
        var changes = new List<SampleNameChange>();
        var header = false;
        while (reader.ReadLine() is { } line)
        {
            var value = line.Trim();
            if (changes.Count == 0 && !header && value == "样品名称" && reader.Peek() >= 0)
            {
                header = true;
                continue;
            }
            if (changes.Count >= 10000)
                return Fail("单次最多粘贴 10000 行样品名称，请分批粘贴。");

            var index = start + changes.Count;
            var row = index < rows.Count ? rows[index] : null;
            if (row is { IsLocked: true })
                return Fail($"第 {index + 1} 行已锁定。请从可编辑的行开始粘贴。");
            changes.Add(new(index + 1, row?.Name, value.Length == 0 ? row?.Name ?? "" : value));
        }
        if (changes.Count == 0) return Fail("请先从 Excel 复制样品名称。");
        if (changes.All(item => item.Before == item.After)) return Fail("样品名称没有变化。");
        return new(changes, header, null);
    }
}
