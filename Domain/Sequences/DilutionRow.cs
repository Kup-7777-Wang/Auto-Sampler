namespace Autosampler.Domain.Sequences;

public sealed class DilutionRow : SequenceRow
{
    private string _source = "";
    private string _factor = "";
    private string _intermediate = "";
    private string _destination = "";

    public string Source { get => _source; set => Set(ref _source, value ?? ""); }
    public string Factor { get => _factor; set => Set(ref _factor, value ?? ""); }
    public string Intermediate { get => _intermediate; set => Set(ref _intermediate, value ?? ""); }
    public string Destination { get => _destination; set => Set(ref _destination, value ?? ""); }
}
