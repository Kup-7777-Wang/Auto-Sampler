using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace Autosampler.Domain.Sequences;

public abstract class SequenceRow : INotifyPropertyChanged
{
    private int _number;
    private bool _enabled = true;
    private string _name = "";
    private string _status = "待处理";

    [JsonIgnore]
    public int Number { get => _number; set => Set(ref _number, value); }
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public string Name { get => _name; set => Set(ref _name, value ?? ""); }
    [JsonIgnore]
    public string Status { get => _status; set => Set(ref _status, value); }

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new(property));
    }
}
