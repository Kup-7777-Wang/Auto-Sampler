using System.Text.Json.Serialization;

namespace Autosampler.Domain.Sequences;

public enum DilutionLevel { Unset, Invalid, Single, Double }
public enum DilutionPosition { Source, Intermediate, Destination }
public enum BottleAssignment { Manual, Automatic }

public sealed record DilutionConfiguration(
    DilutionLevel Level = DilutionLevel.Unset, string Status = "待配置", string? Message = null,
    string? FactorIssue = null, string? SourceIssue = null, string? IntermediateIssue = null,
    string? DestinationIssue = null)
{
    public bool CanEditIntermediate => Level == DilutionLevel.Double;
    public bool HasIssue => FactorIssue is not null || SourceIssue is not null ||
        IntermediateIssue is not null || DestinationIssue is not null;
    public string LevelText => Level switch
    {
        DilutionLevel.Single => "一级",
        DilutionLevel.Double => "二级",
        DilutionLevel.Invalid => "异常",
        _ => "—"
    };
}

public sealed class DilutionRow : SequenceRow
{
    private string _source = "";
    private string _factor = "";
    private string _intermediate = "";
    private string _destination = "";
    private BottleAssignment _intermediateAssignment;
    private BottleAssignment _destinationAssignment;
    private DilutionConfiguration _configuration = new();

    public string Source { get => _source; set => Set(ref _source, value ?? ""); }
    public string Factor { get => _factor; set => Set(ref _factor, value ?? ""); }
    public string Intermediate { get => _intermediate; set => Set(ref _intermediate, value ?? ""); }
    public string Destination { get => _destination; set => Set(ref _destination, value ?? ""); }

    // Default enum values also cover legacy files without assignment metadata.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public BottleAssignment IntermediateAssignment { get => _intermediateAssignment; set => Set(ref _intermediateAssignment, value); }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public BottleAssignment DestinationAssignment { get => _destinationAssignment; set => Set(ref _destinationAssignment, value); }

    [JsonIgnore]
    public DilutionConfiguration Configuration { get => _configuration; set { if (Set(ref _configuration, value)) Notify(nameof(DisplayStatus)); } }

    [JsonIgnore]
    public override string DisplayStatus => Status == "待处理" ? Configuration.Status : Status;

    internal DilutionRow CopyConfiguration() => new()
    {
        Enabled = Enabled,
        Name = Name,
        Source = Source,
        Factor = Factor,
        Intermediate = Intermediate,
        Destination = Destination
    };

    internal DilutionRow CopyForNewBottles() => new()
    {
        Enabled = Enabled,
        Name = Name,
        Source = Source,
        Factor = Factor
    };

    public void Assign(DilutionPosition field, string position, BottleAssignment assignment = BottleAssignment.Manual)
    {
        if (field == DilutionPosition.Intermediate)
        {
            IntermediateAssignment = position.Length == 0 ? BottleAssignment.Manual : assignment;
            Set(ref _intermediate, position, nameof(Intermediate));
        }
        else if (field == DilutionPosition.Destination)
        {
            DestinationAssignment = position.Length == 0 ? BottleAssignment.Manual : assignment;
            Set(ref _destination, position, nameof(Destination));
        }
        else
            Source = position;
    }
}
