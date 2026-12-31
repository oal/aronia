namespace Aronia.Plans;

/// <summary>
/// What a plan check finds, holding no more of it than the answer lists: the first <see cref="PlanCheck.MaxListedProblems"/> by step and
/// place, and how many there are. Of the rest only hashes are kept, to count nothing twice.
/// </summary>
internal sealed class PlanReport(bool publish)
{
    /// <summary>The most characters of a problem's message that are shown: it can quote a value of the plan.</summary>
    private const int MaxMessage = 2_000;

    private readonly record struct Problem(int? Step, PlanPath Path, string Code, string Reason, string Message, bool PublishOnly);

    private readonly record struct Key(int Step, PlanPath Path, string Name);

    private readonly Listed<Problem> _problems = new(CompareProblems);
    private readonly Listed<Problem> _warnings = new(CompareProblems);
    private readonly Listed<Key> _keys = new((a, b) => a.Step != b.Step ? a.Step.CompareTo(b.Step)
        : PlanPath.Compare(a.Path, b.Path) is not 0 and var order ? order : string.CompareOrdinal(a.Name, b.Name));
    private readonly HashSet<UInt128> _seen = [];
    private readonly HashSet<UInt128> _seenKeys = [];
    private readonly HashSet<UInt128> _refused = [];
    private readonly HashSet<UInt128> _around = [];

    public void AddProblem(int? step, PlanPath path, string code, string reason, string message, bool publishOnly)
    {
        if (!_seen.Add(path.HashWith(code, reason, message)))
        {
            return;
        }
        _refused.Add(path.Hash);
        for (var at = path; at.Parent is { } parent && _around.Add(at.Hash); at = parent)
        {
        }
        // With publish: false, publishing-only problems are warnings: the plan is valid and applying accepts it.
        (publishOnly && !publish ? _warnings : _problems).Add(new Problem(step, path, code, reason, message, publishOnly));
    }

    /// <summary>Adds an advisory warning that never makes the plan invalid.</summary>
    public void AddWarning(int? step, PlanPath path, string code, string message)
    {
        if (_seen.Add(path.HashWith(code, "warning", message)))
        {
            _warnings.Add(new Problem(step, path, code, code, message, false));
        }
    }

    /// <summary>Whether the value at a place was refused itself.</summary>
    public bool IsRefused(PlanPath path) => _refused.Contains(path.Hash);

    /// <summary>Whether a value around the one at a place was refused.</summary>
    public bool IsInsideRefused(PlanPath path)
    {
        for (var at = path.Parent; at is not null; at = at.Parent)
        {
            if (IsRefused(at))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Whether a key at this place passes the report's filters and is new: the rule <see cref="AddKey"/> lists by.</summary>
    public bool AcceptKey(PlanPath path, string key, bool insideRefused) =>
        !insideRefused && !_around.Contains(path.Hash) && _seenKeys.Add(path.HashWith(key));

    /// <summary>
    /// A key no step defines, once every problem is known: one whose place, or something around or inside it, has a problem isn't listed as well.
    /// <paramref name="insideRefused"/> is <see cref="IsInsideRefused"/> of its place.
    /// </summary>
    public void AddKey(int step, PlanPath path, string key, bool insideRefused)
    {
        if (AcceptKey(path, key, insideRefused))
        {
            _keys.Add(new Key(step, path, key));
        }
    }

    public PlanCheckResult Result(PlanNames names)
    {
        PlanCheckProblem Described(Problem p) =>
            new(p.Step, p.Path.ToString(), p.Code, p.Reason, names.DescribeIds(PlanPath.Shorten(p.Message, MaxMessage)), p.PublishOnly);
        return new PlanCheckResult(_problems.Count == 0, [.. _problems.First.Select(Described)], _problems.Count)
        {
            Warnings = [.. _warnings.First.Select(Described)],
            WarningCount = _warnings.Count,
            UnresolvedKeys = [.. _keys.First.Select(k => new PlanCheckUnresolvedKey(k.Step, k.Path.ToString(), k.Name, names.TryIdOf(k.Name)))],
            UnresolvedKeyCount = _keys.Count,
        };
    }

    private static int CompareProblems(Problem a, Problem b)
    {
        var order = (a.Step ?? -1).CompareTo(b.Step ?? -1);
        order = order != 0 ? order : PlanPath.Compare(a.Path, b.Path);
        order = order != 0 ? order : string.CompareOrdinal(a.Reason, b.Reason);
        return order != 0 ? order : string.CompareOrdinal(a.Message, b.Message);
    }

    /// <summary>The first items in an order, as many as an answer lists, and how many were added.</summary>
    private sealed class Listed<T>(Comparison<T> compare)
    {
        private readonly List<T> _first = [];

        public IReadOnlyList<T> First => _first;

        public int Count { get; private set; }

        public void Add(T item)
        {
            Count++;
            var full = _first.Count == PlanCheck.MaxListedProblems;
            if (full && compare(item, _first[^1]) >= 0)
            {
                return;
            }
            var (low, high) = (0, _first.Count);
            while (low < high)
            {
                var middle = (low + high) / 2;
                (low, high) = compare(item, _first[middle]) < 0 ? (low, middle) : (middle + 1, high);
            }
            if (full)
            {
                _first.RemoveAt(_first.Count - 1);
            }
            _first.Insert(low, item);
        }
    }
}
