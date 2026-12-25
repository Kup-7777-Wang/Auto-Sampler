using System.Collections.ObjectModel;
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
    private IReadOnlyDictionary<string, string> _validationMessages = ReadOnlyDictionary<string, string>.Empty;

    public string Volume { get => _volume; set => Set(ref _volume, value ?? ""); }
    public string Position { get => _position; set => Set(ref _position, value ?? ""); }
    public InjectorMethod? Method { get => _method; set => Set(ref _method, value); }
    public string AcquisitionTime { get => _acquisitionTime; set => Set(ref _acquisitionTime, value ?? ""); }

    internal InjectionRow CopyConfiguration() => new()
    {
        Enabled = Enabled,
        Name = Name,
        Volume = Volume,
        Position = Position,
        Method = Method,
        AcquisitionTime = AcquisitionTime
    };
    [JsonIgnore]
    public double Progress { get => _progress; set => Set(ref _progress, value); }
    [JsonIgnore]
    public string TimeProgress { get => _timeProgress; set => Set(ref _timeProgress, value); }

    [JsonIgnore]
    public IReadOnlyDictionary<string, string> ValidationMessages
    {
        get => _validationMessages;
        internal set => Set(ref _validationMessages, value);
    }
}
