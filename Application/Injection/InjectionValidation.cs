using Autosampler.Application.Common;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Sequences;

namespace Autosampler.Application.Injection;

internal static class InjectionValidation
{
    public static InjectionJob? Check(InjectionRow row, InstrumentProfile profile,
        ICollection<SequenceValidationIssue> issues, bool requirePositiveVolume = false)
    {
        if (!row.Enabled)
            return null;

        var startingIssueCount = issues.Count;
        if (!SequenceInput.TryNumber(row.Volume, out var volume))
        {
            if (string.IsNullOrWhiteSpace(row.Volume))
                Add(nameof(InjectionRow.Volume), "进样量", SequenceValidationCode.Required, "未填写进样量");
            else
                Add(nameof(InjectionRow.Volume), "进样量", SequenceValidationCode.InvalidFormat, "请输入有效数值");
        }
        else if (volume < 0)
            Add(nameof(InjectionRow.Volume), "进样量", SequenceValidationCode.Negative, "进样量不能小于 0");
        else if (requirePositiveVolume && volume == 0)
            Add(nameof(InjectionRow.Volume), "进样量", SequenceValidationCode.OutOfRange,
                "实机进样量须大于 0", "单通道实机进样量须大于 0 µL。");

        var position = profile.ResolvePosition(row.Position);
        if (position is null)
        {
            const string field = nameof(InjectionRow.Position);
            const string label = "样品位置";
            if (string.IsNullOrWhiteSpace(row.Position))
                Add(field, label, SequenceValidationCode.Required, "未填写样品位置");
            else if (!HasVialPositionFormat(row.Position))
                Add(field, label, SequenceValidationCode.InvalidFormat, "样品位置格式错误",
                    "请输入盘名和瓶号，中间用短横线连接。");
            else
                Add(field, label, SequenceValidationCode.OutOfRange, "瓶位超出有效范围",
                    "请输入当前仪器样品盘上的有效瓶位。");
        }

        var method = row.Method;
        if (method is null)
            Add(nameof(InjectionRow.Method), "进样器方法", SequenceValidationCode.Required, "未选择进样器方法");
        else if (method.FindValidationError() is { } methodError)
            Add(nameof(InjectionRow.Method), "进样器方法", SequenceValidationCode.InvalidMethod,
                "进样器方法参数无效", methodError);
        else if (method.PreWashError() is { } washError)
            Add(nameof(InjectionRow.Method), "进样器方法", SequenceValidationCode.InvalidMethod,
                washError, "请在进样器方法中填写正数清洗体积，保存后在本行选用更新的方法。");

        if (!SequenceInput.TryAcquisitionSeconds(row.AcquisitionTime, out var seconds))
        {
            const string field = nameof(InjectionRow.AcquisitionTime);
            const string label = "采集时间";
            if (string.IsNullOrWhiteSpace(row.AcquisitionTime))
                Add(field, label, SequenceValidationCode.Required, "未填写采集时间");
            else if (!SequenceInput.TryNumber(row.AcquisitionTime, out var minutes))
                Add(field, label, SequenceValidationCode.InvalidFormat, "请输入有效的采集时间",
                    "采集时间以分钟为单位，请输入可换算为有效秒数的非负数值。");
            else if (minutes < 0)
                Add(field, label, SequenceValidationCode.Negative, "采集时间不能小于 0");
            else
                Add(field, label, SequenceValidationCode.OutOfRange, "采集时间无法转换为有效秒数");
        }

        return issues.Count == startingIssueCount ? new(row, new(position!, volume, method!), seconds) : null;

        void Add(string field, string label, SequenceValidationCode code, string message, string? detail = null) =>
            issues.Add(new(row, field, label, code, message, detail ?? message));
    }

    private static bool HasVialPositionFormat(string input)
    {
        var text = input.Trim();
        var separator = text.LastIndexOf('-');
        return separator > 0 && separator < text.Length - 1 &&
            !text[..separator].Any(char.IsWhiteSpace) &&
            text[(separator + 1)..].All(char.IsAsciiDigit);
    }
}
