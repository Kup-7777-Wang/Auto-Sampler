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
}
