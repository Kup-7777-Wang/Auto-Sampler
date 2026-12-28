using System.Text.Json.Serialization;

namespace Autosampler.Domain.Methods;

public enum WashMode { None, Before, After, BeforeAndAfter }
public enum InjectionMode { Lossless, Partial, FullLoop }

public sealed record InjectorMethod(
    Guid Id, string Name, WashMode Wash, decimal WashVolume,
    InjectionMode Injection, decimal? ExcessVolume)
{
    [JsonIgnore]
    public string DisplayName { get; set; } = Name;

    [JsonIgnore]
    public bool RequiresPreWash => Wash is WashMode.Before or WashMode.BeforeAndAfter;

    // Previously saved zero-volume methods must remain readable so the operator can correct them.
    internal string? PreWashError() => RequiresPreWash && WashVolume <= 0
        ? "进样前清洗体积须大于 0 µL。" : null;

    internal string? FindValidationError()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name))
            return "请填写方法名称。";
        if (!Enum.IsDefined(Wash) || !Enum.IsDefined(Injection))
            return "洗针模式或进样模式无效。";
        if (WashVolume < 0)
            return "清洗体积须为大于或等于 0 的数值。";
        if (Injection == InjectionMode.FullLoop && (ExcessVolume is null or < 0))
            return "满环模式下，过量体积须为大于或等于 0 的数值。";
        if (Injection != InjectionMode.FullLoop && ExcessVolume is not null)
            return "过量体积仅用于满环模式。";
        return null;
    }
}
