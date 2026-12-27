using System.Text.Json.Serialization;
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
    // A snapshot of the open injection table, never part of a saved dilution sequence.
    [JsonIgnore]
    public IReadOnlySet<string> InjectionPositions { get; init; } = new HashSet<string>();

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

public sealed record DilutionAllocationResult(BottleRequest Intermediate, BottleRequest Target)
{
    // Counts before filling. Shared locations are present in both counts, but can only be assigned once.
    public int AvailableIntermediate { get; init; }
    public int AvailableTarget { get; init; }
    public IReadOnlyList<int> MissingIntermediateRows { get; init; } = [];
    public IReadOnlyList<int> MissingTargetRows { get; init; } = [];
}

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
                     GetLevel(row.Factor, out _) == DilutionLevel.Single))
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
            if (GetLevel(row.Factor, out _) != DilutionLevel.Single)
                Add(row, DilutionPosition.Intermediate, row.Intermediate);
        }
        return new(uses, indexes, protectedPositions);

        void Add(DilutionRow row, DilutionPosition field, string value)
        {
            if (profile.ResolvePosition(value) is { } position)
                uses.Add(new(row, field, position));
        }
    }

    public bool IsReferencedTarget(IReadOnlyList<DilutionRow> rows, DilutionRow row) =>
        profile.ResolvePosition(row.Destination) is { } target &&
        IsSourceOfAnotherRow(rows, row, target);

    private static bool IsSourceOfAnotherRow(IReadOnlyList<DilutionRow> rows, DilutionRow row, string position) =>
        rows.Any(other => !ReferenceEquals(row, other) &&
            position.Equals(other.Source.Trim(), StringComparison.OrdinalIgnoreCase));

    public DilutionAllocationResult GetAvailability(IReadOnlyList<DilutionRow> rows,
        DilutionAllocationSettings settings) =>
        Plan(rows, settings with { Confirmed = true }, reassign: false, onlyRows: null, apply: false);

    public DilutionAllocationResult Allocate(IReadOnlyList<DilutionRow> rows, DilutionAllocationSettings settings,
        bool reassign = false, IReadOnlySet<DilutionRow>? onlyRows = null) =>
        Plan(rows, settings, reassign, onlyRows, apply: true);

    private readonly record struct Request(DilutionRow Row, int Number, DilutionPosition Field, string? Original);

    private DilutionAllocationResult Plan(IReadOnlyList<DilutionRow> rows, DilutionAllocationSettings settings,
        bool reassign, IReadOnlySet<DilutionRow>? onlyRows, bool apply)
    {
        var injections = settings.InjectionPositions.Select(profile.ResolvePosition).OfType<string>().ToHashSet();
        var requests = new List<Request>();
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (!settings.Confirmed || !row.Enabled || onlyRows is not null && !onlyRows.Contains(row))
                continue;
            var level = GetLevel(row.Factor, out _);
            if (level == DilutionLevel.Double && settings.AllocateIntermediate)
                Consider(DilutionPosition.Intermediate, row.Intermediate, row.IntermediateAssignment);
            if (settings.AllocateTarget && level is (DilutionLevel.Single or DilutionLevel.Double))
                Consider(DilutionPosition.Destination, row.Destination, row.DestinationAssignment);

            void Consider(DilutionPosition field, string value, BottleAssignment assignment)
            {
                if (string.IsNullOrWhiteSpace(value))
                    requests.Add(new(row, i + 1, field, null));
                else if (reassign && assignment == BottleAssignment.Automatic &&
                         profile.ResolvePosition(value) is { } position &&
                         !injections.Contains(position) && !IsSourceOfAnotherRow(rows, row, position))
                    requests.Add(new(row, i + 1, field, position));
            }
        }

        // A source still refers to its upstream target even if either row is unchecked or invalid.
        // Reserve all fixed cells, including manual cells which conflict with a movable one.
        var moving = requests.Where(r => r.Original is not null).Select(r => (r.Row, r.Field)).ToHashSet();
        var occupied = new HashSet<string>(settings.Protected);
        occupied.UnionWith(injections);
        foreach (var use in Scan(rows, settings.Protected).Uses)
            if (!moving.Contains((use.Row, use.Field)))
                occupied.Add(use.Position);

        var middle = settings.Intermediate.Positions(profile).Where(p => !occupied.Contains(p)).ToArray();
        var targets = settings.Target.Positions(profile).Where(p => !occupied.Contains(p)).ToArray();
        var shared = settings.AllocateIntermediate && settings.AllocateTarget
            ? middle.Intersect(targets).ToHashSet() : [];
        // Stable ordering preserves the selected direction within each group.
        var middleOrder = middle.OrderBy(shared.Contains).ToArray();
        var targetOrder = targets.OrderBy(shared.Contains).ToArray();
        var order = requests.OrderByDescending(r => r.Original is not null).ToArray();
        var assignments = new Dictionary<Request, string>();
        var retained = new Dictionary<Request, string>();
        bool retry;
        do
        {
            assignments.Clear();
            retry = false;
            var used = new HashSet<string>(occupied);
            var freeMiddle = new Queue<string>(middleOrder);
            var freeTargets = new Queue<string>(targetOrder);
            foreach (var request in order)
            {
                if (retained.ContainsKey(request)) continue;
                var free = request.Field == DilutionPosition.Intermediate ? freeMiddle : freeTargets;
                while (free.Count > 0 && used.Contains(free.Peek()))
                    free.Dequeue();
                if (free.TryDequeue(out var position))
                {
                    used.Add(position);
                    assignments.Add(request, position);
                }
                else if (request.Original is { } original && occupied.Add(original))
                {
                    // A different request may have taken the old position. Reserve it and replan
                    // before applying anything. Each retry fixes at least one additional cell.
                    retained.Add(request, original);
                    retry = true;
                }
            }
        } while (retry);

        // A retained bottle already in its own zone still satisfies that row.
        foreach (var (request, original) in retained)
            if ((request.Field == DilutionPosition.Intermediate ? middle : targets).Contains(original))
                assignments.Add(request, original);

        if (apply)
            foreach (var (request, position) in assignments)
                if (position != request.Original)
                    request.Row.Assign(request.Field, position, BottleAssignment.Automatic);

        var middleCount = requests.Count(r => r.Field == DilutionPosition.Intermediate);
        var targetCount = requests.Count - middleCount;
        var missingMiddle = Missing(DilutionPosition.Intermediate);
        var missingTarget = Missing(DilutionPosition.Destination);
        return new(new(middleCount, middleCount - missingMiddle.Length), new(targetCount, targetCount - missingTarget.Length))
        {
            AvailableIntermediate = middle.Length,
            AvailableTarget = targets.Length,
            MissingIntermediateRows = missingMiddle,
            MissingTargetRows = missingTarget
        };

        int[] Missing(DilutionPosition field) => requests
            .Where(r => r.Field == field && !assignments.ContainsKey(r)).Select(r => r.Number).ToArray();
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
            if (field == DilutionPosition.Source && use.Field == DilutionPosition.Destination &&
                _indexes[use.Row] < _indexes[row] && row.Enabled && !use.Row.Enabled)
                return $"母液瓶 {position} 依赖未勾选的第 {_indexes[use.Row] + 1} 行。请勾选上游任务或重新指定母液瓶。";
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
