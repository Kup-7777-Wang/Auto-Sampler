namespace Autosampler.Domain.Instruments;

public sealed record Tray(string Label, int Columns, int Rows)
{
    public int Positions => Columns * Rows;
}

public sealed record InstrumentProfile(
    string Id, string Name, IReadOnlyList<Tray> Trays,
    decimal FillVolume, decimal SourceCapacity, decimal VolumeStep,
    decimal MaxStageFactor, decimal MaxDilutionFactor)
{
    public static InstrumentProfile Ic160 { get; } =
        new("ic-160", "离子色谱 · 160 位", [new("L", 8, 10), new("R", 8, 10)],
            1000m, 1000m, 0.1m, 100m, 10000m);

    public IReadOnlyList<string> Positions { get; } = Trays
        .SelectMany(tray => Enumerable.Range(1, tray.Positions)
            .Select(index => $"{tray.Label}-{index}"))
        .ToArray();

    public string? ResolvePosition(string text) =>
        Positions.FirstOrDefault(position =>
            string.Equals(position, text.Trim(), StringComparison.OrdinalIgnoreCase));
}
