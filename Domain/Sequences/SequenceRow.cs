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
    private bool _isLocked;

    [JsonIgnore]
    public int Number { get => _number; set => Set(ref _number, value); }
    public bool Enabled { get => _enabled; set => Set(ref _enabled, value); }
    public string Name { get => _name; set => Set(ref _name, value ?? ""); }
    [JsonIgnore]
    public string Status { get => _status; set { if (Set(ref _status, value)) Notify(nameof(DisplayStatus)); } }
    [JsonIgnore]
    public virtual string DisplayStatus => Status;
    [JsonIgnore]
    public bool IsLocked { get => _isLocked; internal set => Set(ref _isLocked, value); }

    protected void Notify(string name) => PropertyChanged?.Invoke(this, new(name));

    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        PropertyChanged?.Invoke(this, new(property));
        return true;
    }
}
