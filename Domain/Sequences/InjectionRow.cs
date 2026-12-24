using System.Text.Json.Serialization;
using Autosampler.Domain.Methods;

namespace Autosampler.Domain.Sequences;

public sealed class InjectionRow : SequenceRow
{
    private string _volume = "";
    private string _position = "";
    private InjectorMethod? _method;
    private string _acquisitionTime = "";
    private double _progress;
    private string _timeProgress = "—";

    public string Volume { get => _volume; set => Set(ref _volume, value ?? ""); }
    public string Position { get => _position; set => Set(ref _position, value ?? ""); }
    public InjectorMethod? Method { get => _method; set => Set(ref _method, value); }
    public string AcquisitionTime { get => _acquisitionTime; set => Set(ref _acquisitionTime, value ?? ""); }
    [JsonIgnore]
    public double Progress { get => _progress; set => Set(ref _progress, value); }
    [JsonIgnore]
    public string TimeProgress { get => _timeProgress; set => Set(ref _timeProgress, value); }
}
