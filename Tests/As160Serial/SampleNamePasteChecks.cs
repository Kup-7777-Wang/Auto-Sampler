using Autosampler.Application.Common;
using Autosampler.Domain.Sequences;

internal static class SampleNamePasteChecks
{
    public static Task RunAsync()
    {
        static void Check(bool ok, string message)
        {
            if (!ok) throw new InvalidOperationException(message);
        }

        InjectionRow[] injections =
        [
            new() { Number = 1, IsLocked = true, Name = "已完成" },
            new() { Number = 2, Name = "旧名", Position = "L-1", Enabled = false },
            new() { Number = 3, Name = "保留" },
            new() { Number = 4 }
        ];
        var plan = SampleNamePaste.Prepare(injections, 1, "\uFEFF样品名称\r\n 001 \r\n\r\n水样,1\r\n水样,1\r\n\r\n");
        Check(plan.Error is null && plan.SkippedHeader && plan.Rows.Count == 4, "识别表头，去除尾部空行");
        Check(plan.Rows[0] is { Number: 2, Before: "旧名", After: "001", Overwrite: true }, "从选中行开始，保留前导零");
        Check(plan.Rows[1] is { Number: 3, After: "保留", Overwrite: false }, "内部空行保留原名和行号");
        Check(plan.Rows[2] is { Number: 4, After: "水样,1", Added: false, Overwrite: false } &&
            plan.Rows[3] is { Number: 5, After: "水样,1", Added: true }, "允许同名，超出表尾才新增");
        Check(injections[1] is { Name: "旧名", Position: "L-1", Enabled: false }, "预览不改动进样数据");

        DilutionRow[] dilutions = [new() { Number = 1, Name = "标准", Factor = "10", Source = "R-1" }];
        var names = SampleNamePaste.Prepare(dilutions, 0, "样品甲（原液）\n \r样品乙");
        Check(names.Error is null && !names.SkippedHeader && names.Rows.Select(r => r.After)
            .SequenceEqual(["样品甲（原液）", "", "样品乙"]), "混合换行和新增行中的空白对齐");
        Check(dilutions[0] is { Name: "标准", Factor: "10", Source: "R-1" }, "预览不改动稀释数据");
        Check(SampleNamePaste.Prepare([], 0, "单个名称\r\n").Rows.Single() is { Number: 1, Added: true }, "空表粘贴");
        Check(SampleNamePaste.Prepare(dilutions, 0, "标准").Error != null, "不重复写入相同名称");
        Check(!SampleNamePaste.HasEmbeddedSeparator("甲\tL-1\r\n乙\tL-2"), "普通多列仍可走原稀释粘贴");
        foreach (var text in new[] { "", " \r\n ", "甲\t乙", "甲\r\n\"乙\n丙\"", "\"甲\t乙\"", new string('\n', 10000) + "甲" })
        {
            var invalid = SampleNamePaste.Prepare(dilutions, 0, text);
            Check(invalid.Error != null && invalid.Rows.Count == 0, "空数据、多列、单元格内分隔符及超限粘贴须整批拒绝");
        }
        injections[2].IsLocked = true;
        var locked = SampleNamePaste.Prepare(injections, 1, "甲\n乙");
        Check(locked.Error != null && locked.Rows.Count == 0, "遇到锁定行时整批拒绝");
        return Task.CompletedTask;
    }
}
