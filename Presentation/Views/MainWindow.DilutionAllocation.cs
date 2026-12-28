using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using Autosampler.Application.Dilution;
using Autosampler.Domain.Sequences;

namespace Autosampler.Presentation.Views;

public partial class MainWindow
{
    // Use a fresh snapshot for each preview. Opening another injection table must release the old positions.
    private DilutionAllocationSettings CurrentAllocationSettings() => _dilutionSettings with
    {
        InjectionPositions = Injections.Select(i => Profile.ResolvePosition(i.Position)).OfType<string>().ToHashSet()
    };

    private bool IsInjectionPosition(string position) => Profile.ResolvePosition(position) is { } key &&
        Injections.Any(i => Profile.ResolvePosition(i.Position) == key);

    private bool IsReferencedTarget(DilutionRow row) => _dilutionBottles.IsReferencedTarget(Dilutions, row);

    private DilutionNotice[] SharedBottleNotices()
    {
        var injections = Injections.ToLookup(i => Profile.ResolvePosition(i.Position), i => i.Number);
        var notices = new List<DilutionNotice>();
        foreach (var row in Dilutions.Where(r => r.Enabled))
        {
            Add(row.Source, DilutionPosition.Source, nameof(row.Source));
            if (row.Configuration.CanEditIntermediate)
                Add(row.Intermediate, DilutionPosition.Intermediate, nameof(row.Intermediate));
            Add(row.Destination, DilutionPosition.Destination, nameof(row.Destination));

            void Add(string raw, DilutionPosition role, string field)
            {
                if (Profile.ResolvePosition(raw) is not { } position || !injections.Contains(position)) return;
                var action = role == DilutionPosition.Source ? "核对母液及可用量" : "核对进样顺序，配液前须为空瓶";
                notices.Add(new(row, $"{DilutionOccupancy.FieldName(role)} {position} 与进样表第 " +
                    $"{string.Join("、", injections[position])} 行共用，请{action}。", field));
            }
        }
        return notices.ToArray();
    }

    private IEnumerable<DilutionNotice> AllocationNotices(DilutionPlan plan, DilutionAllocationResult available)
    {
        foreach (var (row, result) in plan.Rows)
        {
            if (result.HasIssue)
                yield return new(row, result.Message ?? result.Status);
            if (!row.Enabled) continue;
            var missingMiddle = available.MissingIntermediateRows.Contains(row.Number);
            var missingTarget = available.MissingTargetRows.Contains(row.Number);
            if (missingMiddle)
                yield return new(row, "中间瓶区无剩余空位，请核对分配区或指定瓶位。", nameof(row.Intermediate));
            if (missingTarget)
                yield return new(row, "目标瓶区无剩余空位，请核对分配区或指定瓶位。", nameof(row.Destination));
            if (!result.HasIssue && !missingMiddle && !missingTarget &&
                (result.Status == "待分配" || _dilutionCalculated && result.Status == "待配置"))
                yield return new(row, result.Message ?? result.Status);
        }
    }

    private void UpdateAllocationCapacity(DilutionAllocationResult available, int sharedCount)
    {
        var settings = _dilutionSettings;
        var sections = new List<string>();
        var shortage = AllocationShortage(available);
        if (settings.AllocateIntermediate)
            sections.Add(Summary("中间瓶", available.Intermediate, available.AvailableIntermediate));
        if (settings.AllocateTarget)
            sections.Add(Summary("目标瓶", available.Target, available.AvailableTarget));
        if (sections.Count > 0 && !settings.Confirmed) sections.Insert(0, "编辑时不自动补瓶");
        if (sharedCount > 0) sections.Add($"进样共用 {sharedCount} 处");
        DilutionCapacity.Visibility = sections.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        DilutionCapacity.Text = string.Join("　", sections);
        DilutionCapacity.ToolTip = (shortage is null ? "" : shortage + Environment.NewLine) +
            "待配仅统计勾选行的空缺。可用数按各区域单独统计，重叠位置不可相加。缺口按实际分配顺序计算。";
        DilutionCapacity.SetResourceReference(TextBlock.ForegroundProperty,
            shortage is not null || sharedCount > 0 ? "Warning" : "TealHover");

        static string Summary(string name, BottleRequest request, int free) =>
            $"{name}　待配 {request.Needed} · 可用 {free} · 缺 {request.Missing}";
    }

    private string? CascadeChangeIssue(DilutionRow row, IReadOnlySet<DilutionRow>? deleting = null)
    {
        if (Profile.ResolvePosition(row.Destination) is not { } target) return null;
        var consumers = Dilutions.Where(other => other.Number > row.Number &&
            deleting?.Contains(other) != true && Profile.ResolvePosition(other.Source) == target)
            .Select(other => other.Number).ToArray();
        if (consumers.Length == 0) return null;
        return $"第 {row.Number} 行目标瓶 {target} 供第 {string.Join("、", consumers)} 行取液。请先更改下游母液，或同时调整相关行。";
    }

    private bool CanRemoveDilutions(IReadOnlySet<DilutionRow> deleting)
    {
        foreach (var row in deleting)
        {
            if (CascadeChangeIssue(row, deleting) is not { } issue) continue;
            StatusLine.Text = "未删除。" + issue;
            return false;
        }
        var shared = deleting.Where(r => IsInjectionPosition(r.Destination)).Select(r => r.Destination).Distinct().ToArray();
        return shared.Length == 0 || ConfirmChange("核对删除的目标瓶",
            $"进样表仍使用 {string.Join("、", shared)}。删除后这些瓶位将不再由所选行配液，请核对进样来源。", "确认删除");
    }

    private void CheckDilutionFill(SequenceRow item, PropertyDescriptor field, object? value)
    {
        if (item is not DilutionRow row || field.Name != nameof(DilutionRow.Destination) ||
            SamePosition(row.Destination, (string?)value ?? "")) return;
        if (CascadeChangeIssue(row) is { } issue)
            throw new InvalidOperationException("未填充。" + issue);
        if (IsInjectionPosition(row.Destination))
            throw new InvalidOperationException($"未填充。进样表引用了第 {row.Number} 行的目标瓶 {row.Destination}，请单独编辑并核对。");
    }

    private static bool SamePosition(string left, string right) =>
        string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);

    private static string BottleValue(DilutionRow row, DilutionPosition field) => field switch
    {
        DilutionPosition.Source => row.Source,
        DilutionPosition.Intermediate => row.Intermediate,
        _ => row.Destination
    };

    private static void AssignIfDifferent(DilutionRow row, DilutionPosition field, string value)
    {
        if (!SamePosition(BottleValue(row, field), value)) row.Assign(field, value);
    }

    private bool TryAssignBottle(DilutionRow row, DilutionPosition field, string position)
    {
        var old = BottleValue(row, field);
        if (SamePosition(old, position)) return true;
        if (field == DilutionPosition.Destination)
        {
            if (CascadeChangeIssue(row) is { } issue)
            {
                StatusLine.Text = "已保留原瓶位。" + issue;
                return false;
            }
            if (IsInjectionPosition(old) && !ConfirmChange("核对目标瓶变更",
                $"进样表仍引用 {old}。更改稀释目标不会更新进样表，请确认该瓶的样品来源。", "确认更改"))
                return false;
        }
        row.Assign(field, position);
        return true;
    }
}
