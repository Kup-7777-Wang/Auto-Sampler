using Autosampler.Application.Common;
using Autosampler.Application.Injection;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Methods;
using Autosampler.Domain.Sequences;

internal static class InjectionBatchChecks
{
    public static Task RunAsync()
    {
        var builder = new InjectionBatchBuilder(InstrumentProfile.Ic160);
        var method = new InjectorMethod(Guid.NewGuid(), "前洗方法", WashMode.BeforeAndAfter, 125.5m, InjectionMode.Partial, null);
        var input = new InjectionBatchRequest("样品", 1, 3, 2, "l-79", false, true, "25", "1.5", method);
        var previous = new InjectionRow { Number = 1, Name = "旧行", Position = "L-80", IsLocked = true };
        InjectionBatchPreview Preview(InjectionBatchRequest request) => builder.Preview(request, [previous],
            new HashSet<string> { "R-1" }, new HashSet<string> { "R-2" });

        var batch = Preview(input);
        Check(batch.CanAdd(false) && batch.MissingFields.Count == 0, "完整批次可直接添加");
        Check(batch.Rows.Select(r => r.Position).SequenceEqual(["L-79", "L-79", "R-3", "R-3", "R-4", "R-4"]),
            "跨盘跳过已有、稀释及保留位，按瓶连续进样");
        Check(batch.Rows.Select(r => r.Number).SequenceEqual(Enumerable.Range(2, 6)), "追加行号");
        Check(batch.Rows[2].Name == "样品02" && batch.Rows[3].Name == "样品02", "样品编号按瓶递增");
        Check(batch.Rows.All(r => r.Method == method && r.Enabled && !r.IsLocked), "方法保留且新行可编辑");
        batch.Rows[0].Name = "编辑";
        Check(batch.Rows[1].Name == "样品01" && previous.Name == "旧行" && previous.IsLocked, "预览及重复行相互独立");
        var issues = new List<SequenceValidationIssue>();
        Check(InjectionValidation.Check(batch.Rows[0], InstrumentProfile.Ic160, issues, true) is
            { Seconds: 90, Request: { Volume: 25, Method.RequiresPreWash: true } }, "预览与运行参数一致");
        var reverse = Preview(input with { FirstPosition = "R-4", Descending = true, Repeats = 1 });
        Check(reverse.Rows.Select(r => r.Position).SequenceEqual(["R-4", "R-3", "L-79"]), "反向取瓶");
        var shared = Preview(input with { SkipOccupied = false });
        Check(!shared.CanAdd(false) && shared.CanAdd(true) && shared.Rows[4].Position == "R-1", "复用进样或稀释位置须确认");
        var draft = Preview(input with { Volume = "", Method = null, Minutes = "" });
        Check(draft.CanAdd(false) && draft.MissingFields.Count == 3, "允许创建未填完的序列");
        Check(InjectionValidation.Check(draft.Rows[0], InstrumentProfile.Ic160, issues, true) == null && issues.Count == 3,
            "未填完的序列不可运行");
        var old = method with { WashVolume = 0 };
        Check(old.FindValidationError() is null && old.PreWashError() is not null, "旧方法允许读取，前洗体积须纠正");
        issues.Clear();
        batch.Rows[0].Method = old;
        Check(InjectionValidation.Check(batch.Rows[0], InstrumentProfile.Ic160, issues, true) == null &&
            issues.Single().FieldKey == nameof(InjectionRow.Method), "前洗体积异常定位方法列");
        foreach (var invalid in new[]
        {
            input with { SkipOccupied = false, FirstPosition = "R-2" }, input with { FirstPosition = "L-81" },
            input with { FirstPosition = "R-80" }, input with { Count = 0 }, input with { Repeats = int.MaxValue },
            input with { FirstNumber = int.MaxValue }, input with { Volume = "0" }, input with { Minutes = "-1" },
            input with { Method = old }
        })
        {
            var result = Preview(invalid);
            Check(!result.CanAdd(true) && result.Rows.Count == 0, "参数无效时不允许部分添加");
        }
        return Task.CompletedTask;
    }

    private static void Check(bool condition, string label)
    {
        if (!condition) throw new InvalidOperationException(label);
    }
}
