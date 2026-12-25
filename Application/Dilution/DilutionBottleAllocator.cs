using Autosampler.Application.Common;
using Autosampler.Domain.Instruments;
using Autosampler.Domain.Sequences;

namespace Autosampler.Application.Dilution;

public sealed record BottleRange(string Start, string End, bool Descending)
{
    public IEnumerable<string> Positions(InstrumentProfile profile)
    {
        var positions = profile.Positions.ToList();
        var first = positions.IndexOf(profile.ResolvePosition(Start) ?? "");
        var last = positions.IndexOf(profile.ResolvePosition(End) ?? "");
        if (first < 0 || last < 0)
            yield break;

        var lower = Math.Min(first, last);
        var upper = Math.Max(first, last);
        for (var offset = 0; offset <= upper - lower; offset++)
            yield return positions[Descending ? upper - offset : lower + offset];
    }
}

public sealed record DilutionAllocationSettings(
    BottleRange Intermediate, BottleRange Target, bool AllocateIntermediate, bool AllocateTarget,
    bool Confirmed, IReadOnlySet<string> Protected)
{
    public static DilutionAllocationSettings Default(InstrumentProfile profile)
    {
        var first = profile.Trays[0];
        var last = profile.Trays[^1];
        return new(new($"{first.Label}-{Math.Max(1, first.Positions - 19)}", $"{first.Label}-{first.Positions}", true),
            new($"{last.Label}-1", $"{last.Label}-{last.Positions}", false),
            true, false, false, new HashSet<string>());
    }
}

public sealed record BottleRequest(int Needed, int Assigned)
{
    public int Missing => Needed - Assigned;
}

public sealed record DilutionAllocationResult(BottleRequest Intermediate, BottleRequest Target);

public sealed class DilutionBottleAllocator(InstrumentProfile profile)
{
    public DilutionLevel GetLevel(string text, out decimal factor)
    {
        factor = 0;
        if (string.IsNullOrWhiteSpace(text))
            return DilutionLevel.Unset;
        if (!SequenceInput.TryNumber(text, out factor) || factor < 1 || factor > profile.MaxDilutionFactor)
            return DilutionLevel.Invalid;
        return factor <= profile.MaxStageFactor ? DilutionLevel.Single : DilutionLevel.Double;
    }

    public void ClearUnusedIntermediates(IEnumerable<DilutionRow> rows)
    {
        foreach (var row in rows.Where(row => row.Intermediate.Length != 0 &&
                     GetLevel(row.Factor, out _) != DilutionLevel.Double))
            row.Assign(DilutionPosition.Intermediate, "");
    }

    public DilutionOccupancy Scan(IEnumerable<DilutionRow> rows, IReadOnlySet<string> protectedPositions)
    {
        var uses = new List<BottleUse>();
        var indexes = new Dictionary<DilutionRow, int>();
        foreach (var row in rows)
        {
            indexes.Add(row, indexes.Count);
            Add(row, DilutionPosition.Source, row.Source);
            Add(row, DilutionPosition.Destination, row.Destination);
            if (GetLevel(row.Factor, out _) == DilutionLevel.Double)
                Add(row, DilutionPosition.Intermediate, row.Intermediate);
        }
        return new(uses, indexes, protectedPositions);

        void Add(DilutionRow row, DilutionPosition field, string value)
        {
            if (profile.ResolvePosition(value) is { } position)
                uses.Add(new(row, field, position));
        }
    }

    public DilutionAllocationResult Allocate(IReadOnlyList<DilutionRow> rows, DilutionAllocationSettings settings,
        bool reassign = false, IReadOnlySet<DilutionRow>? onlyRows = null)
    {
        bool CanChange(DilutionRow row, DilutionPosition field) => settings.Confirmed &&
            (onlyRows is null || onlyRows.Contains(row)) &&
            (field == DilutionPosition.Intermediate ? settings.AllocateIntermediate : settings.AllocateTarget);

        var occupied = new HashSet<string>(settings.Protected);
        var occupancy = Scan(rows, settings.Protected);
        var existing = occupancy.Uses;
        bool IsAutomatic(BottleUse use) => CanChange(use.Row, use.Field) && use.Field switch
        {
            DilutionPosition.Intermediate => use.Row.IntermediateAssignment == BottleAssignment.Automatic,
            DilutionPosition.Destination => use.Row.DestinationAssignment == BottleAssignment.Automatic,
            _ => false
        };

        var fixedUses = existing.Where(use => !IsAutomatic(use)).ToLookup(use => use.Position);
        occupied.UnionWith(fixedUses.Select(group => group.Key));
        var retained = new HashSet<string>();
        foreach (var use in existing.Where(IsAutomatic))
        {
            var dependencies = fixedUses[use.Position].ToArray();
            var feedsCascade = use.Field == DilutionPosition.Destination && dependencies.Length > 0 &&
                dependencies.All(other => occupancy.IsCascade(use.Row, use.Field, other));
            var available = !occupied.Contains(use.Position) || (feedsCascade && !settings.Protected.Contains(use.Position));
            if (!available || (reassign && !feedsCascade) || !retained.Add(use.Position))
                use.Row.Assign(use.Field, "");
            else
                occupied.Add(use.Position);
        }

        var twoStage = rows.Where(row => GetLevel(row.Factor, out _) == DilutionLevel.Double);
        var active = rows.Where(row => GetLevel(row.Factor, out _) is DilutionLevel.Single or DilutionLevel.Double);
        var middle = twoStage.Where(row => string.IsNullOrWhiteSpace(row.Intermediate)).ToArray();
        var targets = active.Where(row => string.IsNullOrWhiteSpace(row.Destination)).ToArray();
        return new(
            Fill(middle, DilutionPosition.Intermediate, settings.Intermediate),
            Fill(targets, DilutionPosition.Destination, settings.Target));

        BottleRequest Fill(DilutionRow[] missing, DilutionPosition field, BottleRange range)
        {
            var requested = missing.Where(row => CanChange(row, field)).ToArray();
            using var available = range.Positions(profile).Where(position => !occupied.Contains(position)).GetEnumerator();
            var count = 0;
            foreach (var row in requested)
            {
                if (!available.MoveNext())
                    break;
                row.Assign(field, available.Current, BottleAssignment.Automatic);
                occupied.Add(available.Current);
                count++;
            }
            return new(requested.Length, count);
        }
    }
}

public sealed record BottleUse(DilutionRow Row, DilutionPosition Field, string Position);

public sealed class DilutionOccupancy
{
    private readonly ILookup<string, BottleUse> _positions;
    private readonly IReadOnlyDictionary<DilutionRow, int> _indexes;
    private readonly IReadOnlySet<string> _protected;

    internal DilutionOccupancy(IReadOnlyList<BottleUse> uses, IReadOnlyDictionary<DilutionRow, int> indexes,
        IReadOnlySet<string> protectedPositions)
    {
        Uses = uses;
        _positions = uses.ToLookup(use => use.Position);
        _indexes = indexes;
        _protected = protectedPositions;
    }

    public IReadOnlyList<BottleUse> Uses { get; }

    public string? ChoiceIssue(DilutionRow row, DilutionPosition field, string position)
    {
        if (field != DilutionPosition.Source && _protected.Contains(position))
            return $"{position} 已标为不可用于配液的瓶位";

        foreach (var use in _positions[position])
        {
            if (ReferenceEquals(use.Row, row))
            {
                if (use.Field != field)
                    return $"{position} 与本行的{FieldName(use.Field)}相同";
                continue;
            }

            if (field == DilutionPosition.Source && use.Field == DilutionPosition.Source)
                continue;
            if (IsCascade(row, field, use))
                continue;
            return $"{position} 与第 {_indexes[use.Row] + 1} 行的{FieldName(use.Field)}冲突";
        }
        return null;
    }

    public bool IsUsed(string position) => _positions.Contains(position) || _protected.Contains(position);

    public static string FieldName(DilutionPosition field) => field switch
    {
        DilutionPosition.Source => "母液瓶",
        DilutionPosition.Intermediate => "中间瓶",
        _ => "目标瓶"
    };

    internal bool IsCascade(DilutionRow row, DilutionPosition field, BottleUse other)
    {
        // A preceding target can supply a later source, including multiple later consumers.
        if (field == DilutionPosition.Source && other.Field == DilutionPosition.Destination)
            return _indexes[other.Row] < _indexes[row] && (!row.Enabled || other.Row.Enabled);
        if (field == DilutionPosition.Destination && other.Field == DilutionPosition.Source)
            return _indexes[row] < _indexes[other.Row] && (!other.Row.Enabled || row.Enabled);
        return false;
    }
}
