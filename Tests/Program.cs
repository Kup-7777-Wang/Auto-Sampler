using Autosampler.Application.Dilution;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Sequences;
using Autosampler.Infrastructure.Persistence;

var profile = InstrumentProfile.Ic160;
var allocator = new DilutionBottleAllocator(profile);
var planner = new DilutionPlanner(profile);
var batch = new DilutionBatchBuilder(profile);
var defaults = DilutionAllocationSettings.Default(profile);
var confirmed = defaults with { Confirmed = true };
var clear = new HashSet<string>();
var failed = 0;
var passed = 0;

Verify("AS160 布局和体积约束", () =>
{
    Equal(160, profile.Positions.Count);
    Equal("L-80", profile.Positions[79]);
    Equal("R-1", profile.Positions[80]);
    Equal("R-80", profile.Positions[^1]);
    Equal(1000m, profile.FillVolume);
    Equal(.1m, profile.VolumeStep);
});

foreach (var (factor, level) in new (string, DilutionLevel)[]
{
    ("", DilutionLevel.Unset), ("0", DilutionLevel.Invalid), ("-2", DilutionLevel.Invalid),
    ("1", DilutionLevel.Single), ("10", DilutionLevel.Single), ("100", DilutionLevel.Single),
    ("101", DilutionLevel.Double), ("200", DilutionLevel.Double), ("333", DilutionLevel.Double),
    ("500", DilutionLevel.Double), ("1000", DilutionLevel.Double), ("10000", DilutionLevel.Double),
    ("10001", DilutionLevel.Invalid)
})
{
    Verify($"{factor} 倍级数判定", () =>
    {
        var row = Row(1, factor);
        var state = planner.Create([row], clear).Rows[row];
        Equal(level, state.Level);
        Equal(level == DilutionLevel.Double, state.CanEditIntermediate);
        if (level == DilutionLevel.Unset)
            Equal("待配置", state.Status);
        if (level == DilutionLevel.Invalid)
            Equal("配置异常", state.Status);
    });
}

Verify("一级体积和 1 倍边界", () =>
{
    Equal(1000m, planner.CalculateVolumes(1, "L-1", null, "R-1")!.SourceVolume);
    Equal(0m, planner.CalculateVolumes(1, "L-1", null, "R-1")!.DiluentVolume);
    var step = planner.CalculateVolumes(50, "L-1", null, "R-1")!.Steps.Single();
    Equal(20m, step.MotherVolume);
    Equal(980m, step.DiluentVolume);
    Equal(1000m, step.FinalVolume);
});

Verify("二级顺序、稀释液总量和 10000 倍", () =>
{
    var volume = planner.CalculateVolumes(500, "L-1", "L-80", "R-1")!;
    Equal(100m, volume.Steps[0].Factor);
    Equal(5m, volume.Steps[1].Factor);
    Equal("L-80", volume.Steps[1].Source);
    Equal(10m, volume.SourceVolume);
    Equal(1790m, volume.DiluentVolume);
    Equal(500m, volume.ActualFactor);
    Equal(0m, volume.RelativeErrorPercent);
    Equal(10000m, planner.CalculateVolumes(10000, "L-1", "L-80", "R-1")!.ActualFactor);
});

foreach (var factor in new[] { 101m, 333m, 666m, 999m })
    Verify($"{factor} 倍量化后报告实际误差", () =>
    {
        var row = Row(1, factor.ToString(), middle: "L-80");
        var result = planner.Create([row], clear, calculated: true);
        var preview = result.Previews[row];
        True(preview.RelativeErrorPercent > 0);
        Equal(Math.Abs(preview.ActualFactor - factor) / factor * 100m, preview.RelativeErrorPercent);
        True(preview.Steps.All(step => step.MotherVolume % .1m == 0 && step.DiluentVolume % .1m == 0));
        Equal("就绪", result.Rows[row].Status);
    });

Verify("500 → 50 释放、50 → 500 分配、500 → 1000 保留", () =>
{
    var row = Row(1, "500", middle: "L-80");
    row.Factor = "50";
    allocator.ClearUnusedIntermediates([row]);
    Equal("", row.Intermediate);
    True(!allocator.Scan([row], clear).IsUsed("L-80"));
    row.Factor = "500";
    Equal(1, allocator.Allocate([row], confirmed).Intermediate.Assigned);
    Equal("L-80", row.Intermediate);
    Equal(BottleAssignment.Automatic, row.IntermediateAssignment);
    row.Factor = "1000";
    var other = Row(2, "500");
    Equal(0, allocator.Allocate([row, other], confirmed, onlyRows: new HashSet<DilutionRow> { row }).Intermediate.Assigned);
    Equal("L-80", row.Intermediate);
    Equal("", other.Intermediate);
});

Verify("未确认空瓶区域时保持待分配", () =>
{
    var row = Row(1, "500");
    Equal(0, allocator.Allocate([row], defaults).Intermediate.Assigned);
    Equal("", row.Intermediate);
    var plan = planner.Create([row], clear);
    Equal("待分配", plan.Rows[row].Status);
    True(!plan.IsComplete);
});

Verify("扫描后续和未勾选行的所有瓶位，按区间倒序填充", () =>
{
    var first = Row(1, "200");
    var second = Row(2, "200");
    var manual = Row(3, "1000", source: " l-80 ", middle: "L-78", target: "L-79");
    manual.Enabled = false;
    var rows = new[] { first, second, manual };
    var settings = confirmed with { Protected = new HashSet<string> { "L-77" } };
    Equal(2, allocator.Allocate(rows, settings).Intermediate.Assigned);
    Equal("L-76", first.Intermediate);
    Equal("L-75", second.Intermediate);
    Equal("L-78", manual.Intermediate);
    Equal(BottleAssignment.Manual, manual.IntermediateAssignment);
    Equal(0, allocator.Allocate(rows, settings).Intermediate.Assigned);
    Equal("L-76", first.Intermediate);
});

Verify("中间瓶不足保留待分配行，删除后可继续分配", () =>
{
    var rows = Enumerable.Range(1, 5).Select(i => Row(i, "200")).ToList();
    var small = confirmed with { Intermediate = new("L-78", "L-80", true) };
    var allocation = allocator.Allocate(rows, small).Intermediate;
    Equal(new BottleRequest(5, 3), allocation);
    Equal("中间瓶需要 5 个，当前可用 3 个，缺少 2 个", DilutionBatchBuilder.Shortage("中间瓶", allocation));
    Equal("待分配", planner.Create(rows, clear).Rows[rows[^1]].Status);
    True(!planner.Create(rows, clear).IsComplete);
    rows.RemoveAt(0);
    Equal(1, allocator.Allocate(rows, small).Intermediate.Assigned);
    Equal("L-80", rows[2].Intermediate);
});

Verify("手动位置优先，重新分配只移动自动瓶位", () =>
{
    var first = Row(1, "200");
    allocator.Allocate([first], confirmed);
    var manual = Row(2, "500", middle: "L-80");
    allocator.Allocate([first, manual], confirmed, reassign: true);
    Equal("L-79", first.Intermediate);
    Equal("L-80", manual.Intermediate);
});

Verify("共享区间的中间瓶和目标瓶互斥", () =>
{
    var row = Row(1, "500", target: "");
    var settings = confirmed with { AllocateTarget = true, Target = new("L-79", "L-80", true) };
    allocator.Allocate([row], settings);
    Equal("L-80", row.Intermediate);
    Equal("L-79", row.Destination);
    Equal(BottleAssignment.Automatic, row.DestinationAssignment);
});

Verify("重复中间瓶", () => Conflict(Row(1, "500", middle: "L-80"), Row(2, "500", middle: "L-80"), "L-80"));
Verify("重复目标瓶", () => Conflict(Row(1, "50", target: "R-2"), Row(2, "50"), "R-2"));
Verify("同一行母液与目标相同", () => Conflict(Row(1, "50", target: "L-1"), null, "L-1"));
Verify("同一行中间与目标相同", () => Conflict(Row(1, "500", middle: "R-1"), null, "R-1"));
Verify("中间瓶不能被其他行写入或吸取", () =>
{
    var first = Row(1, "200", middle: "L-80");
    Conflict(first, Row(2, "20", target: "L-80"), "L-80");
    Conflict(first, Row(2, "20", source: "L-80"), "L-80");
});
Verify("已用或受保护的瓶位禁止分配成目标和中间瓶", () =>
{
    var row = Row(1, "200", middle: "L-80");
    var protectedPositions = new HashSet<string> { "L-80" };
    var plan = planner.Create([row], protectedPositions);
    True(!plan.IsComplete);
    True(plan.ConflictPositions.Contains("L-80"));
    True(allocator.Scan([row], protectedPositions).ChoiceIssue(row, DilutionPosition.Destination, "L-80") is not null);
});

Verify("允许前序目标作为母液，拒绝前向依赖，重排保护级联", () =>
{
    var first = Row(1, "50");
    first.Assign(DilutionPosition.Destination, "R-1", BottleAssignment.Automatic);
    var second = Row(2, "500", source: "R-1", middle: "L-80");
    True(planner.Create([first, second], clear).IsComplete);
    True(!planner.Create([second, first], clear).IsComplete);
    allocator.Allocate([first, second], confirmed with { AllocateTarget = true }, reassign: true);
    Equal("R-1", first.Destination);
    first.Enabled = false;
    True(!planner.Create([first, second], clear).IsComplete);
    first.Enabled = true;
    first.Factor = "";
    True(!planner.Create([first, second], clear).IsComplete);
});

Verify("母液超限提示行号、用量、可用与缺少量；排除未勾选行", () =>
{
    var rows = Enumerable.Range(1, 3).Select(i => Row(i, "2", source: "L-1")).ToArray();
    var plan = planner.Create(rows, clear);
    var usage = plan.Usage.Single();
    Equal(1500m, usage.Volume);
    Equal(1000m, usage.Capacity);
    Equal(500m, usage.Shortage);
    True(usage.Issue!.Contains("第 1、2、3 行"));
    True(!plan.IsComplete);
    rows[2].Enabled = false;
    plan = planner.Create(rows, clear);
    Equal(1000m, plan.Usage.Single().Volume);
    True(plan.IsComplete);
});

Verify("粘贴先读取倍数再处理瓶位，保持所粘贴中间瓶优先", () =>
{
    var first = Row(1, "50");
    var second = Row(2, "50", source: "L-80");
    var clipboard = DilutionPaste.Parse("500\tL-79\tR-1\r\n500\t\tR-2");
    string[] fields = ["Factor", "Intermediate", "Destination"];
    Equal<string?>(null, DilutionPaste.Validate(clipboard, fields));
    DilutionPaste.Apply(first, fields, clipboard[0], allocator);
    DilutionPaste.Apply(second, fields, clipboard[1], allocator);
    allocator.Allocate([first, second], confirmed);
    Equal("L-79", first.Intermediate);
    Equal("L-78", second.Intermediate);
    True(planner.Create([first, second], clear).IsComplete);
    True(DilutionPaste.Validate(DilutionPaste.Parse("invalid"), ["Enabled"]) is not null);
});

string[] pasteColumns = ["Source", "Factor", "Level", "Intermediate", "Destination", "Configuration"];

Verify("三列粘贴默认写入目标瓶，取消预览不改动原瓶位", () =>
{
    var old = Row(1, "500", middle: "L-80");
    var lines = DilutionPaste.Parse("L-2\t10\tR-8");
    var result = DilutionPastePlan.Prepare([old], 0, lines, pasteColumns, allocator, defaults);
    True(result.Error is null && result.CanChooseLastField);
    Equal("Destination", result.Fields[^1]);
    Equal("R-8", result.Drafts[0].Destination);
    Equal("", result.Drafts[0].Intermediate);
    Equal("L-80", old.Intermediate);
    Equal("R-1", old.Destination);
    Equal("500", old.Factor);
    var invalid = DilutionPastePlan.Prepare([old], 0, lines, pasteColumns, allocator, defaults, lastIsMiddle: true);
    True(invalid.Error?.Contains("仅二级") == true && invalid.Drafts.Count == 0);
});

Verify("二级稀释三列粘贴可指定末列为中间瓶，保留原目标瓶", () =>
{
    var old = Row(1, "50");
    var lines = DilutionPaste.Parse("L-2\t500\tL-77");
    var result = DilutionPastePlan.Prepare([old], 0, lines, pasteColumns, allocator, confirmed, lastIsMiddle: true);
    True(result.Error is null && result.CanChooseLastField);
    Equal("Intermediate", result.Fields[^1]);
    Equal("L-77", result.Drafts[0].Intermediate);
    Equal(BottleAssignment.Manual, result.Drafts[0].IntermediateAssignment);
    Equal("R-1", result.Drafts[0].Destination);
    Equal("", old.Intermediate);
});

Verify("混合级数四列粘贴保留中间空格，任一禁用格有值则整批拒绝", () =>
{
    var valid = DilutionPaste.Parse("L-1\t10\t\tR-1\nL-2\t500\tL-78\tR-2");
    var result = DilutionPastePlan.Prepare([], 0, valid, pasteColumns, allocator, defaults);
    True(result.Error is null && !result.CanChooseLastField);
    Equal("", result.Drafts[0].Intermediate);
    Equal("R-1", result.Drafts[0].Destination);
    Equal("L-78", result.Drafts[1].Intermediate);
    var invalid = DilutionPaste.Parse("L-2\t500\tL-78\tR-2\nL-1\t10\tL-79\tR-1");
    var refused = DilutionPastePlan.Prepare([], 0, invalid, pasteColumns, allocator, defaults);
    True(refused.Error?.Contains("第 2 行") == true && refused.Drafts.Count == 0);
    var ragged = DilutionPaste.Parse("L-1\t10\tR-1\nL-2\t500\tL-78\tR-2");
    True(DilutionPastePlan.Prepare([], 0, ragged, pasteColumns, allocator, defaults).Error is not null);
});

Verify("整行粘贴保留级数和状态的只读映射，手动中间瓶不被重分配", () =>
{
    var lines = DilutionPaste.Parse("L-2\t500\t二级\tL-77\tR-8\t就绪");
    var result = DilutionPastePlan.Prepare([], 0, lines, pasteColumns, allocator, confirmed);
    True(result.Error is null && result.Fields.SequenceEqual(pasteColumns));
    Equal("L-77", result.Drafts[0].Intermediate);
    Equal("R-8", result.Drafts[0].Destination);
});

Verify("不可将瓶号当作只读级数忽略", () =>
{
    var lines = DilutionPaste.Parse("L-2\t500\t二级\tL-77\tR-8\nL-3\t10\tR-3\t\tR-9");
    var result = DilutionPastePlan.Prepare([], 0, lines, pasteColumns, allocator, defaults);
    True(result.Error?.Contains("R-3") == true && result.Drafts.Count == 0);
});

Verify("粘贴预览只给变更行自动分配并避让既有瓶位", () =>
{
    var rows = new[] { Row(1, "500", middle: "L-80"), Row(2, "10"), Row(3, "500") };
    var lines = DilutionPaste.Parse("L-2\t500\tR-8");
    var result = DilutionPastePlan.Prepare(rows, 1, lines, pasteColumns, allocator, confirmed);
    True(result.Error is null);
    Equal("L-79", result.Drafts[0].Intermediate);
    Equal(BottleAssignment.Automatic, result.Drafts[0].IntermediateAssignment);
    Equal("R-8", result.Drafts[0].Destination);
    Equal("", rows[1].Intermediate);
    Equal("", rows[2].Intermediate);
});

Verify("全批用量按勾选任务合并同一母液并单列二级取液", () =>
{
    var excluded = Row(4, "50");
    excluded.Enabled = false;
    var result = planner.Create([Row(1, "10", source: "L-2"), Row(2, "200", middle: "L-80"), Row(3, "3"), excluded],
        clear, calculated: true);
    True(result.IsComplete);
    Equal(3, result.Usage.Count);
    Equal(110m, result.Usage.Single(u => u.Position == "L-2").Volume);
    Equal(500m, result.Usage.Single(u => u.Position == "L-80").Volume);
    Equal(3056.7m, result.Previews.Where(p => p.Key.Enabled).Sum(p => p.Value.DiluentVolume));
});

Verify("批量分配显式提醒跳过已占用位置和超出确认的目标瓶区", () =>
{
    var request = new DilutionBatchRequest("样品", 1, 5, "L-1", "R-1", "10", false, false, true);
    var existing = Row(1, "10", source: "L-70", target: "R-4");
    var result = batch.Preview(request, [existing], confirmed with { AllocateTarget = true, Target = new("R-1", "R-5", false) });
    True(result.CanApply);
    Equal("R-6", result.Rows[^1].Destination);
    True(result.Notices.Any(n => n.Contains("跳过") && n.Contains("R-4")));
    True(result.Notices.Any(n => n.Contains("目标瓶区外") && n.Contains("R-6")));
});

Verify("批量添加先预览，跨盘递增且原序列不被改动", () =>
{
    var existing = Row(1, "20", source: "R-1", target: "R-5");
    var request = new DilutionBatchRequest("样品", 1, 2, "L-80", "R-4", "500", true, false, true);
    var result = batch.Preview(request, [existing], confirmed);
    True(result.CanApply);
    Equal("样品01", result.Rows[0].Name);
    Equal("L-80", result.Rows[0].Source);
    Equal("R-2", result.Rows[1].Source);
    True(result.Notices.Any(n => n.Contains("跨盘")));
    Equal("R-6", result.Rows[1].Destination);
    Equal("L-79", result.Rows[0].Intermediate);
    Equal(3580m, result.DiluentVolume);
    Equal("", existing.Intermediate);
    True(!batch.Preview(request with { SkipOccupied = false }, [existing], confirmed).CanApply);
    True(!batch.Preview(request, [existing], confirmed with { Intermediate = new("L-78", "L-78", true) }).CanApply);
    True(!batch.Preview(request with { Factor = "10001" }, [existing], confirmed).CanApply);
    var manual = batch.Preview(request with { AutoIntermediate = false }, [existing], defaults);
    True(manual.CanApply);
    True(manual.Rows.All(row => row.Intermediate == ""));
});

Verify("修改后重新生成预览和计算状态", () =>
{
    var row = Row(1, "50");
    var old = planner.Create([row], clear, calculated: true);
    Equal("就绪", old.Rows[row].Status);
    row.Factor = "25";
    var fresh = planner.Create([row], clear);
    Equal("待计算", fresh.Rows[row].Status);
    Equal(40m, fresh.Previews[row].SourceVolume);
    Equal(20m, old.Previews[row].SourceVolume);
});

Verify("预览和重复校验不分配瓶位或修改原行", () =>
{
    var waiting = Row(1, "500");
    var assigned = Row(2, "500", middle: "L-80");
    planner.Create([waiting, assigned], clear);
    planner.Create([waiting, assigned], clear, calculated: true);
    Equal("", waiting.Intermediate);
    Equal("L-80", assigned.Intermediate);
    Equal(BottleAssignment.Manual, assigned.IntermediateAssignment);
});

Verify("旧文件可读且合法中间瓶位按手动保留，新文件记录分配来源", () =>
{
    var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.ic-dilution.json");
    const string kind = "dilution-sequence";
    const string old = """
        {"schema":1,"kind":"dilution-sequence","profile":"ic-160","data":[
          {"enabled":true,"name":"old","source":"L-1","factor":"500","intermediate":"L-80","destination":"R-1"},
          {"enabled":true,"name":"single","source":"L-2","factor":"20","intermediate":"L-79","destination":"R-2"}
        ]}
        """;
    try
    {
        File.WriteAllText(path, old);
        var rows = JsonWorkspaceStore.Read<DilutionRow[]>(path, kind, profile.Id);
        allocator.ClearUnusedIntermediates(rows);
        Equal("L-80", rows[0].Intermediate);
        Equal(BottleAssignment.Manual, rows[0].IntermediateAssignment);
        Equal("", rows[1].Intermediate);
        Equal(old, File.ReadAllText(path));
        rows[0].Assign(DilutionPosition.Intermediate, "L-73", BottleAssignment.Automatic);
        JsonWorkspaceStore.Write(path, kind, profile.Id, rows);
        var loaded = JsonWorkspaceStore.Read<DilutionRow[]>(path, kind, profile.Id);
        Equal("L-73", loaded[0].Intermediate);
        Equal(BottleAssignment.Automatic, loaded[0].IntermediateAssignment);
        True(!File.ReadAllText(path).Contains("configuration"));
    }
    finally
    {
        File.Delete(path);
    }
});

Console.WriteLine($"共 {passed + failed} 项，{passed} 项通过，{failed} 项失败。");
return failed == 0 ? 0 : 1;

static DilutionRow Row(int number, string factor, string? source = null, string middle = "", string? target = null) =>
    new() { Number = number, Factor = factor, Source = source ?? $"L-{number}", Intermediate = middle,
        Destination = target ?? $"R-{number}" };

void Conflict(DilutionRow first, DilutionRow? other, string position)
{
    var plan = planner.Create(other is null ? [first] : [first, other], clear);
    True(plan.Rows[first].HasIssue);
    True(!plan.IsComplete);
    True(plan.ConflictPositions.Contains(position));
    if (other is not null)
        True(plan.Rows[other].HasIssue);
}

void Verify(string label, Action run)
{
    try
    {
        run();
        passed++;
        Console.WriteLine($"PASS {label}");
    }
    catch (Exception error)
    {
        failed++;
        Console.Error.WriteLine($"FAIL {label} · {error.Message}");
    }
}

static void True(bool value)
{
    if (!value)
        throw new InvalidOperationException("断言失败");
}

static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"预期 {expected}，实际 {actual}");
}
