using System.Windows;
using System.Windows.Controls;
using Autosampler.Application.Dilution;
using Autosampler.Domain.Sequences;
using Autosampler.Presentation.Controls;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    private static TextBlock ReviewText(string message, string color = "TextMain", bool heading = false)
    {
        var block = new TextBlock
        {
            Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = heading ? 23 : 20,
            FontWeight = heading ? FontWeights.SemiBold : FontWeights.Normal,
            FontSize = heading ? 14 : 13, Margin = new Thickness(0, heading ? 7 : 1, 5, 4)
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, color);
        return block;
    }

    private void ShowBatchUsage(StackPanel panel, DilutionPlan plan, bool beforeRun = false)
    {
        panel.Children.Clear();
        void Line(string value, string color = "TextMain", bool heading = false) =>
            panel.Children.Add(ReviewText(value, color, heading));
        var selected = plan.Rows.Keys.Count(row => row.Enabled);
        if (selected == 0)
        {
            Line("请先勾选稀释任务。", "Muted");
            return;
        }
        var shared = SharedBottleNotices();
        if (shared.Length > 0)
        {
            Line("与进样表共用的瓶位", "Warning", true);
            foreach (var notice in shared) Line(notice.Label, "Warning");
            if (beforeRun) Line("请在清单末尾勾选共用瓶位核对项。", "Warning");
        }
        if (!_dilutionCalculated)
        {
            Line("待计算", "Warning", true);
            Line("点击「计算稀释」核对本批用量。更改勾选、倍数或瓶位后请重新计算。", "Muted");
            return;
        }

        var jobs = plan.Previews.Where(p => p.Key.Enabled).OrderBy(p => p.Key.Number).ToArray();
        if (!plan.IsComplete)
            Line($"本批尚未通过校验，仅列出可计算的 {jobs.Length}/{selected} 项，不能据此备液。", "Warning", true);
        if (jobs.Length == 0) return;
        var middle = jobs.Where(p => p.Value.Steps.Count == 2)
            .Select(p => p.Value.Steps[0].Destination).ToHashSet();
        var targets = jobs.Select(p => p.Value.Steps[^1].Destination).ToHashSet();
        var outputs = middle.Concat(targets).ToHashSet();
        Line($"{jobs.Length} 项 · {jobs.Sum(p => p.Value.Steps.Count)} 组 · 稀释液 {jobs.Sum(p => p.Value.DiluentVolume):0.0} µL", "TealHover", true);
        Line($"每组定容 {Profile.FillVolume:0.#} µL。稀释液为理论净用量，不含管路与清洗消耗。", "Muted");
        Line("空瓶准备", "Navy", true);
        Line($"目标瓶 {targets.Count} 只　{string.Join("、", Profile.Positions.Where(targets.Contains))}");
        if (middle.Count > 0)
            Line($"中间瓶 {middle.Count} 只　{string.Join("、", Profile.Positions.Where(middle.Contains))}");

        Line("原始母液", "Navy", true);
        Line($"每瓶可用量按 {Profile.SourceCapacity:0.#} µL 估算，非实测余量。", "Muted");
        void Usage(SourceUsage usage)
        {
            var balance = usage.Shortage > 0 ? $"缺 {usage.Shortage:0.0}" : $"余 {usage.Capacity - usage.Volume:0.0}";
            Line($"{usage.Position}　需 {usage.Volume:0.0} µL，预计{balance} µL · 第 {string.Join("、", usage.Rows.Select(r => r.Number))} 行",
                usage.Shortage > 0 ? "Warning" : "TextMain");
        }
        foreach (var usage in plan.Usage.Where(u => !outputs.Contains(u.Position))) Usage(usage);
        if (plan.Usage.Any(u => outputs.Contains(u.Position)))
        {
            Line("中间瓶与级联取液", "Navy", true);
            foreach (var usage in plan.Usage.Where(u => outputs.Contains(u.Position))) Usage(usage);
        }
        Line("逐行核对", "Navy", true);
        Line("偏差只反映体积取整，不代表实测准确度。", "Muted");
        foreach (var (row, volume) in jobs)
        {
            var path = string.Join(" → ", volume.Steps.Select(s => s.Source).Append(volume.Steps[^1].Destination));
            Line($"第 {row.Number} 行 · {row.Name}　{path}");
            Line($"设定 {volume.TargetFactor:0.######} 倍 · 理论 {volume.ActualFactor:0.######} 倍 · 相对偏差 {volume.RelativeErrorPercent:0.####}%", "Muted");
        }
    }

    private WorkbenchDialog ReviewDialog(string title, StackPanel panel, string icon = "IconFlask")
    {
        var area = GetCurrentMonitorWorkArea();
        var body = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = Math.Clamp(area.Height - 166, 158, 520),
            Content = panel, Margin = new Thickness(0, 8, 0, 8)
        };
        return new WorkbenchDialog(this, title, icon, Math.Clamp(area.Width - 55, 320, 620), body);
    }

    private bool ConfirmDilutionStart(DilutionPlan plan)
    {
        var panel = new StackPanel();
        ShowBatchUsage(panel, plan, beforeRun: true);
        var dialog = ReviewDialog("开始稀释前核对", panel);
        var cancel = dialog.AddAction("返回检查", cancel: true);
        var start = dialog.AddAction("已核对，开始稀释", WorkbenchDialogTone.Primary);
        if (SharedBottleNotices().Length > 0)
            RequireSharedBottleCheck(panel, start);
        start.Click += (_, _) => dialog.Accept();
        return dialog.ShowWithShade(cancel) == true;
    }

    private static void RequireSharedBottleCheck(StackPanel panel, Button submit)
    {
        var check = new CheckBox
        {
            Content = new TextBlock { Text = "我已核对共用瓶位的用途、实际装瓶和操作顺序", TextWrapping = TextWrapping.Wrap },
            Margin = new Thickness(0, 12, 0, 4)
        };
        submit.IsEnabled = false;
        check.Checked += (_, _) => submit.IsEnabled = true;
        check.Unchecked += (_, _) => submit.IsEnabled = false;
        panel.Children.Add(check);
    }

    private bool ConfirmDilutionAllocation((DilutionRow Original, DilutionRow Draft)[] changes,
        DilutionAllocationResult result, bool reassign)
    {
        var panel = new StackPanel();
        var dialog = ReviewDialog(reassign ? "核对重新分配的瓶位" : "核对自动分配的瓶位", panel);
        panel.Children.Add(ReviewText($"将更新 {changes.Length} 行。请确认新分配的瓶位均已放置空瓶。", "Navy", true));
        panel.Children.Add(ReviewText(reassign
            ? "先保留手动锁定、未勾选和被引用的瓶位，再重排其余自动瓶位并补空。"
            : "只补齐勾选行的空缺，不移动已有瓶位。", "Muted"));
        var settings = CurrentAllocationSettings();
        var skipped = settings.Intermediate.Positions(Profile).Where(_ => settings.AllocateIntermediate)
            .Concat(settings.Target.Positions(Profile).Where(_ => settings.AllocateTarget))
            .Where(settings.InjectionPositions.Contains).Distinct().ToArray();
        if (skipped.Length > 0)
            panel.Children.Add(ReviewText($"进样表已引用，跳过 {string.Join("、", skipped)}。", "Muted"));
        foreach (var notice in SharedBottleNotices())
            panel.Children.Add(ReviewText(notice.Label, "Warning"));
        if (reassign)
        {
            foreach (var row in Dilutions.Where(r => r.Enabled &&
                         r.DestinationAssignment == BottleAssignment.Automatic && IsReferencedTarget(r)))
                panel.Children.Add(ReviewText($"第 {row.Number} 行目标瓶 {row.Destination} 已被用作母液，保留原位。", "Muted"));
        }
        if (AllocationShortage(result) is { } shortage)
            panel.Children.Add(ReviewText($"{shortage}。可先应用下列结果，缺少的瓶位仍需补齐。", "Warning", true));
        foreach (var (original, draft) in changes)
        {
            static string Change(string title, string oldValue, string newValue) =>
                string.IsNullOrWhiteSpace(oldValue) ? $"{title} 空 → {newValue}（补齐）"
                    : $"{title} {oldValue} → {newValue}（重排）";
            var updated = new List<string>();
            if (original.Intermediate != draft.Intermediate)
                updated.Add(Change("中间瓶", original.Intermediate, draft.Intermediate));
            if (original.Destination != draft.Destination)
                updated.Add(Change("目标瓶", original.Destination, draft.Destination));
            var selected = original.Enabled ? "" : "（未勾选）";
            panel.Children.Add(ReviewText($"第 {original.Number} 行{selected}　{original.Name}　{string.Join("　", updated)}"));
        }
        var cancel = dialog.AddAction("取消", cancel: true);
        dialog.AddAction("确认分配", WorkbenchDialogTone.Primary).Click += (_, _) => dialog.Accept();
        return dialog.ShowWithShade(cancel) == true;
    }

    private DilutionPastePlan? ConfirmDilutionPaste(int start, IReadOnlyList<string[]> lines, string[] columns)
    {
        DilutionPastePlan Prepare(bool middle) =>
            DilutionPastePlan.Prepare(Dilutions, start, lines, columns, _dilutionBottles, CurrentAllocationSettings(), middle);

        var plan = Prepare(false);
        var panel = new StackPanel();
        var dialog = ReviewDialog("核对稀释粘贴", panel);
        var cancel = dialog.AddAction("取消", cancel: true);
        var paste = dialog.AddAction("确认粘贴", WorkbenchDialogTone.Primary);
        paste.Click += (_, _) => dialog.Accept();
        var details = new StackPanel();
        if (plan.CanChooseLastField)
        {
            panel.Children.Add(ReviewText("请核对末列含义。一级稀释不使用中间瓶。", "Warning", true));
            var mapping = new ComboBox
            {
                ItemsSource = new[] { "末列写入目标位置", "末列写入中间瓶位" }, SelectedIndex = 0,
                Style = (Style)FindResource("FormCombo"), MinHeight = 32, Margin = new Thickness(0, 5, 5, 8)
            };
            mapping.SelectionChanged += (_, _) =>
            {
                plan = Prepare(mapping.SelectedIndex == 1);
                RefreshPreview();
            };
            panel.Children.Add(mapping);
        }
        panel.Children.Add(details);
        RefreshPreview();
        return dialog.ShowWithShade(cancel) == true && plan.Error is null ? plan : null;

        void RefreshPreview()
        {
            details.Children.Clear();
            paste.IsEnabled = plan.Error is null;
            if (plan.Error is { } issue)
            {
                details.Children.Add(ReviewText(issue, "Warning", true));
                return;
            }

            var labels = DilutionGrid.Columns.ToDictionary(c => c.SortMemberPath, c => c.Header?.ToString());
            string Label(string field) => labels.GetValueOrDefault(field) ?? field;
            var mapping = plan.Fields.Select((field, i) =>
                $"{i + 1} → {Label(field)}{(DilutionPaste.IsEditable(field) ? "" : "（只读，不写入）")}");
            details.Children.Add(ReviewText(string.Join("　", mapping), "Navy", true));
            foreach (var notice in plan.Notices)
                details.Children.Add(ReviewText(notice, "Warning", true));
            details.Children.Add(ReviewText($"第 {start + 1} 至 {start + lines.Count} 行，共 {lines.Count} 行。确认后将按以下预览覆盖或新增。", "Muted"));
            for (var i = 0; i < plan.Drafts.Count; i++)
            {
                var draft = plan.Drafts[i];
                var old = start + i < Dilutions.Count ? Dilutions[start + i] : null;
                string Value(string text) => string.IsNullOrEmpty(text) ? "空" : text;
                var changes = new List<string>();
                void Field(string field, string? before, string after)
                {
                    if (before == after && !plan.Fields.Contains(field)) return;
                    if (before is null && after.Length == 0 && !plan.Fields.Contains(field)) return;
                    var value = before is null || before == after ? Value(after) : $"{Value(before)} → {Value(after)}";
                    changes.Add($"{Label(field)} {value}");
                }
                Field(nameof(DilutionRow.Enabled), old is null ? null : old.Enabled ? "勾选" : "未勾选", draft.Enabled ? "勾选" : "未勾选");
                Field(nameof(DilutionRow.Name), old?.Name, draft.Name);
                Field(nameof(DilutionRow.Source), old?.Source, draft.Source);
                Field(nameof(DilutionRow.Factor), old?.Factor, draft.Factor);
                Field(nameof(DilutionRow.Intermediate), old?.Intermediate, draft.Intermediate);
                Field(nameof(DilutionRow.Destination), old?.Destination, draft.Destination);
                details.Children.Add(ReviewText($"第 {draft.Number} 行{(old is null ? "（新增）" : "")}　{string.Join("　", changes)}"));
                var ignored = plan.Fields.Select((field, j) => (field, value: lines[i][j]))
                    .Where(v => !DilutionPaste.IsEditable(v.field) && !string.IsNullOrWhiteSpace(v.value))
                    .Select(v => $"{Label(v.field)} {v.value}").ToArray();
                if (ignored.Length > 0)
                    details.Children.Add(ReviewText($"只读信息不写入：{string.Join("、", ignored)}", "Warning"));
            }
        }
    }
}
